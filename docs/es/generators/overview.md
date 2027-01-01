<a name="top"></a>

[English](../../generators/overview.md#top) · [Русский](../../ru/generators/overview.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/overview)**

← Anterior: [Tres motores](../core-concepts/engines.md#top) · **[Contenido](../README.md#top)** · Siguiente: [text](./text.md#top) →

---

# Generadores

Un `<gen>` es una fábrica de datos. Su atributo `type` elige **cuál** generador se
usa; todos los demás atributos son parámetros de ese generador. Un generador produce
los valores de una [secuencia](../core-concepts/sequences.md#top):

```xml
<sequence name="Status">
    <gen type="text" value="new,active,closed"/>
</sequence>
```

`tdcv2 demo.tdc`

```
active
new
closed
active
closed
```

Las salidas de ejemplo de esta página son ilustrativas: los valores exactos dependen
de la semilla y pueden cambiar entre versiones del núcleo. Lo que sí es estable es la
**forma** del resultado: el formato, las cantidades y la distribución.

## Dónde puede vivir un generador

Un `<gen>` vive **donde se declaran los datos**:

- dentro de una [`<sequence>`](../core-concepts/sequences.md#top) —simple, compuesta por
  valor, compuesta o condicional—, llenando `count` valores (o tantos como tenga el
  subconjunto filtrado, si la secuencia tiene `parent`). «Un arreglo de `count` valores»
  es el modelo con el que conviene razonar; el motor por omisión los produce fila por
  fila mientras el archivo se transmite, sin guardar nunca el arreglo;
- dentro de un [`<case>`](../reference/tags.md#top) de un [`<mix>`](../reference/tags.md#top) —
  una rama de un reparto porcentual.

Varios `<gen>` pueden compartir un mismo cuerpo de secuencia, y `name` decide en qué
se convierte cada uno. Deje un generador **sin nombre** y su valor se concatena en el
valor propio de la secuencia, junto con cualquier literal `<data>` a su lado: una
[secuencia compuesta por valor](../core-concepts/sequences.md#una-secuencia-compuesta-por-valor).
Póngale `name` y pasa a ser un campo propio, que se lee como `${{Secuencia.Campo}}`:
una [secuencia compuesta](../core-concepts/sequences.md#una-secuencia-compuesta). Los
dos se mezclan libremente en un mismo cuerpo.

**No** se permite directamente en el bloque de salida. Un `<gen>` colocado como hijo
de [`<line>`](../core-concepts/output-formatting.md#top) es el error `TDC131`: ese bloque
solo da formato al texto, no genera nada. Para poner un valor generado en la salida,
declare una secuencia con nombre y refiérase a ella con `${{Nombre}}` — vea
[Salida y formato](../core-concepts/output-formatting.md#top).

## Atributos comunes

Estos atributos son comunes a los generadores; el resto dependen de `type`.

| Atributo  | Obligatorio | Qué hace                                                                                                                                                                                                                     |
| :-------- | :---------- | :--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `type`    | **sí**      | Cuál generador se usa (vea la tabla de abajo)                                                                                                                                                                                |
| `name`    | no          | Convierte el generador en un **campo** de su secuencia, que se lee como `${{Secuencia.Campo}}`. Sin él, el valor se suma al [valor propio de la secuencia](../core-concepts/sequences.md#una-secuencia-compuesta-por-valor) |
| `if`      | no          | Condición de rama dentro de una [secuencia condicional](../core-concepts/sequences.md#top) — gana el primer `<gen>` verdadero                                                                                                   |
| `comment` | no          | Comentario libre, el motor lo ignora                                                                                                                                                                                         |

`type` y `comment` funcionan en todas partes. [`running`](running.md#top), [`stat`](stat.md#top) y
[`pool`](../pools/overview.md#top) no aceptan ni `name` ni `if`; [`formula`](formula.md#top) y una
[`date` con `of=`](date.md#un-intervalo-una-fecha-medida-desde-otra-fecha) aceptan `if` pero no `name`. Cada uno tiene su propia
secuencia: refiérase a ella.

## Los generadores

Cada tipo tiene su propia página, con todos sus parámetros y ejemplos resueltos.

| `type`                                    | Produce                                                             |
| :---------------------------------------- | :------------------------------------------------------------------ |
| [`text`](text.md#top)                        | Un valor de un conjunto — uniforme, o con `percent` exacto          |
| [`number`](number.md#top)                    | Un entero dentro de un rango, o una cadena de dígitos de ancho fijo |
| [`template`](template.md#top)                | Datos realistas integrados e identificadores técnicos               |
| [`file`](file.md#top)                        | Valores leídos de sus propios archivos y columnas CSV               |
| [`date`](date.md#top)                        | Una fecha o fecha-hora dentro de un rango y con un formato          |
| [`symbol`](symbol.md#top)                    | Una cadena de caracteres de un conjunto o alfabeto con nombre       |
| [`regex`](regex.md#top)                      | Una cadena que corresponde a una expresión regular finita           |
| [`advanced_regex`](advanced-regex.md#top)    | Regex más elección ponderada entre alternativas                     |
| [`increment` / `decrement`](counters.md#top) | Contadores ascendentes y descendentes                               |
| [`timeseries`](timeseries.md#top)            | Una serie de tiempo — tendencia + estacionalidad + ruido            |
| [`pattern`](pattern.md#top)                  | Una distribución con la forma de una curva dibujada                 |
| [`http`](http.md#top)                        | Valores que responde su propio servicio, por lotes                  |
| [`pool`](../pools/overview.md#top)           | Un miembro entero de un `<pool>` — un registro, no un valor         |
| [`running`](running.md#top)                  | Un total que se arrastra por la columna — un saldo, un máximo       |
| [`stat`](stat.md#top)                        | Un número para toda la ejecución — una media, un total, un máximo   |
| [`formula`](formula.md#top)                  | Aritmética sobre las demás columnas de la misma fila                |

**Los identificadores son plantillas.** Los UUID, los IBAN, los números de tarjeta de
crédito, los SHA de git y las identificaciones nacionales son rutas de
[`template`](template.md#top): las globales bajo el
prefijo `common.` (por ejemplo `common.id.uuid`) y las de cada país bajo su país (por
ejemplo `usa.docs.ssn`). Las rutas están en la página de [`template`](template.md#top) y en el
[catálogo de identificadores](../reference/identifiers.md#top); el
[catálogo de packs](../data-packs/catalogue.md#top) muestra qué contiene cada pack.

## Proporciones declaradas, o un sorteo de una fuente

En esa tabla conviven generadores de dos clases, y responden de forma distinta a «¿con qué
frecuencia aparece cada valor?». Vale la pena saber cuál tiene en la mano.

**Declaró las proporciones — las obtiene exactas.** TDC reparte las partes por ventanas de
filas y baraja el orden dentro de cada ventana. `percent="30,70"` es 3 y 7 en cada 10 filas, no «más o menos».
Si no las indica, son iguales, y iguales también es exacto:

`10 valores sobre 1000 filas`

```
text:  100 100 100 100 100 100 100 100 100 100
```

Eso cubre [`text`](text.md#top) y [`<mix>`](../constructs/mix.md#top),
[`number`](number.md#top) **cuando su `percent` reparte grupos de `length`** —`length="2,3"
percent="70,30"` sobre mil filas da exactamente 700 y 300— y una lista simple de
[`file`](file.md#top), cuyas líneas cuentan como partes iguales. Una ejecución que se corta a
mitad de una ventana se aparta de las partes en una o dos filas; vea
[Determinismo y proporciones](../core-concepts/determinism.md#una-ejecución-larga-empieza-por-la-corta).

> [!CAUTION]
> **`missing=` en el mismo generador cambia los conteos**
>
> Primero se reparten las partes, y `missing=` vacía celdas después sin mirar qué valor
> tienen. Así que `percent="90,10" missing="0.5"` sobre mil filas da exactamente 500 vacías
> y unas 450 y 50 de los dos valores: la PROPORCIÓN de los que sobreviven queda cerca de
> 90:10, y los conteos absolutos no son los que daría `percent` por sí solo.
>
> No es un desliz de redondeo, y ningún orden lo arregla: las dos peticiones son
> incompatibles. Exactamente 100 filas `fail` Y medio archivo vacío haría que `fail` fuera
> 100 de los 500 valores supervivientes, es decir un 20 %, no el 10 % pedido. Si necesita un
> número exacto de un valor en el archivo terminado, no ponga `missing=` en ese generador.

Un valor de [`number`](number.md#top) es de la otra clase. `value="1..10"` sortea, y sobre mil
filas los diez valores salen `108 93 110 90 83 95 110 101 101 109` — la dispersión de un
sorteo, no una cuota. Una lista en `number`, como `value="10,20,35"`, se sortea igual. Si
los conteos importan, escriba la lista en `text`.

**Apuntó a un pool — obtiene un sorteo.** Un [pool](../pools/overview.md#top) es un conjunto
en el que mete la mano una vez por fila, de forma independiente. Sobre esas mismas 1000
filas los recuentos caen donde los deja el azar:

`los mismos 10 valores, leídos de un pool`

```
pool:   82  82  90  94 104 105 106 110 111 116
```

Esto no es una versión débil de lo primero. Nadie declaró una proporción, así que no hay
ninguna que respetar: un pool se comporta como sacar de un sombrero, y por eso parece
uso real y no un cuadrante de turnos.

**Cuando un archivo necesita proporciones, las toma de los datos.** Un CSV que sabe con
qué frecuencia se vende cada artículo lo dice en una columna, y
[`weight="sales"`](../guides/coherent-data.md#top) hace que las filas la sigan, repartidas
por ventanas como con `percent`. Ese es el lugar honesto para los números: un catálogo de
3.000 artículos tiene sus frecuencias en el archivo, no en su configuración. Cuando los
pesos suman un número grande, la ventana es igual de larga, pero las partes también se
mantienen dentro de ella: cada conteo se aparta de su peso en una o dos filas.

## Dar formato al valor generado

Un puñado de atributos funciona en casi cualquier `type`. El valor se genera como
siempre y luego se reacomoda de salida — al generador no le importa cuál de estos
atributos se le haya puesto.

`formula`, `running`, `stat`, `pool` y una `date` con `of=` rechazan los atributos de abajo
(`TDC015`). Dé formato a esos valores donde se imprimen: `${{Total|mask:x}}`. La regla está
en la [referencia de generadores](../reference/generators.md#top).

### `case=` / `mask=` — mayúsculas/minúsculas y máscaras de presentación

**Úselo cuando** el valor crudo es correcto pero debe _verse_ de cierta manera: una
columna que tiene que ir toda en mayúsculas, o un número simple que debe leerse como
un identificador con formato.

`case=` cambia entre mayúsculas y minúsculas; `mask=` reparte y reacomoda los
caracteres dentro de una plantilla fija. Ambos envuelven al generador **completo**. El
ejemplo de abajo pasa las mismas cuatro ciudades de Estados Unidos por tres
secuencias: el valor crudo, y luego la misma lista con `case="lower"` y
`case="upper"`. `order="sequential"` mantiene las ciudades al mismo paso para que las
columnas queden alineadas.

```xml
<sequence name="Raw"><gen type="text" value="New York,Chicago,Denver,Austin" order="sequential"/></sequence>
<sequence name="Low"><gen type="text" value="New York,Chicago,Denver,Austin" order="sequential" case="lower"/></sequence>
<sequence name="Up"><gen type="text" value="New York,Chicago,Denver,Austin" order="sequential" case="upper"/></sequence>
...
<data>${{Raw}}  ->  lower: ${{Low}}  |  upper: ${{Up}}</data>
```

`tdcv2 cities.tdc`

```
New York  ->  lower: new york  |  upper: NEW YORK
Chicago  ->  lower: chicago  |  upper: CHICAGO
Denver  ->  lower: denver  |  upper: DENVER
Austin  ->  lower: austin  |  upper: AUSTIN
```

Una `mask=` hace el mismo truco para identificadores «bonitos»: un
`37898432363` pelón con `mask="xxx-xxx-xxx xx"` sale como `378-984-323 63`. Cada
ranura de máscara (`x`, `w`, `*`), cada modo de `case` y las cadenas de filtros de
varios pasos se explican a fondo en
**[Máscaras y mayúsculas](../guides/masks-and-case.md#top)**.

### `order=` / `cycle=` — el orden de los valores

**Úselo cuando** los valores deban salir en una secuencia fija y no al azar: los
nombres de los meses en orden de calendario, una lista de catálogo recorrida de
arriba abajo, o dos columnas que tienen que quedar alineadas (como en el ejemplo de
arriba).

Por omisión, `order="random"`. Ponga `order="sequential"` y la fila _i_ toma el
_i_-ésimo valor en orden, volviendo al inicio cuando la lista se acaba.
`cycle="false"` convierte esa vuelta al inicio en un error explícito — útil cuando
quedarse sin valores debe ser una falla y no una repetición silenciosa.

Ambos los leen los tres generadores que tienen **algo que recorrer**: `text` (su lista
separada por comas), `file` (sus líneas o su columna CSV) y `date` (su `range=`,
recorrido en unidades de `step=`). En cualquier otro tipo no hay nada que recorrer —un
sorteo nunca se agota—, así que el motor los rechaza (TDC015) en vez de aceptar una
petición que no puede cumplir.

```xml
<sequence name="Rand"><gen type="text" value="Jan,Feb,Mar"/></sequence>
<sequence name="Seq"><gen type="text" value="Jan,Feb,Mar" order="sequential"/></sequence>
...
<data>random=${{Rand}}   sequential=${{Seq}}</data>
```

`tdcv2 order.tdc (7 rows)`

```
random=Feb   sequential=Jan
random=Feb   sequential=Feb
random=Mar   sequential=Mar
random=Jan   sequential=Jan
random=Feb   sequential=Feb
random=Mar   sequential=Mar
random=Jan   sequential=Jan
```

Lo mismo aplica a los archivos: `<gen type="file" src="cities.txt" order="sequential"/>`
recorre el archivo línea por línea. Todos los detalles en
**[Máscaras y mayúsculas](../guides/masks-and-case.md#top)**.

#### Varios valores por fila — `repeat="N"`

Añada un [`repeat`](../constructs/multiple-values.md#top) fijo y la fila tomará **N valores**
del recorrido en vez de uno. El recorrido continúa de una fila a otra, así que el elemento
_k_ de la fila _r_ es el valor de origen _r_×N+_k_:

```xml
<sequence name="Step"><gen type="text" value="created,paid,shipped,delivered" repeat="4" order="sequential"/></sequence>
```

`tdcv2 steps.tdc (3 filas)`

```
created,paid,shipped,delivered
created,paid,shipped,delivered
created,paid,shipped,delivered
```

Cuatro pasos sobre una lista de cuatro es la lista entera en cada fila, que es como se
escribe el [ciclo de vida completo](../constructs/relational-tables.md#top) de un registro en
una sola secuencia. Sobre una lista más corta las filas difieren: `value="a,b,c"` con
`repeat="2"` da `a,b`, luego `c,a`, luego `b,c`.

Continuar en vez de reiniciar es lo que hace que `repeat="1"` signifique exactamente lo
mismo que `order="sequential"` a solas: la misma columna, no un caso especial.

Dos formas se rechazan en vez de adivinarse. **Un `repeat="2..5"` por rango** (`TDC254`):
un recorrido avanza un número fijo de valores por fila, y una fila cuya longitud viene de
la [cuota de longitudes](../constructs/multiple-values.md#top) no tiene ese número. **Una
`date` recorrida** (`TDC254`): lleva un instante junto a su texto, y una fila con varias
fechas no tiene uno solo que dar a `of=` y `plus=`. `distinct="true"` también se rechaza
(`TDC307`): una fila recorrida no sortea nada, así que no hay sorteo que hacer sin
reemplazo.

### `missing=` / `anomaly=` — vacíos y valores atípicos

**Úselo cuando** necesite datos que se parezcan al mundo real, donde algunos campos
vienen vacíos y unos cuantos valores quedan muy fuera del rango normal. `missing=`
inyecta celdas vacías (huecos que faltan de manera completamente aleatoria);
`anomaly=` inyecta valores atípicos para que un pipeline o un modelo río abajo tenga
algo anormal con qué lidiar. Ambos se ponen en el generador igual que `case=` y se
aplican después de producir el valor. Los dos son proporciones, tan exactas como las de
`percent=`: `missing="0.3"` son 3 celdas vacías en cada 10 filas.

Estas perillas modelan el realismo más que el valor base. Se diferencian en aquello sobre lo que pueden actuar: `missing=` vacía la
celda sea cual sea su contenido, mientras que `anomaly=` **multiplica**, así que solo
muerde en valores que se leen como números. Una cadena numérica de una lista `text` se
multiplica; un nombre a su lado pasa sin cambios, y una lista `text` sin ningún número se
rechaza. Las reglas completas están en
**[Anomalías y valores faltantes](../guides/anomalies.md#top)**.

---

← Anterior: [Tres motores](../core-concepts/engines.md#top) · **[Contenido](../README.md#top)** · Siguiente: [text](./text.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/overview)**
