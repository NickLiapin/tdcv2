<a name="top"></a>

[English](../../core-concepts/determinism.md#top) · [Русский](../../ru/core-concepts/determinism.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/core-concepts/determinism)**

← Anterior: [Salida y formato](./output-formatting.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Tres motores](./engines.md#top) →

---

# Determinismo y proporciones

Dos propiedades hacen confiables los datos de TDC: la misma **semilla** reproduce los mismos
datos byte por byte, y cada parte que usted declara sale **exacta**: un 60 % son 60 filas
de cada 100. La promesa es precisa
sobre lo que tiene que coincidir: la misma configuración, la misma semilla, la misma versión
del núcleo y el mismo modo de salida. Si cambia cualquiera de esos cuatro, los bytes
pueden cambiar; el lenguaje desde el que se ejecuta no está en la lista, y por eso las
cinco implementaciones coinciden. Una configuración que pide la fecha de hoy agrega una
quinta condición: [el reloj](#el-reloj-es-la-quinta-entrada). Esta página cubre tres
atributos juntos —`seed`, `count` y `percent`— porque interactúan: `count` decide cuántos
registros se obtienen, `seed` decide _cuáles_, y `percent` fija sus proporciones.

> [!NOTE]
> Las salidas de ejemplo de abajo son ilustrativas: los nombres y números exactos pueden
> variar según la versión del núcleo, pero sus _propiedades_ (reproducibilidad, prefijos,
> conteos exactos) se mantienen.

![](../../img/guides/determinism.svg)

*Tres ejecuciones de la misma configuración, de 60 filas cada una.*

- **A** — primera ejecución, una semilla
- **B** — segunda ejecución, la misma semilla — idéntica valor por valor
- **C** — una semilla distinta: datos de la misma forma, pero ningún número en común

## `seed` — aleatoriedad reproducible

Los datos de prueba deben parecer aleatorios pero ser **reproducibles**: si mañana ejecuta
la misma configuración debe obtener los mismos registros, o si no un reporte de bug y una
prueba de snapshot no tienen en qué apoyarse. El «azar» a secas no da eso: cada ejecución
es un conjunto nuevo. `seed` sí: la misma semilla y la misma configuración siempre producen
exactamente la misma salida.

> [!NOTE]
> **La misma salida, sea cual sea el motor**
>
> TDC tiene tres motores y elige uno según la configuración: el de streaming rápido por
> omisión, el exacto en disco para la unicidad, y el pequeño en RAM bajo `mode="memory"` y
> para las formas que necesitan una columna entera de una vez. El API de objetos no es una de
> ellas: `toArray`, `iterate` y `getAt` corren en el motor que eligió el router, igual que la
> salida de texto. El valor de una fila se deriva de `(seed, nombre de la columna, número de
> fila)`, así que no depende de qué motor lo calculó, ni de lo que sacaron las columnas vecinas,
> ni de cuántos hilos escribieron el archivo.
>
> **La excepción es una combinación que se mantiene única**: un grupo
> [`<uniq>`](../constructs/unique-values.md#top), o `uniq="true"` sobre una secuencia compuesta. El
> motor en memoria y el exacto acomodan esas filas de manera distinta. TDC elige siempre el mismo
> motor para la misma configuración, así que la diferencia solo se ve cuando usted mismo nombra un
> motor, con `engine=`, `--engine` o `mode="memory"`. Cómo se elige el motor está en
> [Salidas grandes](../guides/large-outputs.md#top).

`seed` se define en [`<env>`](configuration.md#top). Su valor es cualquier string (una cadena
de texto): un hash, una palabra, un número escrito como texto; internamente se normaliza a
una clave de 128 bits con el algoritmo cyrb128. La opción `--seed` del CLI y la opción
`{ seed }` de la API tienen prioridad sobre el atributo.

```xml
<env count="4" seed="demo" local="en">
  <sequence name="Name"><gen type="template" value="person.male.firstName"/></sequence>
  <sequence name="Code"><gen type="number" value="1000..9999"/></sequence>
</env>
```

Tanto el nombre (de [`template`](../generators/template.md#top)) como el código (de
[`number`](../generators/number.md#top)) se ven aleatorios. Ejecute la configuración **dos
veces seguidas**: la salida es idéntica, byte por byte.

`tdcv2 demo.tdc  —  two consecutive runs`

```
ejecución 1            ejecución 2
Michael #2004          Michael #2004
Marcus #2900           Marcus #2900
Phillip #2771          Phillip #2771
Christopher #5951      Christopher #5951
```

Nada se corre de lugar. Misma semilla, misma configuración, mismo resultado: eso es
determinismo.

### Cambie la semilla → un conjunto distinto, igual de estable

Cambie la semilla por otra palabra y obtiene un conjunto _distinto_ que es igual de
reproducible. La misma configuración, solo con `seed="alpha"`:

`tdcv2 demo.tdc  (seed=alpha)`

```
Louis #1695
Stanley #8152
Parker #8337
Roy #3363
```

Así es como se mantienen lado a lado varios conjuntos de datos independientes pero
reproducibles: `seed="demo"` para una prueba, `seed="alpha"` para otra, cada uno estable
entre ejecuciones.

### Quite la semilla → algo nuevo cada vez

Sin ningún `seed`, TDC elige uno al azar en cada ejecución y la salida es nueva cada vez.
Conviene cuando se quieren datos de muestra frescos y no hace falta reproducir una salida
específica, pero se pierde la posibilidad de señalar un resultado en particular más
adelante.

> [!NOTE]
> **Garantía entre lenguajes**
>
> El PRNG (cyrb128 + sfc32) se eligió de modo que el mismo `seed` y la misma configuración
> den resultados idénticos en todas las implementaciones. Esa
> portabilidad es una de las promesas centrales de TDC.

### El reloj es la quinta entrada

`value="today"`, `value="now"`, `person.b_day` y un generador `date` al que no se le
dieron límites leen el reloj mientras la corrida sucede. La semilla fija qué filas se
obtienen; no fija qué día es hoy. Una configuración que use cualquiera de ellos se
reproduce dentro del mismo día y se corre de lugar después:

`tdcv2 people.tdc  —  la misma semilla, con un año de diferencia`

```
--now 2026-04-23      --now 2027-04-23
Michael 1959-02-24    Michael 1960-02-24
Marcus 2008-09-22     Marcus 2009-09-22
Phillip 1960-04-09    Phillip 1961-04-09
```

Los nombres son idénticos: un nombre sale solo de la semilla. Los cumpleaños se movieron,
porque la ventana de edad se mide hacia atrás desde hoy.

Anote el reloj y deja de correrse:

```bash
tdcv2 people.tdc --seed demo --now 2026-04-23
```

Dos corridas con el mismo `--now` son idénticas byte por byte; dos corridas con un
`--now` distinto no lo son. La API de la biblioteca toma el mismo instante en
milisegundos desde la época: `now` en `TdcOptions` (TypeScript), `now=` en `TDC`
(Python), `Options.now(long)` (Java), `Options.NowMillis` (C#), `Options.now_millis`
(Rust). La sintaxis aceptada y el resto de la bandera están en
[`--now`](../reference/cli.md#--now--fijar-el-reloj).

## `count` — cuántos registros

`count` es cuántas veces se renderiza el bloque. Se define en
[`<env>`](configuration.md#top), vale **10** por omisión y lo sobrescriben la opción
`--count` del CLI o la opción `{ count }` de la API. El valor es un número entero, 0 o mayor,
escrito como cadena de texto. `count="0"` no imprime ningún registro, solo el texto de `<before>`
y `<after>`.

```xml
<env count="1000" seed="demo" local="en">
  ...
</env>
```

```bash
# Sobrescribir desde el CLI:
tdcv2 config.tdc --count 50
```

La propiedad importante: **una ejecución corta es el comienzo de una larga.** Todo
generador calcula el valor de una fila a partir de su **número de fila** y de la semilla,
nunca del total. Por eso las tres primeras filas de `count="3"` son exactamente las tres
primeras de `count="6"`:

`tdcv2 demo.tdc --count 3   vs   --count 6`

```
count=3        count=6
Michael        Michael
Marcus         Marcus
Phillip        Phillip
               Christopher
               Harrison
               Nicholas
```

`count` no _desplaza_ los datos, solo continúa la misma serie. Así que puede depurar con
`count="3"` sabiendo que los primeros registros serán idénticos con `count="1000"`.

### Una ejecución larga empieza por la corta

Con la misma semilla, una ejecución de 1000 filas equivale exactamente a las primeras 1000
filas de una ejecución de un millón. Si depura una configuración con 10 filas, la ejecución
grande empieza con esas mismas 10 filas.

**Cómo se mantienen las partes.** TDC reparte los valores por ventanas de filas.

- Con porcentajes enteros la ventana es de 100 filas. Cada 100 filas contienen las partes
  exactas: con `percent="60,40"` son exactamente 60 y 40, en un orden mezclado dentro de
  la ventana.
- Una lista de tres valores sin `percent` tiene una ventana de 300 filas, y cada valor
  aparece 100 veces en ella.
- Si `count` es múltiplo de la ventana, las partes son exactas. Si no lo es, en la última
  ventana, incompleta, son aproximadas. La columna `Gender`
  [de más abajo](#percent--proporciones-exactas) pide 60 y 40; con `seed="demo"`, 250
  filas salen 147 y 103 en lugar de 150 y 100, y las seis primeras son tres y tres: una
  simple muestra aleatoria.

El prefijo se ve en las propias filas. Con `percent="34,33,33"` y `seed="demo"`, una
ejecución de cuatro filas es el comienzo de una de ocho:

`tdcv2 grade.tdc  —  count=4 y count=8`

```
count=4:   B C A A
count=8:   B C A A C C C B
```

**Nombres y ciudades con frecuencias de los packs.** Su ventana es enorme, así que en la
práctica es una elección aleatoria por peso: los nombres frecuentes salen más a menudo.

**Las excepciones dependen de `count` por definición:**

- [`uniq`](../constructs/unique-values.md#top) sobre una combinación de campos: un grupo `<uniq>`, o
  `uniq="true"` sobre una secuencia compuesta. Para que las combinaciones no se repitan, TDC las
  acomoda a lo largo de toda la ejecución. `uniq="true"` sobre una sola columna no depende de
  `count`, salvo en un [`advanced_regex`](../generators/advanced-regex.md#top).
- `_total`, `_last`, las [estadísticas](../generators/stat.md#top), un
  [`pattern`](../generators/pattern.md#top) estirado sobre la ejecución y el total que se le
  comunica a un servicio [`http`](../generators/http.md#top).

### Nombres integrados que dependen del total

`_total`, el número de filas de toda la ejecución, cambia con `count`; `_count`, el número
de la fila actual, no. La misma configuración renderizada como
`${{_count}}/${{_total}}: ${{Name}}`:

`tdcv2 demo.tdc --count 3   vs   --count 6`

```
count=3            count=6
1/3: Michael       1/6: Michael
2/3: Marcus        2/6: Marcus
3/3: Phillip       3/6: Phillip
                   4/6: Christopher
                   5/6: Harrison
                   6/6: Nicholas
```

`_total` reporta honestamente `3` frente a `6`: por definición, se trata de toda la
ejecución.

## `percent` — proporciones exactas

Agregue `percent` a un generador [`text`](../generators/text.md#top) (o a un `<mix>`) y las
partes caen **exactamente**: cada ventana de 100 filas contiene cada valor justo tantas
veces como dice su porcentaje. La aleatoriedad queda solo en el _orden_ de las filas.

```xml
<sequence name="Gender">
  <gen type="text" value="Hombre,Mujer" percent="60"/>
</sequence>
```

Con `seed="demo"`, las primeras filas salen entremezcladas (el orden depende de la
semilla):

`tdcv2 gender.tdc  —  first rows`

```
Mujer
Hombre
Mujer
Hombre
Mujer
Hombre
```

Pero cuente **las** 100 filas y el reparto es exacto hasta el último registro:

`tdcv2 gender.tdc  (count=100)`

```
Hombre   60
Mujer    40
```

Exactamente 60 y 40, no «como 60 %». Cada 100 filas más repiten el reparto, así que
1000 filas son 600 y 400. Las seis primeras filas de arriba, tres y tres, muestran lo que
es una ejecución más corta que la ventana: una muestra de ella.

### Máscaras cortas — la lista de porcentajes puede ser más corta que la de valores

La máscara de arriba es apenas `percent="60"` y sin embargo hay dos valores. Una máscara
más corta que la lista [`value`](../generators/text.md#top) se expande: las posiciones llenas
fijan su porcentaje, y las posiciones vacías se reparten el resto hasta 100 en partes
iguales. Eso cubre la mayoría de los casos reales escribiendo muy poco:

| Máscara  | Para 2 / 4 / 5 valores se expande a |
| :------- | :---------------------------------- |
| `60`     | `60,40`                             |
| `,40`    | `60,40`                             |
| `,10,10` | `40,40,10,10`                       |
| `,,25,,` | `18.75,18.75,25,18.75,18.75`        |
| `46,`    | `46,13.5,13.5,13.5,13.5`            |

Las reglas: si la máscara está **completa**, sus números deben sumar 100. Si tiene
posiciones **vacías**, los números llenos deben sumar **no más de** 100 (el resto se
reparte entre los espacios en blanco).

### Partes que no se dividen de forma pareja

Tres calificaciones iguales son 33.33 % cada una, y un tercio de 100 no es un número
entero. Por eso la ventana crece hasta que cada parte es entera: tres partes iguales se
repiten cada 300 filas, 100 cada una.

```xml
<sequence name="Grade"><gen type="text" value="A,B,C" percent=",,"/></sequence>
```

`tdcv2 grade.tdc  (count=300)`

```
A   100
B   100
C   100
```

Con 100 filas esa ventana solo está llena en un tercio, así que los conteos son
aproximados: 31, 38 y 31 con `seed="demo"`. Si necesita un reparto exacto en cada 100
filas, escriba números enteros: `percent="34,33,33"` da 34, 33 y 33.

La regla general: TDC reduce las partes a los enteros más pequeños con la misma
proporción. Si suman 100 o menos, la ventana es el mínimo común múltiplo de esa suma y
100; si suman más, la ventana es la propia suma. `percent="12.5,87.5"` es 1 a 7, así que
su ventana es de 200 filas.

Las partes enteras explícitas se comportan igual de literalmente:

```xml
<sequence name="Tier"><gen type="text" value="gold,silver,bronze" percent="50,30,20"/></sequence>
```

`tdcv2 tier.tdc  (count=100)`

```
gold      50
silver    30
bronze    20
```

### Conteos pequeños — una muestra de la ventana

Una ejecución más corta que la ventana es una muestra de ella. Con `percent="50,50"` en la
columna `Gender` y `count="3"`, la mayoría de las semillas dan dos de un valor y uno del
otro, y algunas dan los tres iguales, como `seed="3"`. La parte se asienta a medida que la
ejecución crece, y vuelve a ser exacta en cada múltiplo de 100 filas.

### Dentro de un subconjunto — `percent` con un padre

Cuando la secuencia tiene un [`parent`](sequences.md#top), los porcentajes se miden **dentro
del subconjunto filtrado**, no a lo largo de toda la ejecución. Un reparto 70/30 de
usuarios activos es 70/30 _de las filas de ese padre_, calculado de forma independiente
por grupo. Ese es el fundamento de las
[dependencias jerárquicas](../guides/hierarchical-dependencies.md#top).

Las proporciones dentro de una rama `if=`, de un `<case>` de `<switch>` o de un `<case>` de
`<mix>` se cuentan igual, sobre las filas que toma esa rama.

Las filas de un grupo se cuentan de arriba abajo en el archivo, y las proporciones son exactas
en **cada centenar seguido**: las primeras 100 filas del grupo, las 100 siguientes, y así
sucesivamente. Con `percent="33,33,34"`, cualquiera de esos centenares contiene exactamente 33,
33 y 34, sin importar cuántas filas del archivo abarque.

### En `<mix>`

`percent` también gobierna `<mix>`, donde la longitud de la máscara se compara contra el
número de ramas `<case>` anidadas en lugar de una lista de valores. Si se omite `percent`,
los casos se distribuyen de forma pareja.

## Véase también

- **[Text](../generators/text.md#top)** — `percent` a fondo, incluidas las
  [máscaras cortas](../generators/text.md#máscaras-percent-cortas).
- **[Dependencias jerárquicas](../guides/hierarchical-dependencies.md#top)** — proporciones dentro de un subconjunto.
- **[Valores únicos](../constructs/unique-values.md#top)** — el diseño que sí cambia con `count`, y por qué.
- **[Salidas grandes](../guides/large-outputs.md#top)** — cómo funcionan las proporciones exactas durante el streaming.

---

← Anterior: [Salida y formato](./output-formatting.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Tres motores](./engines.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/core-concepts/determinism)**
