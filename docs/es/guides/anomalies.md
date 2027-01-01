<a name="top"></a>

[English](../../guides/anomalies.md#top) · [Русский](../../ru/guides/anomalies.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/anomalies)**

← Anterior: [Distribuciones estadísticas](./statistical-distributions.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Datos faltantes](./missing-data.md#top) →

---

# Anomalías y valores atípicos — `anomaly`

**Se usa cuando** está armando datos de prueba para un detector de anomalías, una
alerta de monitoreo o un modelo robusto frente a valores atípicos — cualquier cosa que
tenga que notar valores muy lejos del rango normal. Los datos reales siempre traen
algunos: un sensor trabado, un dedo que se resbaló al capturar, una transacción
sospechosa. El atributo `anomaly` inyecta esos picos **a propósito**, con la frecuencia
que usted elija, para que su pipeline tenga algo anormal a lo cual reaccionar.

Hay dos rutas, y esta página cubre las dos:

| Ruta                                                                          | El valor atípico se ve como    | Columna de verdad de referencia |
| :---------------------------------------------------------------------------- | :----------------------------- | :------------------------------ |
| `anomaly="p"` en un [`<gen>`](../generators/overview.md#top) que produce números | el valor base **× un factor**  | `anomaly_flag="Name"`           |
| `anomaly="true"` en un `<case>` dentro de un [`<mix>`](../reference/tags.md#top) | lo que sea que genere esa rama | `flag="Name"`                   |

Use la primera cuando un número «demasiado grande» ya es un buen valor atípico. Use la
segunda cuando el valor atípico necesita su propia forma — otro rango, un string
basura, un evento raro pero legítimo.

> [!NOTE]
> **Las salidas de ejemplo son ilustrativas**
>
> Los números de abajo son los que produce una corrida típica. Las extracciones exactas
> pueden cambiar según la versión del core y el `seed`; lo que queda fijo es la
> **estructura**: qué filas tienen pico lo decide el número de fila, así que la columna
> de verdad de referencia siempre concuerda con el valor.

![](../../img/guides/anomalies-missing.svg)

*El mismo generador, 80 filas, con cada modificador encendido por turnos.*

- **A** — la serie limpia
- **B** — con anomaly= — los puntos marcados son los valores atípicos inyectados
- **C** — con missing= — las marcas de abajo son filas que no produjeron ningún valor

## Cómo activarlo

Ponga `anomaly="p"` en un generador que produzca números, donde `p` es la fracción de valores (de 0
a 1) que se vuelven atípicos. El tamaño de cada pico lo da `anomaly_factor` (por
omisión `10`):

```xml
<gen type="number" distribution="normal" mean="50" sd="3" anomaly="0.15" anomaly_factor="8"/>
```

Exactamente el 15% de los valores se multiplica por 8, 15 filas de cada 100: las lecturas
normales quedan cerca de `50` y los valores atípicos aterrizan cerca de `400`. Un valor atípico es
exactamente el valor base **multiplicado** por el factor. Funciona **solo con decimales
simples**: un signo menos opcional, los dígitos `0`–`9` y una parte fraccionaria opcional,
como `48`, `-12` o `3.50`. Cualquier otro valor pasa sin cambios, y una lista sin ningún
decimal simple se rechaza de plano (`TDC243`) en vez de llevar un atributo que nunca
podría dispararse (vea [Detalles](#detalles)).

Un pico conserva la **forma** del valor al que sustituye: los mismos decimales y el mismo
ancho donde [`length=`](../generators/number.md#top) lo rellenaba con ceros. Un valor atípico
está lejos de los demás en valor, no en formato — una columna de identificadores de cinco
dígitos sigue teniendo cinco, y una columna declarada con `decimals="2"` conserva dos
decimales, así que sigue cargándose con el tipo con el que se declaró. El relleno solo añade,
así que un pico que de verdad superó el ancho conserva sus dígitos de más.

## Antes y después — la misma serie, con y sin picos

**Problema.** Si solo muestra la columna sucia, no puede distinguir un pico de un valor
genuinamente grande — ¿`460` es una falla o nada más una lectura alta? Necesita una
referencia limpia justo al lado.

**Herramienta.** Tome una lista de lecturas con
[`order="sequential"`](masks-and-case.md#top) (estrictamente en orden) y arme **dos**
columnas a partir de ella: `Clean` tal cual, y `Dirty` — la misma serie con `anomaly`.
Fila por fila el valor base coincide, así que cada pico salta a la vista: es el mismo
número, por el factor.

```xml
<env count="12" seed="demo">
  <sequence name="Clean"><gen type="text" value="48,50,46,52,49,51,47,53,50,48,52,49" order="sequential"/></sequence>
  <sequence name="Dirty"><gen type="text" value="48,50,46,52,49,51,47,53,50,48,52,49" order="sequential" anomaly="0.3" anomaly_factor="10"/></sequence>
</env>
...
<data>clean=${{Clean}} | dirty=${{Dirty}}</data>
```

`tdcv2 readings.tdc (12 filas)`

```
clean=48 | dirty=48
clean=50 | dirty=50
clean=46 | dirty=460
clean=52 | dirty=52
clean=49 | dirty=490
clean=51 | dirty=51
clean=47 | dirty=470
clean=53 | dirty=53
clean=50 | dirty=50
clean=48 | dirty=48
clean=52 | dirty=52
clean=49 | dirty=49
```

Tres filas se dispararon: `46 → 460`, `49 → 490`, `47 → 470` — exactamente ×10. No hace
falta ninguna anotación de «← atípico»: la referencia está a la izquierda, el pico a la
derecha, y la diferencia habla sola. `anomaly="0.3"` son 3 picos en cada 10 filas; las dos
últimas filas de aquí empiezan la decena siguiente.

**Por qué/cuándo.** Esta comparación lado a lado es la forma más rápida de comprobar que
`anomaly` hace lo que usted cree, antes de escalar a un dataset real.

## Qué tan alto es el pico — `anomaly_factor`

**Problema.** Un valor atípico «suave» (un poco arriba de lo normal) y uno «duro»
(varias veces mayor) los atrapan umbrales distintos. Necesita poder graduar la altura
del pico.

**Herramienta.** Cambie solo `anomaly_factor` y deje todo lo demás igual — la misma
secuencia, el mismo `seed`, el mismo `anomaly="0.25"`. Con la semilla, el nombre y la tasa
fijos, **las mismas filas hacen pico** siempre; lo único que cambia es su altura.

```xml
<gen type="text" value="48,50,46,52,49,51,47,53,50,48,52,49"
     order="sequential" anomaly="0.25" anomaly_factor="5"/>   <!-- luego 10, luego 20 -->
```

`anomaly_factor="5"` → `"10"` → `"20"`, las mismas 12 filas en cada caso:

`tdcv2 factor.tdc (12 filas, tres factores)`

```
factor=5    factor=10    factor=20
240         480          960
50          50           50
46          46           46
52          52           52
49          49           49
255         510          1020
235         470          940
53          53           53
50          50           50
48          48           48
52          52           52
245         490          980
```

La base de la fila 6 es `51`: `51×5=255`, `51×10=510`, `51×20=1020`. Las filas atípicas
(1, 6, 7, 12) son idénticas en las tres columnas — `anomaly_factor` controla solo la
**altura**, nunca **cuáles** filas hacen pico. (Qué filas hacen pico depende del `seed`
y del **nombre** de la secuencia: si le cambia el nombre, los picos se mueven.)

**Por qué/cuándo.** Barra el factor para encontrar dónde empieza y dónde deja de
dispararse el umbral de su detector, sin perturbar nada más.

Un factor `1` no cambia ningún valor, y la bandera queda en `false` en todas las filas —
`check` lo advierte (`TDC329`).

## Cuántos picos — la tasa `anomaly`

**Problema.** Una falla rara (una en cien) y el ruido constante necesitan umbrales
distintos. El valor de `anomaly` es justamente lo que fija cada cuánto ocurre un pico.

**Herramienta.** Fije el valor base en `50` para que un pico (`500`) se vea de un
vistazo. Columna izquierda con `anomaly="0.1"`, columna derecha con `anomaly="0.5"`, 20
filas:

```xml
<env count="20" seed="demo">
  <sequence name="Low"> <gen type="number" value="50" anomaly="0.1" anomaly_factor="10"/></sequence>
  <sequence name="High"><gen type="number" value="50" anomaly="0.5" anomaly_factor="10"/></sequence>
</env>
...
<data>rate 0.1: ${{Low}}   rate 0.5: ${{High}}</data>
```

`value="50"` en un `number` es una constante: toda la columna vale 50 hasta que una
anomalía eleva una fila a 500. Use `number` en lugar de una lista `text` de un solo
elemento siempre que la columna contenga números: una lista de texto se comprueba
leyéndola, así que una lista mixta como `value="hello,50"` acepta `anomaly=` y luego
hace pico solo donde cae un número, entregando menos que la tasa pedida. En `number`
cada valor es un número por construcción, así que la tasa declarada es la entregada.

`tdcv2 rate.tdc (20 filas)`

```
rate 0.1:  50   rate 0.5: 500
rate 0.1:  50   rate 0.5:  50
rate 0.1:  50   rate 0.5: 500
rate 0.1:  50   rate 0.5: 500
rate 0.1:  50   rate 0.5:  50
rate 0.1:  50   rate 0.5: 500
rate 0.1:  50   rate 0.5: 500
rate 0.1: 500   rate 0.5:  50
rate 0.1:  50   rate 0.5:  50
rate 0.1:  50   rate 0.5:  50
rate 0.1:  50   rate 0.5:  50
rate 0.1:  50   rate 0.5:  50
rate 0.1:  50   rate 0.5: 500
rate 0.1:  50   rate 0.5: 500
rate 0.1:  50   rate 0.5:  50
rate 0.1: 500   rate 0.5: 500
rate 0.1:  50   rate 0.5:  50
rate 0.1:  50   rate 0.5:  50
rate 0.1:  50   rate 0.5: 500
rate 0.1:  50   rate 0.5: 500
```

La columna izquierda hizo pico 2 veces de 20; la derecha, 10: exactamente las tasas
pedidas.

La tasa se reparte igual que [`percent=`](../core-concepts/determinism.md#top), no se sortea en
cada fila: `0.1` es 1 pico en cada 10 filas, `0.05` son 5 en cada 100, y lo único aleatorio
es el orden dentro de ellas. Una corrida que termina a mitad de una centena queda a una o dos
filas de la tasa. En una columna con `parent=`, o en un `<case>`, la tasa se cuenta sobre las
filas que llegan a ella, y en una columna con
[`repeat=`](../constructs/multiple-values.md#top), sobre los elementos de las listas. Un valor
que no puede hacer pico, como una palabra, ocupa su turno de todos modos.

`anomaly` se combina con un rango, una [distribución](../generators/number.md#top) y
[`missing`](../generators/overview.md#top). Las columnas que se calculan o se toman enteras lo
rechazan (`TDC015`): [`formula`](../generators/formula.md#top),
[`running`](../generators/running.md#top), [`stat`](../generators/stat.md#top),
[`pool`](../pools/overview.md#top) y una [`date`](../generators/date.md#top) con `of=`. En las tres
primeras, ponga `anomaly` en la columna numérica que leen.

**Por qué/cuándo.** Ajuste la tasa al fenómeno que está modelando — un defecto raro en
`0.01`, un sensor descompuesto y parlanchín en `0.4`.

## La columna de verdad de referencia — `anomaly_flag`

**Problema.** Los valores atípicos ya están inyectados, pero para **calificar a un
detector** hace falta la respuesta correcta: exactamente cuáles filas son anómalas.
Viendo solo los números, un pico por falla es indistinguible de una lectura
legítimamente alta.

**Herramienta.** Agregue `anomaly_flag="Name"` junto a `anomaly` y TDC crea una **nueva
columna** — una secuencia llamada `Name` con `true`/`false`, en `true` precisamente en
las filas que hicieron pico:

```xml
<gen type="number" distribution="normal" mean="50" sd="3"
     anomaly="0.2" anomaly_factor="8" anomaly_flag="IsOutlier"/>
...
<data>${{Reading}},${{IsOutlier}}</data>
```

`tdcv2 labeled.tdc`

```
45,false
48,false
49,false
408,true
52,false
52,false
47,false
49,false
```

`408` (51 × 8) queda marcado como `true`; las lecturas ordinarias quedan en `false`.
La bandera se calcula a partir de **la misma** decisión que produjo el pico, así que las
dos nunca pueden contradecirse — y esto se cumple en todos los motores, con cualquier
volumen.

La bandera marca un valor que **cambió**, no una fila que fue elegida. Un pico de `0`
sigue siendo `0` (0 × 10 = 0), así que la bandera de esa fila es `false`. Un factor `0`
convierte `5` en `0` — eso es un cambio, y la bandera es `true`.

Esa promesa decide el único caso en que podrían: una celda que
[`missing`](../reference/attributes.md#top) dejó en blanco ya no tiene pico que describir, así
que su bandera es `false`. Una etiqueta que dijera «atípico» junto a una celda vacía
enseñaría algo falso al detector en cada una de esas filas, y el sorteo de la anomalía no
sabe nada del blanqueo.

En una **columna que se repite** la bandera es una lista paralela a los valores: el
elemento _k_ de la bandera dice si el elemento _k_ del valor recibió un pico.

```xml
<env count="4" seed="demo">
  <sequence name="Amounts"><gen type="text" value="200,20,10" repeat="3" anomaly="0.3" anomaly_flag="Spiked"/></sequence>
</env>
<block><line><data>${{Amounts}} | ${{Spiked}}</data></line></block>
```

`tdcv2 amounts.tdc`

```
20,20,100 | false,false,true
2000,200,20 | true,false,false
200,10,100 | false,false,true
10,2000,200 | false,true,true
```

En la fila 2, el `200` se sorteó tal cual; el `200` de la fila 4 es un `20` con pico.
Solo la bandera los distingue. La forma de lista vale para toda
columna que se repite: una lista de texto, un pack, un archivo o un valor sorteado. Antes
de 0.6.0, una columna repetida de lista de texto, pack o archivo no imprimía bandera en el
motor en memoria e imprimía un solo `false` en los motores de streaming, incluso junto a
un pico.

**La bandera es una columna común y corriente**, así que puede filtrar por ella con
[`if`](../core-concepts/output-formatting.md#top). Quédese solo con los valores atípicos
usando `if="IsOutlier"` (lee la veracidad de la fila, igual que los integrados
`_first`/`_last`):

```xml
<block><line if="IsOutlier"><data>outlier: ${{Reading}}</data></line></block>
```

`tdcv2 outliers-only.tdc (20 lecturas)`

```
outlier: 408
outlier: 384
outlier: 360
outlier: 392
```

`anomaly="0.2"` sobre 20 lecturas da exactamente 4 anomalías — un dataset etiquetado listo para medir la
precisión y el recall de un detector.

**Por qué/cuándo.** Cada vez que necesite _medir_ un detector, no solo alimentarlo. Note
que `anomaly_flag` sin `anomaly` es un error: no hay nada que marcar.

La bandera necesita una secuencia cuyo valor sea ese único `<gen>`. Añada al cuerpo una segunda parte — otro `<gen>`, un literal `<data>` o un `name=` que convierta el generador en un campo — y no queda dónde poner una columna por fila, así que la configuración se rechaza ([`TDC283`](../reference/errors.md#top)) en lugar de ejecutarse sin ella. Mueva el generador a su propia `<sequence>`; así también obtiene el valor como columna propia.

## Un valor atípico a la medida — `flag` en un `<mix>`

**Problema.** `anomaly="p"` solo sabe multiplicar. A veces el valor atípico tiene que
verse distinto — su propio rango, su propio texto, un evento raro pero legítimo — y aun
así usted quiere una columna de respuesta honesta que diga cuáles filas son las raras.

**Herramienta.** Describa el valor atípico como su propia rama de un
[`<mix>`](../reference/tags.md#top), marque ese [`<case>`](../reference/tags.md#top) con
`anomaly="true"` y pídale al mix una columna de respuesta con
[`flag="Name"`](../reference/attributes.md#top). Aquí las temperaturas normalmente andan en
`20–24`, pero una cuarta parte de las veces un sensor trabado marca `90–99`:

```xml
<env count="12" seed="sensor-2026">
  <sequence name="Id"><gen type="increment" value="1"/></sequence>
  <mix name="Temp" percent="75,25" flag="Bad">
    <case><gen type="number" value="20..24"/></case>
    <case anomaly="true"><gen type="number" value="90..99"/></case>
  </mix>
</env>
<block>
  <line><data>${{Id}},${{Temp}},${{Bad}}</data></line>
</block>
```

Las columnas son `id`, `temp`, `bad`:

`tdcv2 sensor.tdc (12 filas)`

```
1,23,false
2,21,false
3,22,false
4,96,true
5,24,false
6,92,true
7,21,false
8,20,false
9,20,false
10,23,false
11,21,false
12,98,true
```

Cuatro de doce filas toman la rama del valor atípico, y `bad` está en `true` en todas
ellas. La etiqueta viene de **la misma elección** que escogió la rama, así que no puede
desviarse del valor.

**Por qué/cuándo.** `anomaly="true"` en un `<case>` es **solo una etiqueta**: no inyecta
nada y no cambia nada; el valor atípico lo produce enteramente el generador de la rama
(`<gen type="number" value="90..99"/>`). Eso significa que usted controla con exactitud
cómo se ve el valor atípico — a diferencia de `anomaly="p"`, que solo puede escalar un
número.

### Las dos mitades solo funcionan juntas

TDC verifica que la etiqueta y la columna estén ambas presentes:

| Lo que escribió                                    | Lo que dice TDC                                                |
| :------------------------------------------------- | :------------------------------------------------------------- |
| `anomaly="true"`, pero el `<mix>` no tiene `flag=` | error `TDC203` — la etiqueta no tiene a dónde ir               |
| `flag=`, pero ningún `<case>` está marcado         | error `TDC202` — la columna quedaría toda en `false`           |
| `flag=` en un `<mix>` **anidado**                  | error `TDC203` — solo un mix con nombre es dueño de la columna |

### En Parquet — un tipo de verdad

Cuando exporta a Parquet, la columna de respuesta se vuelve un `BOOLEAN` genuino y los
valores conservan su tipo numérico, sin un solo `type=` de por medio. Un archivo tipado
necesita sus columnas **con nombre**, así que el `<block>` lo dice — un
`<data name="…">` por columna en lugar de una línea de comas:

```xml
<block>
  <line>
    <data name="id">${{Id}}</data>
    <data name="temp">${{Temp}}</data>
    <data name="bad">${{Bad}}</data>
  </line>
</block>
```

El contenedor lo elige la extensión de la salida — no hay bandera `--format`:

`tdcv2 sensor.tdc -o sensor.parquet (esquema)`

```
id     INT64    REQUIRED
temp   INT64    REQUIRED
bad    BOOLEAN  REQUIRED
```

El tipo del valor se infiere solo cuando **todas** las ramas coinciden (aquí las dos son
números). Si una rama regresa un número y otra una palabra, la columna se queda como
texto: TDC nunca adivina un tipo del que no está seguro. Vea **[Formatos de
salida](output-formats.md#top)**.

### Más maneras de usarlo

- **Calificar un limpiador de datos.** Marque una rama que emita basura — una dirección
  malformada, un teléfono vacío — y vea cuántas filas marcadas elimina realmente el
  limpiador.
- **Varios tipos de defecto.** Puede marcar más de una rama; `flag` se pone en `true` en
  todos los casos marcados a la vez.
- **Marcar un «evento raro».** La marca no tiene que significar _descompuesto_: puede
  señalar un caso raro pero perfectamente legítimo que su modelo igual debería aprender
  a atrapar.

## Detalles

- **Determinista.** El mismo `seed` da los mismos valores atípicos, en las mismas filas.
  Vea [Determinismo y proporciones](../core-concepts/determinism.md#top).
- **Cualquier motor, cualquier volumen.** Los valores atípicos se deciden por número de
  fila, así que las corridas en memoria y en disco coinciden exactamente.
- **Solo decimales simples, y decide el valor — no el `type=`.** En los ejemplos de
  arriba la lista está escrita como `type="text"`, pero los valores _son_ decimales
  simples, así que `anomaly` los multiplica. Póngalo en una columna de nombres y los valores pasan sin
  cambios. `check` lo señala cuando la lista entera está escrita en la configuración
  (`TDC243`): allí ve todos los candidatos. Cuando los valores vienen de un **pack, un
  archivo o una regex** no puede verlos, así que ahí `anomaly=` sobre una columna de
  nombres pasa en silencio. Si una columna que debería tener picos sale limpia, esto es lo
  primero que hay que mirar. Una fecha se rechaza igual, salvo que su `format` imprima un
  número, como `YYYY`.
- **`anomaly="0"`** significa que no hay valores atípicos.

**Qué cuenta como decimal simple.** Un signo menos opcional, luego los dígitos `0`–`9`, y
opcionalmente un punto y más dígitos. Una celda vacía, `0x10`, `1e3`, `+7`, `1_000` y los
dígitos de otra escritura no son decimales simples: salen sin cambios, y su bandera es
`false`. La bandera es `true` solo donde un valor de verdad recibió un pico, nunca junto a
una palabra. `TDC243` cuenta igual, así que `value="0x10,1e3,+7"` se rechaza como una
lista sin nada que perturbar. Con `anomaly="1"`, cada valor apto recibe un pico:

```xml
<env count="6" seed="demo">
  <sequence name="V"><gen type="text" value="48,,0x10,1e3,-12,3.50" order="sequential" anomaly="1" anomaly_flag="Spiked"/></sequence>
</env>
<block><line><data>[${{V}}] ${{Spiked}}</data></line></block>
```

`tdcv2 plain.tdc`

```
[480] true
[] false
[0x10] false
[1e3] false
[-120] true
[35.00] true
```

Antes de 0.6.0, cada lenguaje leía los números con su propio parser, así que la misma
configuración podía dar picos a valores distintos: una celda vacía podía salir como un `0`
con pico, `0x10` como `0160`, y `1e3` y `+7` perdían su exponente y su signo. En algunos
lenguajes la bandera también podía marcar `true` junto a una palabra que nada había
cambiado. Ahora una sola regla vale en los cinco lenguajes y en todos los motores.

## Vea también

- **[Generador number](../generators/number.md#top)** — rangos y distribuciones a los
  cuales enganchar `anomaly`.
- **[Panorama de generadores](../generators/overview.md#top)** — `missing=` y `anomaly=`
  lado a lado, ambos aplicados después de producir el valor.
- **[Referencia de etiquetas](../reference/tags.md#top)** — `<mix>` y `<case>`, la
  ramificación sobre la que se apoya la ruta del valor atípico a la medida.
- **[Salida y formato](../core-concepts/output-formatting.md#top)** — la expresión `if` que
  filtra por una columna de verdad de referencia.

---

← Anterior: [Distribuciones estadísticas](./statistical-distributions.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Datos faltantes](./missing-data.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/anomalies)**
