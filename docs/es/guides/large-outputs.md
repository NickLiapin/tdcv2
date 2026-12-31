<a name="top"></a>

[English](../../guides/large-outputs.md#top) · [Русский](../../ru/guides/large-outputs.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/large-outputs)**

← Anterior: [Salida tipada y Parquet](./typed-output-parquet.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Escribir un generador de servicio](./writing-a-service.md#top) →

---

# Salidas grandes y streaming

**Por omisión, TDC genera directo a disco** y funciona a cualquier tamaño — hasta miles de
millones de filas. La memoria **no** crece con la cantidad de filas: cada fila se calcula
al vuelo a partir de su número, no se guarda en un arreglo. Sin preparación especial —
así es simplemente como funciona una corrida normal. Las excepciones son las formas de la tabla
en [Qué motor corre su configuración](#qué-motor-corre-su-configuración).

Las salidas de ejemplo de esta página son ilustrativas y pueden variar entre versiones del
core; donde la página hace una afirmación numérica («exactamente 70/30», «128 MB planos»),
observe la forma del resultado, no los bytes exactos.

![](../../img/guides/streaming.svg)

*La memoria frente a las filas producidas. Es un esquema, no una medición — lo que importa es la forma de cada curva, no su altura.*

- **A** — guardar cada fila en memoria: el costo crece con la corrida
- **B** — streaming: una ventana a la vez, así que el costo se mantiene plano por larga que sea la corrida

## Dos motores de disco, elegidos por usted

Bajo «disco» corren dos motores, y TDC elige entre ellos **a partir de su
configuración**:

- **El motor rápido de streaming** — se usa para casi todo. Es perezoso, multihilo (vea
  [`--jobs`](../reference/cli.md#top); Rust lo ejecuta en un solo hilo), con memoria O(cantidad de
  campos). Porcentajes
  exactos, dependencias [`parent`](hierarchical-dependencies.md#top),
  [`<mix>`](../reference/tags.md#top), [`<distinct>`](../constructs/unique-values.md#top) — todo al vuelo.
- **El motor exacto en disco** — para una promesa sobre la columna **terminada** y no sobre
  la fila actual: un grupo [`<uniq>`](../constructs/unique-values.md#top) a nivel de env
  y [`uniq="true"`](../constructs/unique-values.md#top) en una secuencia compuesta de listas
  `text`. Garantiza el resultado de forma exacta y lo paga revisando cada tupla y reparando las
  pocas que se repiten.

  La memoria se mantiene acotada mientras las repeticiones queden por debajo del tope de la
  reparación. Pasado ese tope, una corrida de hasta 20.000.000 de filas se entrega al motor en
  memoria, y la memoria sigue a `count`; una más larga se detiene con un error. Vea la tabla de
  abajo: lo que hay que razonar es el tope, no el número de filas.

  La unicidad es una promesa sobre el **conjunto terminado**, no sobre una fila, y no se
  puede resolver fila a fila. Un worker sólo ve su propio rango de filas y no distinguiría un
  duplicado fuera de ese rango de un valor que nunca ha visto — así que no se le pregunta. La
  disposición se calcula UNA vez, antes de que arranque ningún worker, y se les entrega hecha;
  los workers sólo colocan las filas que les tocaron. Por eso un grupo `<uniq>` a nivel de
  `<env>` se reparte con `--jobs` como cualquier otra cosa, en toda implementación que divide la
  corrida.

  `uniq="true"` sobre una secuencia compuesta no, y no puede: reordena los generadores dentro de
  una sola columna, algo que un worker que resuelve una fila por su cuenta no puede
  reproducir. Esa forma se queda en un solo hilo y lo dice.

El modo disco tiene un tercer destino, y es el que conviene conocer: algunas formas de
configuración mandan la corrida de vuelta al motor pequeño en memoria, donde la memoria
crece con `count`. Una de ellas es la manera más común de escribir `uniq`. La tabla de [Qué motor
corre su configuración](#qué-motor-corre-su-configuración) las lista todas.

La elección es **determinista — se basa en la configuración, no en el hardware** — así que
la misma configuración da el mismo resultado en cualquier máquina (la reproducibilidad
entre máquinas es una garantía central de TDC).

## Qué motor corre su configuración

`mode="disk"` pide memoria acotada. No siempre la consigue. TDC lee primero la
configuración, y cualquiera de las formas de la tabla de abajo rutea la corrida al **motor
pequeño en memoria**, cuya memoria crece con la cantidad de filas.

| Forma                                                                                                                                                                                              | Por qué no puede correr en streaming                                                                                                                             |
| :------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | :--------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| [`weight=`](../generators/file.md#top) y [`row=`](../generators/file.md#top) en el mismo generador `file`                                                                                                | Ponderar un sorteo de fila enlazada hasta una cuota exacta necesita los totales del archivo por adelantado. **`weight=` por sí solo sí transmite** — lo que no puede es la pareja.                                                      |
| `uniq="true"` sobre una sola columna sorteada, sola o junto a texto literal; sobre una secuencia compuesta donde al menos un campo no es una lista `text`; sobre una secuencia compuesta con [`parent=`](hierarchical-dependencies.md#top) | Para no repetirse hay que recordar todo lo que ya salió. En disco eso lo sabe hacer el motor exacto, pero solo con campos de lista `text` y sin `parent=`. |
| Un grupo [`<uniq>`](../constructs/unique-values.md#top) sobre [referencias a un pool](../pools/linking.md#top) | El grupo decide qué miembro del pool le toca a cada fila, y para eso hacen falta todas las filas a la vez. |
| Un [total acumulado](../generators/running.md#top) o un [estadístico](../generators/stat.md#top) | Un total acumulado suma las filas anteriores a la suya, y un estadístico se calcula sobre todas las filas de la ejecución. |
| Una elección ponderada `(?%{…})` en [`advanced_regex`](../generators/advanced-regex.md#top) — en la columna misma, en una parte de un valor compuesto, en una rama `if=`, un `<mix>` o un `<switch>` | La proporción es una cuota sobre las filas que **llegan** a la elección, y cuáles son esas filas solo se sabe cuando el patrón se ha recorrido para cada fila. |
| Un paquete que mantiene proporciones exactas y además rechaza valores con su propio [`<valid>`](../compute/conditionals.md#valid--rechazar-y-reintentar) | Las proporciones se cuentan sobre la columna entera, y una fila rechazada se vuelve a sortear después de eso. Una dirección con `${{…}}` cuenta como cada paquete que puede nombrar. |
| `mode="sequential"` en `<env>`, que [`prev()`](../reference/expressions.md#top) necesita | Cada fila puede leer la anterior, así que las filas se construyen estrictamente en orden y se retienen. |

Una fórmula, una fecha medida desde otra columna y una plantilla cuya dirección lee otra columna
no están en la lista. Una fórmula y una fecha leen solo su propia fila. Las filas de una plantilla
así se cuentan dirección por dirección, como las de un caso de `<switch>`. Cada una va en flujo
como cualquier otra columna.

Todo lo demás que pregunte por la columna terminada va al motor exacto en disco, y el
resto corre en streaming.

Así que `uniq` cae en dos motores distintos según cómo esté escrito:

| `uniq` escrito como                                                                  | Motor           | Memoria           |
| :----------------------------------------------------------------------------------- | :-------------- | :---------------- |
| `uniq="true"` sobre un [contador](../generators/counters.md#top), solo o junto a texto literal | streaming | **no crece** |
| `uniq="true"` sobre una sola columna sorteada, sola o junto a texto literal          | en memoria      | crece con `count` |
| `uniq="true"` sobre una secuencia compuesta de listas `text`                         | exacto en disco | **acotada** mientras haya pocas repeticiones |
| `uniq="true"` sobre una secuencia compuesta con otro tipo de campo (un número, una fecha, un paquete) o con `parent=` | en memoria | crece con `count` |
| Un grupo [`<uniq>`](../constructs/unique-values.md#top) a nivel de env                  | exacto en disco | **acotada** mientras haya pocas repeticiones |
| Un grupo `<uniq>` a nivel de env sobre referencias a un pool                         | en memoria      | crece con `count` |

Un contador no tiene nada que recordar: no se repite por sí solo. Una corrida de 4.000.000 de
filas terminó con el heap limitado a 64 MB.

Las dos filas marcadas como **acotada** se demostraron PROHIBIENDO la memoria en vez de
observarla: a cada corrida de abajo se le puso un techo duro de heap y tuvo que terminar
dentro de él.

```
grupo <uniq> de env       4.800.000 filas   terminó con el heap limitado a 256 MB
uniq compuesto            4.800.000 filas   terminó con el heap limitado a 256 MB
grupo <uniq> de env      10.000.000 filas   terminó con el heap limitado a 512 MB
```

Observar a secas engañaría. Sin límite, la corrida de 4.800.000 filas del grupo llega a un pico
de unos 850 MB — pero termina en 256 MB cuando no se le
permite más, porque un entorno con recolector de basura toma el sitio que le dan. La memoria
residente máxima mide lo que el entorno ELIGIÓ; el techo mide lo que la corrida NECESITA.

**Lo que rompe el límite son las repeticiones, no las filas.** La reparación trabaja con las
filas cuyas tuplas chocan, y las sostiene. Pasadas `max(20.000, count / 1000)` se detiene. Una
corrida de hasta 20.000.000 de filas va entonces al motor en memoria, donde la memoria vuelve a
seguir a `count`; una más larga se detiene con un error, porque tantas filas no cabrían en
memoria. Una fila que tiene un número, una fecha o un patrón lo vuelve a sortear y casi no ocupa
memoria, así que para esas filas el tope es diez veces mayor o más: `max(200.000, count / 50)`. Las
mismas 4.800.000 filas:

```
dos listas de 20.000 valores     → falló incluso con el heap limitado a 512 MB
dos listas de 40.000 valores     → terminó dentro de 256 MB
dos rangos de 20.000 números     → terminó dentro de 256 MB
```

Así que lo que hay que razonar es cuántas tuplas pueden formar sus columnas frente a cuántas
filas pidió — no el número de filas por sí solo. Ensanche una columna y la misma corrida cabe.
Cuántas repeticiones produce de verdad una configuración sí la predice bien la fórmula del
cumpleaños — una corrida de 6.000.000 de filas sobre 900.000.000 de pares posibles entregó al
verificador 19.851 grupos candidatos donde la fórmula predice unos 20.000 —, pero lo que eso
cuesta en tiempo no. Ejecútelo y mire `--progress`.

[`TDC299`](../reference/errors.md#top) avisa de todo `uniq="true"` que se guarda en memoria, a
partir de 100.000 filas. Un contador y una secuencia compuesta de listas de texto dispuesta en disco no
lo provocan.

**Salvo un contador, ninguna forma de `uniq` va al motor rápido de streaming.** Si usted mismo
nombra ese motor, rechaza `uniq="true"` sobre una secuencia en vez de entregarle datos que se
repiten en silencio:

`tdcv2 uniq.tdc --engine 2`

```
tdcv2: stream mode: uniq (a whole-column rearrangement) ("K") is not supported yet — use mode="disk" instead (the router then picks an engine that can), or remove it.
```

Normalmente usted nunca ve un mensaje así. El ruteo elige el motor por su cuenta, y un
rechazo solo sale a la luz cuando una configuración _nombra_ un motor de streaming y con
eso pidió que se le dijera.

Una bajada de motor no es un error. Cada forma de la primera tabla necesita más que su propia
fila, y un motor que respondiera desde una sola fila emitiría datos que se ven bien y no lo son.
Lo que cuesta es memoria: en el motor en memoria se retiene la
columna entera, así que una corrida con una de estas formas queda acotada por la RAM y no
por el disco. [`preflight()`](#preflight--una-estimación-del-riesgo-de-memoria) lo estima
antes de la corrida.

La lista de arriba se decide **antes** de la corrida. Si usted nombra `--engine 2`, una
configuración con una de esas formas se detiene con un error, que es justamente el punto de
nombrarlo:

`tdcv2 report.tdc --engine 2`

```
tdcv2: a statistic ("Avg") is computed over every row of the run, including the ones after this one, so it cannot be computed one row at a time; the in-memory engine handles it (run without a forced streaming engine)
```

Un `--engine 3` forzado es la excepción, y conviene saberlo antes de medir nada: rechaza
solo un `uniq` demasiado ajustado para su reparación acotada, y las demás formas de la lista
de arriba se las pasa al motor en memoria, que imprime los bytes — código 0. Es deliberado:
esas formas son justo las que el camino perezoso no puede expresar, y cubrirlas es para lo
que existe el motor 3. La ejecución lo avisa por stderr, porque una lectura de memoria
tomada con `--engine 3` sobre alguna de ellas es una lectura del motor 1:

`tdcv2 report.tdc --engine 3`

```
tdcv2: note: engine 3 cannot build this config, so engine 1 (in memory) runs it: \"R\" adds up the rows before it
```

[`tdcv2 check`](../reference/cli.md#tdcv2-check) muestra la misma elección antes de ejecutar nada.

Una elección solo se puede hacer una vez empezada la corrida: si un grupo `<uniq>` cabe en la
reparación acotada del motor 3. `check` nombra el motor 3 para él, porque depende de cuántas
filas pueden llenar los valores del grupo, y eso solo lo averigua la corrida. Cuando el grupo
es demasiado estrecho para las filas pedidas, una corrida automática de hasta 20.000.000 de
filas lo pasa al motor en memoria, cuya memoria crece entonces con el número de filas, y lo dice
en stderr:

`tdcv2 tight.tdc`

```
tdcv2: note: uniq \"G × F × L\" is too tight to repair without holding the whole table (1 row(s) couldn't be placed), so engine 1 (in memory) runs it and its memory grows with the row count
```

La promesa se cumple en ambos casos: ninguna combinación se repite. Para mantener una corrida así
en disco, dé a las columnas del grupo más valores que combinar.

### Lo que sí hace streaming aunque no lo parezca

Dos construcciones leen las columnas de al lado y aun así hacen streaming, porque cada
una necesita solo su PROPIA fila — y una fila es exactamente lo que el registro perezoso
sabe producir:

| Construcción                                                                                | ¿Streaming? | Por qué                                                                     |
| :------------------------------------------------------------------------------------------- | :---------- | :-------------------------------------------------------------------------- |
| [`<gen type="formula">`](../generators/formula.md#top)                                         | **sí**      | La fila i se calcula a partir de la fila i. Nada anterior participa.        |
| Un [parámetro de distribución](statistical-distributions.md#un-parámetro-puede-seguir-a-otra-columna) escrito como expresión | **sí**      | Cambia el valor en que se convierten los sorteos, nunca cuántos gasta una fila. |
| [`read="quantile"`](../generators/file.md#top) sobre un archivo                                | **sí**      | El archivo se ordena una vez; luego una fila toma un punto sobre él.       |
| [`<gen type="running">`](../generators/running.md#top)                                          | no          | La fila 900.000.000 ES la suma de todo lo anterior.                        |
| [`<gen type="stat">`](../generators/stat.md#top)                                                | no          | Las filas POSTERIORES a esta forman parte de la respuesta.                 |

La línea divisoria no es «sorteado o calculado», sino si la respuesta necesita alguna
fila distinta de esta.

> [!CAUTION]
> **`uniq` sobre una salida enorme cuesta tiempo, y lo que más cuesta son las repeticiones**
>
> Garantizar que **ninguna fila se repita** es un trabajo que una corrida normal no hace: el motor
> exacto compara cada combinación con todas las demás y luego **repara las que se repiten**. La
> revisión sigue al número de filas; la reparación, al número de repeticiones.
>
> Con pocas repeticiones, `uniq` es práctico a escala de gigabytes: 9.700.571 filas únicas tardaron
> 55 s en 11 hilos y 211 s en uno, y 194.011.420 filas tardaron 84 minutos en un solo hilo. La tabla
> está en [Rendimiento](performance.md#unicidad-a-escala-de-gigabytes). Cuanto más se acerca
> `count` al número de combinaciones que sus valores pueden formar, más repeticiones hay y más tarda
> la corrida.
>
> Si una corrida es demasiado lenta, **dé más valores a las columnas**: una lista más larga, un
> rango más amplio, una columna más en el grupo. Si solo necesita algo que nunca se repita, tome un
> [contador](../generators/counters.md#top): es único **por construcción** y no cuesta nada. Una corrida
> normal (sin `uniq`) de cualquier tamaño sigue siendo rápida.

> [!NOTE]
> **Escotillas de escape avanzadas**
>
> `mode="disk"` es el valor por omisión — no hace falta ninguna bandera.
> `mode="memory"` corre un motor **pequeño** en RAM (exacto, pero que no escala). Fuerce un motor
> específico con
> [`--engine 1|2|3`](../reference/cli.md#top); `--stream` es un alias heredado del motor rápido
> de streaming.

## Mil millones de filas

```xml
<env count="1000000000" seed="s">
  <sequence name="Gender"><gen type="text" value="M,F" percent="70,30"/></sequence>
  <sequence name="Id"><gen type="increment" value="1"/></sequence>
</env>
```

Estas son las primeras ocho filas de esa corrida:

`tdcv2 big.tdc   (primeras 8 filas de los mil millones)`

```
M,1
M,2
M,3
M,4
M,5
F,6
F,7
M,8
```

> [!NOTE]
> **Un `count` pequeño muestra la corrida real**
>
> Cambie `count="1000000000"` por `count="8"` para verlo rápido y obtendrá exactamente las
> ocho filas de arriba: con la misma semilla, una corrida corta es el comienzo de una larga.
> Las partes 70/30 son exactas en cada 10 filas, y ocho filas ya se acercan mucho a ellas:
> aquí, seis `M` y dos `F`. Un `count` pequeño comprueba el formato, que los campos
> concuerden y qué valor caerá en la fila 5 de la corrida real. Solo cambian con el conteo las
> combinaciones que `uniq` mantiene únicas y todo lo que describe la ejecución entera, como
> `_total`; vea
> [Determinismo y proporciones](../core-concepts/determinism.md#una-ejecución-larga-empieza-por-la-corta).

Aquí TDC usa el motor rápido de streaming (no hay uniq pesado). **No** materializa un
registro — el valor de cada fila se calcula a partir de su número, así que la memoria es
**O(campos)**, no O(filas), y los porcentajes se mantienen **exactos** (precisamente
70/30 en cada 10 filas, sin ningún arreglo guardado). El resultado es determinista.

**El motor rápido resuelve casi todo:** [`<sequence>`](../core-concepts/sequences.md#top)
simples y compuestas, generadores independientes
([`text`](../generators/text.md#top), [`number`](../generators/number.md#top),
[`date`](../generators/date.md#top), [`regex`](../generators/regex.md#top),
[`symbol`](../generators/symbol.md#top), [`template`](../generators/template.md#top)),
[`percent`](../reference/attributes.md#top) exacto, [contadores](../generators/counters.md#top),
los [integrados](../reference/builtins.md#top) (`_count`/`_first`/`_last`/`_total`),
dependencias [`parent`](hierarchical-dependencies.md#top) (a cualquier profundidad),
[`<distinct>`](../constructs/unique-values.md#top) y [`<mix>`](../reference/tags.md#top) — todo al vuelo,
exacto y en paralelo. La única forma de [`uniq`](../constructs/unique-values.md#top) que toma es la
de un contador, que no puede repetirse. Cualquier otra es una promesa sobre la columna
terminada, y este motor solo ve una fila a la vez, así que se va a otra parte — al motor exacto en
disco o al motor en memoria, según cómo esté escrita. [Qué motor corre su
configuración](#qué-motor-corre-su-configuración) dice cuál.

### Dependencias parent en el stream

Una secuencia hija con [`parent="Parent.Value"`](hierarchical-dependencies.md#top) está activa
exactamente en las filas donde el padre produjo ese valor, y sus porcentajes son **exactos
dentro del subconjunto**. El anidamiento llega a cualquier profundidad (padre → hijo →
nieto).

```xml
<env count="1000" seed="s">
  <sequence name="Gender"><gen type="text" value="M,F" percent="70,30"/></sequence>
  <sequence name="Male" parent="Gender.M"><gen type="text" value="Juan,Carlos,Miguel" percent="50,30,20"/></sequence>
  <sequence name="Female" parent="Gender.F"><gen type="text" value="María,Elena" percent="60,40"/></sequence>
</env>
```

En las filas `M` se llena el campo `Male`; en las filas `F`, el campo `Female`. Las
primeras 6 de 1000 filas:

`tdcv2 parent.tdc   (primeras 6 de 1000)`

```
M,Juan,
M,Juan,
M,Carlos,
M,Miguel,
M,Juan,
F,,Elena
```

La distribución es exacta en todos los niveles — sin arreglos, cada fila calculada a partir
de su número:

`tdcv2 parent.tdc   (conteos sobre 1000 filas)`

```
Gender  M         700
Gender  F         300
Male    Juan      350
Male    Carlos    210
Male    Miguel    140
Female  María     180
Female  Elena     120
```

Exactamente 700 `M` y 300 `F`; dentro de los 700 hombres, exactamente 350/210/140 (50/30/20
de 700), y dentro de las 300 mujeres, exactamente 180/120 (60/40 de 300). En las filas
«ajenas» el campo hijo queda en blanco — `Male` está vacío en las filas femeninas, y
`Female` en las masculinas.

El padre puede ser cualquier columna: una lista, un número, un pack, un archivo, una
[fórmula](../generators/formula.md#top), un `<mix>` o un `<switch>`. Sus filas se cuentan de arriba
abajo en el archivo, y la proporción se cuenta sobre ellas igual que sobre un archivo entero.

### Unicidad en todo el conjunto de datos (`uniq`)

[`uniq="true"`](../constructs/unique-values.md#top) en una secuencia compuesta hace que la **tupla de todos
sus campos sea única en todo el conjunto de datos**. Eso es una promesa sobre la columna
terminada. Cuando todos los campos son listas `text` y no hay `parent=`, corre en el motor exacto
en disco: cada columna se reparte hasta su cuota exacta y luego las tuplas se comparan entre sí.
Con cualquier otro campo lo hace el motor en memoria.

```xml
<env count="6" seed="s">
  <sequence name="Combo" uniq="true">
    <gen name="Letter" type="text" value="A,B,C"/>
    <gen name="Digit" type="text" value="1,2"/>
  </sequence>
</env>
```

Las 6 filas son distintas — ese es el espacio completo de `3 × 2`:

`tdcv2 uniq.tdc   (las 6 filas)`

```
C,1
B,1
B,2
C,2
A,1
A,2
```

Lo mismo vale para el [`<uniq>`](../constructs/unique-values.md#top) a nivel de env, donde la tupla única se
construye a partir de secuencias **separadas** en vez de campos de una sola:

```xml
<env count="6" seed="s">
  <uniq>
    <sequence name="A"><gen type="text" value="x,y,z"/></sequence>
    <sequence name="B"><gen type="text" value="m,n"/></sequence>
  </uniq>
</env>
```

`tdcv2 env-uniq.tdc   (las 6 combinaciones de 3 x 2)`

```
y,m
x,m
z,n
z,m
x,n
y,n
```

En estos dos casos la memoria se mantiene acotada mientras haya pocas repeticiones: las columnas
se resuelven a partir del número de fila, y la revisión de duplicados corre en disco en vez de
retener el conjunto de datos. Lo que cuesta es tiempo, no RAM — vea la advertencia arriba.

La revisión guarda sus archivos en la carpeta temporal del sistema, hasta 26 MB por cada millón
de filas de un grupo `<uniq>`, y los borra cuando la corrida termina, falla o se detiene. Para
ponerlos en otro disco, indique una carpeta de ese disco en `TMPDIR` (`TEMP` en Windows).

**La capacidad se revisa antes de que empiece la corrida.** Si pide más filas únicas de
las que los datos pueden producir, TDC falla de inmediato con un error claro, no a media
escritura del archivo:

`tdcv2 oversized-uniq.tdc`

```
tdcv2: uniq: group "K1 × K2" cannot produce 10000000 unique combinations — the values drawn for these sequences allow at most 100 distinct rows. Add more values to a member (more distinct names, wider ranges…) or lower the count.
```

> [!NOTE]
> **Llega a cualquier tamaño**
>
> El chequeo corre **antes de construir una sola fila**, solo a partir de la configuración:
> una lista de diez nombres da diez valores, un rango entero `1..100` da cien, y su producto
> es el máximo de filas distintas que el grupo podría contener. Un `count=` de miles de
> millones se responde así en milisegundos, y no después de que el run haya pedido memoria
> que no va a conseguir.
>
> Lo único que no hace es adivinar. Si la capacidad de algún miembro no se puede saber por su
> escritura — una regex, un sorteo de un pack, un fichero — el grupo queda sin cota aquí y la
> respuesta viene del chequeo sobre las columnas ya construidas. Un rechazo es siempre una prueba.

### `<mix>` en el stream

[`<mix>`](../reference/tags.md#top) elige un case para cada fila por **porcentaje exacto** (la
misma matemática que `percent`) y luego arma el cuerpo del case: texto, generadores y
**`<mix>` anidados** a cualquier profundidad. Un generador o un `<mix>` anidado dentro de un
case corre **sobre el subconjunto de filas de ese case** — su contador cuenta dentro del
case, y los porcentajes anidados son exactos dentro del subconjunto.

```xml
<env count="1000" seed="s">
  <mix name="Status" percent="20,50,30">
    <case><data>new</data></case>
    <case><data>active-</data><gen type="number" value="1..3"/></case>
    <case><data>closed</data></case>
  </mix>
</env>
```

Las primeras 6 de 1000 filas:

`tdcv2 mix.tdc   (primeras 6 de 1000)`

```
active-1
active-2
new
active-3
active-1
closed
```

Sobre 1000 filas el reparto es exacto: 200 `new`, 500 `active-N`, 300 `closed`. `<mix>`
también se compone con [`parent`](hierarchical-dependencies.md#top) — y entonces está activo
solo en las filas del padre.

## Por qué `percent` + `uniq` es la pareja cara

Cada cosa por separado es asequible. Juntas dan más repeticiones, y en las repeticiones es donde
el motor exacto gasta su tiempo. Una columna en la que un valor tiene una parte grande da menos
combinaciones distintas: dos valores al 50/50 combinados con otros diez forman 20 filas únicas, y
los mismos dos al 70/30 forman 15 como mucho.

Un valor de una lista no se puede volver a sortear sin más para una fila repetida, porque eso
rompería las proporciones. La reparación intercambia esos valores entre filas hasta que ninguna
combinación se repite, y las proporciones siguen siendo exactas. Un número, una fecha o un patrón no
tienen proporciones que conservar, así que la fila repetida los vuelve a sortear. Eso cuesta mucho
menos: basta una columna así en el grupo para que toda la reparación sea rápida.

## Paralelismo — automático

La generación está **limitada por CPU**, no por disco (escribir es mucho más rápido que
calcular filas), y las filas del motor de streaming son independientes (cada una sale de su
propio número), así que TDC las calcula en varios núcleos — gratis, por arquitectura.

**Usted no configura nada.** Si la configuración se puede dividir y el archivo es lo bastante
grande, TDC usa
`núcleos − 1` (7 en una máquina de 8 núcleos); si no, corre calladamente en un solo núcleo:

```bash
npx tdcv2 customers.tdc -o customers.csv
```

El resultado es **idéntico byte por byte sin importar la cantidad de núcleos** (con la
misma semilla). La ejecución se corta en bloques pequeños, de 1 000 filas como máximo, los
núcleos los toman por turnos y los bloques terminados se escriben estrictamente en orden.
La cantidad de hilos es solo cuestión de velocidad — nunca afecta los datos.

Por el camino no se escribe nada en disco: las primeras filas salen mientras las demás
todavía se calculan, y un núcleo nunca se adelanta a la escritura más de unos pocos
bloques, así que la memoria no crece por larga que sea la ejecución. Por eso una ejecución
dividida se puede enviar a una tubería:

```bash
npx tdcv2 customers.tdc --count 50000000 | zstd -q -o customers.csv.zst
```

La cantidad automática también se recorta para caber en memoria, y esa suele ser la
respuesta a «¿por qué no va más rápido?». A cada worker se le cobra una cantidad fija
—600 MB en TypeScript, 100 MB en Python— más **50×** el tamaño en disco de cada archivo
`src=` que vaya a analizar, y el total no puede pasar de la mitad de la RAM física. Así
que una configuración que lee un CSV grande recibe muchos menos workers que núcleos hay.
Java y C# no recortan la cantidad por memoria: sus workers son hilos de un mismo proceso
y comparten los datos de los packs en lugar de copiarlos. El recorte se anuncia solo cuando `--jobs` se pasó de forma
explícita; una corrida automática lo hace en silencio.

**Rust es la excepción: siempre corre en un solo hilo.** Acepta `--jobs`, para que el mismo
comando funcione en las cinco, e ignora el número. Su memoria se queda en unos pocos megabytes
por larga que sea la corrida.

**En TypeScript cada worker es un motor de JavaScript propio**, con su propio heap, así que la
memoria de una corrida crece con la cantidad de workers, no con las filas. Medido en una
configuración: unos 0,7 GB con un worker y 2,7 GB con cuatro. La mayor parte no son datos que la
corrida necesite: el motor conserva basura un tiempo cuando le sobra memoria. Si la memoria
importa más que el tiempo, limite la cantidad con `--jobs`.

Una medición — 1 000 000 de filas, seis campos (un contador, dos nombres de plantilla, una
columna con `percent`, una distribución normal y una fecha), un archivo de 74 MB, en una
máquina de 12 núcleos:

| `--jobs` | tiempo | aceleración |
| :------- | -----: | ----------: |
| 1        | 6.93 s |          ×1 |
| 2        | 4.04 s |        ×1.7 |
| 4        | 2.27 s |        ×3.1 |
| 8        | 1.57 s |    **×4.4** |
| 12       | 1.72 s |        ×4.0 |
| auto     | 1.69 s |        ×4.1 |

Dos lecciones. **Más hilos no siempre es más rápido:** doce hilos en doce núcleos pierden
contra ocho — se pelean por los mismos núcleos y el mismo disco. Y **los números de arriba
son de esa máquina**, no de TDC.

Donde más importa es en una máquina cuyos núcleos no son todos iguales. Auto toma
`núcleos − 1`, y en un Apple M2 Max — 12 núcleos, pero 8 de rendimiento y 4 de eficiencia —
eso alcanza a los cuatro lentos. La misma configuración de seis campos, medida aquí:

| `--jobs` | tiempo |
| :------- | -----: |
| 1        | 8,82 s |
| 2        | 6,57 s |
| 4        | **5,00 s** |
| 8        | 5,63 s |
| 12       | 6,40 s |
| auto     | 6,07 s |

Auto queda un 21 % por detrás del mejor, y el pico es ×1,8 en vez de ×4,4. En una columna cara en CPU
puede ir peor: una `formula` con `sin`, `log` y `gauss` sobre 1 000 000 de filas tomó 3,05 s
en un hilo y 4,71 s en auto — más lenta en tiempo y seis veces la CPU.

Así que: en una máquina con núcleos uniformes déjelo estar, y si una corrida importa,
tómele el tiempo con varios valores de `--jobs` en la máquina que la va a hacer. Lo que no
cambia nunca son los datos: todas esas corridas produjeron los mismos bytes.

La aceleración depende de qué tan cara sea una fila. En una configuración de verdad barata
(dos campos, un contador y `M,F`) la ganancia es de apenas ~×1.6 — levantar hilos cuesta
tiempo, y en trabajo liviano ese costo se come casi toda la ganancia. Una cifra de
aceleración sin su configuración al lado no significa nada.

Ajústelo a mano con [`--jobs N`](../reference/cli.md#top) si quiere (`--jobs 1` fuerza un solo
hilo); la salida es idéntica de cualquier forma:

```bash
npx tdcv2 customers.tdc --jobs 8 -o customers.csv
```

A veces el paralelismo **no** entra en acción, y la regla es más angosta de lo que parece.
Los dos motores fila a fila reparten una corrida entre núcleos — el rápido de streaming y el
exacto en disco — así que una configuración con un grupo `<uniq>` sigue usando todos los
núcleos. Lo que no se puede repartir es una corrida en el motor **en memoria**, y una forma del
exacto: `uniq="true"` sobre una secuencia compuesta, que reordena los generadores dentro de una
sola columna, y un worker que resuelve una fila por su cuenta no puede reproducir eso.

Un GRUPO `<uniq>` a nivel de `<env>` no es esa forma y sí se paraleliza. Medido sobre
1 500 000 filas: `--jobs 1` gastó 17,4 s de CPU, `--jobs 8` gastó 52,0 s repartidos entre
ocho workers, y los dos archivos son idénticos byte a byte, tal como promete `--jobs`.

Auto se queda callado cuando no puede repartir, pero si pidió `--jobs` explícitamente TDC
le dice por qué. La salida es correcta de cualquier forma.

Tampoco se reparte una configuración que llama a un servicio web
([`type="http"`](../generators/http.md#top)) y elige filas por algo que no es una lista corriente:
por la respuesta del servicio, por un número o por una condición `if=`. Para saber el número de
una fila en su grupo, un worker tendría que volver a pedir al servicio todas las filas
anteriores a la suya. Lo mismo vale para una configuración así con una plantilla cuya dirección
lee una columna, salvo que sea una sola lista corriente y la plantilla no tenga `repeat=`,
`parent=` ni `if=` ni esté dentro de un caso.

**Tampoco entra por debajo de 100 000 filas.** Por debajo de esa cifra levantar los hilos y
unir las piezas cuesta más de lo que ahorra el reparto, así que auto se queda en uno. Vale
la pena saber el número por una razón: es lo único que cambia entre una corrida de 99 999
filas y una de 100 000, así que si esas dos llegan a diferir en algo más que la longitud,
el reparto es donde hay que mirar.

## El motor se elige por su configuración, no por su hardware

Cuál de los tres motores corre lo decide TDC **por el contenido de la configuración**,
nunca por la máquina. Esto importa: si la elección dependiera de «cuánta
RAM hay libre en este momento», entonces **la misma configuración con la misma semilla podría
producir datos distintos en computadoras distintas** — y la reproducibilidad entre máquinas
es la garantía central de TDC. Como el ruteo depende solo de la configuración, una
configuración siempre toma un motor y da un resultado en todas partes.

La estimación de memoria (`preflight()`, abajo) es solo un **consejo**; no cambia nada ni
altera la salida. Para forzar un motor específico use
[`--engine 1|2|3`](../reference/cli.md#top) (avanzado); `mode="memory"` es el motor pequeño en
RAM para conjuntos de datos chicos.

El mismo forzado existe **dentro del config**, como `engine` en `<env>`: la bandera sin
línea de comandos:

```xml
<env count="1000" seed="s" engine="1">
```

`1` es en memoria, `2` en flujo, `3` exacto en disco; cualquier otro valor es un error.
Prefiera `mode="memory"` / `mode="disk"`, que dicen qué quiere en lugar de qué
implementación se lo da: los números de motor son una salida de emergencia para
reproducir un comportamiento concreto, y un config clavado a un motor no se beneficiará
de un mejor enrutado más adelante. Si están los dos, `engine` gana sobre `mode`; un
`--engine` o `--mode` en la línea de comandos gana sobre cualquiera de ellos.

## Métodos terminales (la biblioteca)

Todos los métodos de aquí pasan por el motor que [elige el
router](#qué-motor-corre-su-configuración), los de objetos incluidos. Ninguno fuerza el
motor en memoria, así que ninguno materializa un registro: la memoria es O(campos) salvo
que lo que crezca sea el propio valor devuelto.

| Método         | Salida de texto                 | Memoria                     | Sirve para                                    |
| :------------- | :------------------------------ | :-------------------------- | :-------------------------------------------- |
| `toString()`   | recolectada completa            | O(campos) + texto completo  | resultados chicos / medianos                  |
| `toIterator()` | una fila a la vez               | O(campos)                   | resultados de texto grandes, fila por fila    |
| `toStream()`   | `Readable` de Node              | O(campos)                   | canalizar a un archivo / HTTP / un archivador |
| `writeFile()`  | por trozos a un archivo         | O(campos)                   | la salida más simple para un archivo grande   |
| CLI            | por trozos                      | O(campos)                   | la línea de comandos                          |
| `toArray()`    | filas como objetos, completas   | O(filas) — son lo que devuelve | fixtures de objetos chicas / medianas      |
| `iterate()`    | filas como objetos, una por una | O(campos)                   | salida de objetos, una fila a la vez          |
| `getAt(index)` | una fila como objeto            | O(campos)                   | acceso puntual, no masivo                     |

`toArray()` es el único método de objetos cuya memoria crece con `count`, y crece porque el
arreglo que devuelve SON todas las filas. `iterate()` y `getAt()` no construyen nada de eso.
Medido sobre una configuración de 50 000 000 de filas: `getAt(49_999_999)` respondió en 4 ms
y las tres primeras filas de `iterate()` llegaron en 2 ms, con el heap plano en ambos casos.

Para archivos grandes, use la CLI, `writeFile()`, `toIterator()`, `toStream()` — o
`iterate()` si quiere objetos en vez de texto:

```ts
const tdc = new TDC({ configFile: "./customers.tdc" });
tdc.writeFile("./customers.csv");
```

O mediante un stream:

```ts
import { createWriteStream } from "node:fs";

tdc.toStream().pipe(createWriteStream("./customers.csv"));
```

### Prueba: medio millón de filas, la memoria se mantiene plana

Las palabras bonitas sobre «O(campos)» valen más con números reales. Tome una configuración
de 500 000 filas y ejecute los terminales.

**`writeFile()` — un archivo en disco.** Escribe por trozos conforme genera:

`node writeFile.js   (500 000 filas)`

```
bytes: 4388895        // ~4.4 MB, 500,000 rows
M,1
M,2
M,3
```

**`toIterator()` — recorrer todas las filas, y la memoria no se mueve.** Muestreando el RSS
del proceso en puntos de control conforme crece la cantidad de filas:

`node measure.js`

```
rows=100000  RSS=128 MB
rows=200000  RSS=128 MB
rows=300000  RSS=128 MB
rows=400000  RSS=128 MB
rows=500000  RSS=128 MB
```

La línea es **plana** — 128 MB con 100 000 filas y los mismos 128 MB con 500 000. Fíjese en
lo plano, no en el número absoluto (el RSS depende de la máquina y la versión de Node —
esto fue en una Apple M2 Max con Node 20); la línea es plana en todos lados.

**`toStream()` es igual a `writeFile()` byte por byte.** Ambos toman el mismo camino de
streaming:

```ts
new TDC({ configFile: "./customers.tdc" })
  .toStream()
  .pipe(createWriteStream("out2.csv"));
// md5(out2.csv) === md5(out.csv)  →  true
```

## `preflight()` — una estimación del riesgo de memoria

`preflight()` estima el riesgo de memoria antes de generar, comparando la estimación con la
RAM **total** de la máquina (no con la «libre en este momento» — el sistema operativo le
entrega memoria a un proceso bajo demanda, así que una cifra de libre instantáneo es
engañosa).

```ts
const diagnostic = tdc.preflight();
```

En una corrida normal (a disco) ni siquiera medio millón de filas representa riesgo —
`preflight()` devuelve `undefined`. Advierte cuando la corrida retiene sus columnas en memoria con
un `count` grande: con un `mode="memory"` explícito, o con una configuración que [va por sí sola al
motor en memoria](#qué-motor-corre-su-configuración):

```ts
// disk (default), 500,000 rows:
new TDC({ configFile: "./customers.tdc" }).preflight();
//  →  undefined

// mode="memory", 50,000,000 rows — returns a Diagnostic:
const d = new TDC({
  configFile: "./customers.tdc",
  mode: "memory",
  count: 50_000_000,
}).preflight();
```

`node preflight.js`

```
d.severity  warning
d.code      TDC200
d.message   estimated memory need (~20.5 GB) is a large share of this
            machine's RAM (32.0 GB) — may lean on swap and slow down
d.hint      This will still run; for very large datasets mode="disk"
            keeps memory flat regardless of count.
```

En el motor de streaming y en el exacto preflight nunca se dispara: retienen O(campos), no
O(filas), así que mil millones de filas pasan sin queja. La estimación es solo un **consejo**; no
cambia de motor ni altera la salida.

Si sabe que va a consumir la salida del streaming con `toString()`, nombre el escenario
explícitamente:

```ts
const diagnostic = tdc.preflight({ output: "streaming" });
```

## Qué se materializa en RAM

Los dos motores de disco no guardan nada extra en memoria. La materialización ocurre en el
**motor pequeño en RAM** — al que se llega por un `mode="memory"` explícito y por cualquiera de
las [formas de configuración que rutean una corrida a disco de vuelta a
él](#qué-motor-corre-su-configuración). Ahí retiene, de entrada:

- los integrados `_count`, `_first`, `_last`, `_total`;
- cada `<sequence>` simple;
- cada campo de una secuencia compuesta;
- los arreglos de valores filtrados por parent, o `undefined`;
- los planes de enlace de filas CSV para datos externos enlazados.

Una estimación gruesa: `count × cantidad_de_ranuras_de_secuencia`. Por ejemplo, esta
secuencia compuesta:

```xml
<sequence name="Person">
  <gen name="FirstName" type="template" value="person.female.firstName"/>
  <gen name="LastName" type="template" value="person.lastName"/>
</sequence>
```

`tdcv2 person.tdc   (${{Person.FirstName}} ${{Person.LastName}})`

```
Salomé Zambrano
Salomé Juárez
Sol Miranda
Olivia Rodas
Úrsula López
```

ocupa dos ranuras de secuencia: `Person.FirstName` y `Person.LastName`.

## Reglas prácticas

- Para un archivo de cualquier tamaño, simplemente use `writeFile()` o la CLI — a disco por
  omisión, y la memoria no crece con las filas.
- Una tubería funciona como un archivo: `tdcv2 big.tdc | gzip > big.csv.gz` retiene una fila
  a la vez. Si una fila falla a mitad de la corrida, todas las filas completas anteriores ya
  salieron por la tubería; con `-o` el archivo queda como estaba.
- Antes de una corrida muy grande, revise la configuración contra [las formas que la rutean de
  vuelta a memoria](#qué-motor-corre-su-configuración), o pregunte a `tdcv2 check`, que nombra el
  motor. La que hay que vigilar es `uniq="true"` sobre una sola columna sorteada.
- Para acelerar muchas filas, agregue [`--jobs N`](../reference/cli.md#top) (en los dos motores de
  disco).
- `toString()` es cómodo para pruebas y resultados chicos, pero junta todo el texto en una
  sola cadena — no sirve para archivos grandes.
- `toArray()` devuelve todas las filas como objetos, así que su memoria es el arreglo
  mismo; ese sí es para conjuntos chicos. `iterate()` y `getAt()` no: corren en el mismo
  motor que la salida de texto y no retienen nada, así que `iterate()` sirve perfectamente
  para emitir objetos en streaming.

## Vea también

- **[CLI](../reference/cli.md#top)** — `--jobs`, `--mode`, `--engine`.
- **[Valores únicos](../constructs/unique-values.md#top)** — `uniq`, `<uniq>` y `<distinct>` a fondo.
- **[Dependencias jerárquicas](hierarchical-dependencies.md#top)** — `parent` a fondo.
- **[Bindings de lenguajes](../bindings/typescript.md#top)** — la API de la biblioteca completa.

---

← Anterior: [Salida tipada y Parquet](./typed-output-parquet.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Escribir un generador de servicio](./writing-a-service.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/large-outputs)**
