<a name="top"></a>

[English](../../constructs/mix.md#top) · [Русский](../../ru/constructs/mix.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/constructs/mix)**

← Anterior: [Visión general](./overview.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Tablas de consulta (switch)](./switch.md#top) →

---

# El bloque `<mix>`

**Úselo cuando** las proporciones de una columna no son iguales _y_ además cada
variante es más que una sola palabra. Los datos reales son desparejos: casi todos
los pedidos están `paid` y muy pocos `cancelled`; casi todas las cuentas son `free`
y muy pocas `premium`. Usted quiere una columna donde las variantes aparezcan en
**proporciones fijas** — ni repartidas por igual, ni como ruido aleatorio.

`<mix>` es una **distribución**: una fuente con nombre que reparte sus variantes —
las ramas [`<case>`](#una-distribución-con-nombre) — entre las filas en porcentajes
exactos. Piénselo como una [`<sequence>`](../core-concepts/sequences.md#top) cuyos
valores se distribuyen por `percent`, salvo que cada rama puede ser todo un
compuesto de literales y generadores en vez de un único valor simple. El reparto es
determinista para una [`seed`](../core-concepts/determinism.md#top) dada.

Las salidas de ejemplo que siguen son ilustrativas — los valores exactos que produce
una `seed` dada pueden cambiar entre versiones del core, pero los **conteos** que
garantiza una máscara `percent` nunca cambian.

![](../../img/guides/mix-percent.svg)

*Lo declarado frente a lo producido, sobre 1000 filas. No de manera aproximada: los conteos caen exactamente en las proporciones declaradas.*

- **band** — los porcentajes escritos en la configuración
- **made** — la proporción que realmente se produjo

## Una distribución con nombre

`<mix>` va **directamente en [`<env>`](../core-concepts/configuration.md#top)**, justo
al lado de `<sequence>` — no hace falta ningún envoltorio, basta con darle un
`name`. El valor se lee con `${{Nombre}}`, exactamente igual que cualquier otra
fuente con nombre:

```xml
<env count="100" seed="demo" inject="${{%}}">
    <mix name="Code" percent="25,70">
        <case><gen type="text" value="A"/></case>
        <case><gen type="text" value="B"/></case>
        <case><gen type="text" value="C"/></case>
    </mix>
</env>
<block>
    <line><data>${{Code}}</data></line>
</block>
```

Las primeras filas no dicen nada — las proporciones solo se ven a lo largo de toda
la muestra:

`tdcv2 code.tdc (primeras 6 filas)`

```
B
A
A
A
A
B
```

Cuente las 100 filas y el reparto es exacto:

`tdcv2 code.tdc (count=100, con conteo)`

```
A   25
B   70
C    5
```

Exactamente `25 / 70 / 5`. La máscara fija las dos primeras proporciones; la tercera
rama se lleva el **resto**, `100 − 25 − 70 = 5`. Esto no es «como 25 %»: cada 100 filas
contienen exactamente 25 / 70 / 5, por la misma regla que gobierna
[`percent`](../generators/text.md#top) en el generador `text`.

### Cambie las proporciones y cambia el reparto

Las mismas ramas `A/B/C`, pero con `percent="60,30"`:

```xml
<mix name="Code" percent="60,30">
    <case><gen type="text" value="A"/></case>
    <case><gen type="text" value="B"/></case>
    <case><gen type="text" value="C"/></case>
</mix>
```

`tdcv2 code.tdc (count=100, con conteo)`

```
A   60
B   30
C   10
```

`60 / 30`, y el sobrante `10` se va a la tercera rama. Un solo número de la máscara
vuelve a cortar la columna entera.

## Cuándo se necesita `<mix>` — y cuándo basta con `text`

Para una simple distribución de cadenas ya hechas, `<mix>` es excesivo: el generador
[`text`](../generators/text.md#top) ya reparte proporciones exactas con `percent`.

```xml
<sequence name="Gender">
    <gen type="text" value="Hombre,Mujer" percent="50,50"/>
</sequence>
```

`tdcv2 gender.tdc (count=100, con conteo)`

```
Hombre   50
Mujer    50
```

`<mix>` se gana su lugar solo cuando las ramas son **compuestas** — cuando cada
variante se arma con su propia mezcla de texto literal y generadores. Ese es el caso
al que llevan las secciones siguientes.

## Atributos

| Atributo  | Obligatorio | Qué hace                                                                                                        |
| :-------- | :---------- | :-------------------------------------------------------------------------------------------------------------- |
| `name`    | **sí**      | El nombre para interpolar con `${{Nombre}}`                                                                     |
| `percent` | no          | La proporción de cada `<case>`; omítalo para un reparto uniforme                                                |
| `parent`  | no          | Una secuencia padre — el reparto se calcula dentro de su subconjunto                                            |
| `flag`    | no          | Agrega una columna de respuestas que marca la rama atípica (ver [más abajo](#marcar-valores-atípicos-con-flag)) |
| `comment` | no          | Una nota libre para el autor de la configuración; nunca se renderiza                                            |

Un `<mix>` debe contener al menos un **[`<case>`](#ramas-compuestas)** — una rama.
Todo lo demás es opcional.

## `percent` — opcional, y las máscaras cortas

Deje `percent` fuera por completo y las ramas se reparten de forma **uniforme**.
Tres casos sobre 300 filas dan 100 cada uno:

```xml
<mix name="Bucket">
    <case><gen type="text" value="low"/></case>
    <case><gen type="text" value="mid"/></case>
    <case><gen type="text" value="high"/></case>
</mix>
```

`tdcv2 bucket.tdc (count=300, con conteo)`

```
low    100
mid    100
high   100
```

Tres proporciones iguales caben exactas en 300 filas, no en 100, así que el reparto es
exacto en cada 300 filas. Sobre 99 filas el mismo bloque da 30 / 32 / 37: cerca de partes
iguales, no exacto. Cuánto mide una ventana lo explica
[`percent` en `text`](../generators/text.md#proporciones-que-no-dividen-parejo).

Cuando sí se da una máscara, esta sigue la **misma gramática** que
[`percent` en `text`](../generators/text.md#top): un número fija la proporción de esa
rama, y cada **posición vacía** — una coma suelta dentro de la máscara (`"25,,70"`) o
una coma final (`"25,70,"`) — reparte por igual lo que falta para llegar a 100. Los
dos ejemplos del inicio de esta página ya se apoyan en esa regla: `percent="25,70"`
deja que la tercera rama absorba el resto.

## Una fila conserva su rama cuando cambia `count`

`percent` es una cantidad exacta en cada ventana de filas, no una moneda al aire por fila.
Pida 15% y cada 100 filas contienen exactamente 15 filas de esa rama. Qué rama recibe una
fila no depende de `count`, así que subir `count` agrega filas al final y deja en paz las
anteriores.

```xml
<mix name="Temperature" percent="85">
    <case><gen type="number" value="-5..5" decimals="2"/></case>
    <case><gen type="number" value="[450..501],[650..701],[1000..1100]" decimals="2"/></case>
</mix>
```

Ejecútelo con `count="10"`, luego con `count="100"`, y compare las primeras diez filas:

`tdcv2 temp.tdc — las primeras diez filas, la misma semilla`

```
count=10    -1.76  3.70  -0.44  0.96  4.33  0.21  2.18  2.20  -3.16  668.59
count=100   -1.76  3.70  -0.44  0.96  4.33  0.21  2.18  2.20  -3.16  668.59
```

Las filas son idénticas, incluido el pico de la fila diez. Con la misma semilla, la
ejecución de 10 filas es exactamente el comienzo de la de 100 filas, y también de una de
1 000 000.

La proporción es exacta en cada centena completa. Una ejecución que se detiene a mitad
de una centena recibe los picos que caen en su parte:

| `count` | filas con pico | 15% de `count` |
| ------: | -------------: | -------------: |
| 10      | 1              | 1.5            |
| 20      | 2              | 3.0            |
| 100     | 15             | 15.0           |
| 1000    | 150            | 150.0          |
| 1050    | 157            | 157.5          |

Antes de 0.6.0, las proporciones se acomodaban sobre toda la ejecución. Una proporción era
exacta con cualquier `count`, pero la rama de una fila dependía de `count`: con
`count="10"` la fila dos era una lectura normal, y con `count="100"` se volvía un pico.
Ahora las filas se quedan en su lugar cuando cambia `count`, y la proporción es exacta en
cada centena completa.

[`anomaly`](../generators/number.md#top) en un generador es la otra manera de agregar valores
atípicos. Decide cada fila por su cuenta, así que su proporción es aproximada con
cualquier `count`.

## `parent` — una distribución dentro de un subconjunto

Déle un `parent` a un `<mix>` y los porcentajes se cuentan entre las filas del
**subconjunto filtrado**, no de toda la ejecución — la misma regla que gobierna una
[`<sequence>`](../core-concepts/sequences.md#top) dependiente. Aquí las cuentas de paga
reciben un desglose por nivel; las cuentas gratuitas dejan la columna vacía:

```xml
<sequence name="Segment">
    <gen type="text" value="Free,Paid" percent="70,30"/>
</sequence>

<mix name="Tier" parent="Segment.Paid" percent="60,30">
    <case><gen type="text" value="Silver"/></case>
    <case><gen type="text" value="Gold"/></case>
    <case><gen type="text" value="Platinum"/></case>
</mix>
```

Sobre `count="1000"`, 300 filas son `Paid`. La máscara `60 / 30` se aplica **a esas 300
filas**, así que `Tier` se reparte `180 / 90 / 30`:

`tdcv2 tier.tdc (count=1000, solo las filas Paid, con conteo)`

```
Silver     180
Gold        90
Platinum    30
```

`180 + 90 + 30 = 300` — todo el subconjunto de paga, y no un porcentaje del total de
1 000. Cada 100 filas de paga contienen exactamente 60 / 30 / 10. Con `count="100"` hay
solo 30 filas de paga, menos de una ventana, así que el reparto sale cercano y no exacto
(15 / 9 / 6). Este es el corazón del modelo jerárquico; el tratamiento completo, con
niveles anidados, está en
**[Dependencias jerárquicas](../guides/hierarchical-dependencies.md#top)**.

### `<mix>` se anida

Un `<case>` puede contener a su vez un `<mix>` anidado, y el reparto anidado se
cuenta contra las filas que eligieron la rama **externa** — la misma regla de
subconjunto, un nivel más adentro. Aquí un tercio de todas las filas son `error`, y
dentro de ellas un `<mix>` interno gradúa la severidad:

```xml
<mix name="Status" percent="34,33">
    <case>
        <gen type="text" value="ok"/>
    </case>
    <case>
        <gen type="text" value="warn"/>
    </case>
    <case>
        <mix percent="70,20">
            <case><data>error/minor</data></case>
            <case><data>error/major</data></case>
            <case><data>error/fatal</data></case>
        </mix>
    </case>
</mix>
```

Sobre `count="10000"` el reparto externo es `3 400 ok / 3 300 warn / 3 300 error`. La
máscara interna `70 / 20` divide entonces **esas 3 300 filas de error** en
`2 310 / 660 / 330`:

`tdcv2 status.tdc (count=10000, con conteo)`

```
ok            3400
warn          3300
error/minor   2310
error/major    660
error/fatal    330
```

`2 310 + 660 + 330 = 3 300` — exactamente el subconjunto de errores. El reparto interno es
exacto en cada 100 filas de error, así que necesita una ejecución con centenas completas
de ellas: con `count="100"` hay 33 filas de error, y se reparten 24 / 4 / 5.

Lo mismo vale un nivel más arriba: un `<mix>` escrito dentro de una rama de
[`<switch>`](./switch.md#una-proporción-dentro-de-una-rama) cuenta sus proporciones
entre las filas que esa rama capturó, no sobre la ejecución completa.

## Una proporción menor que un registro

La regla del subconjunto tiene un borde que conviene conocer de antemano. Un
porcentaje es una proporción de **las filas que llegan a la rama**, no una
probabilidad que se tira para cada fila, y es exacto en cada ventana completa de esas
filas. Cuando llegan a la rama muchas menos filas de las que caben en una ventana, la
proporción se vuelve una muestra: la rama puede producir más de lo que le toca, o nada.

Esta configuración le da un diagnóstico a cada registro. El diez por ciento de
cada sexo recibe un diagnóstico específico de ese sexo, y el resto recibe uno
general:

```xml
<env count="10" seed="hospital-3" local="en">
    <sequence name="Gender">
        <gen type="text" value="Male,Female" percent="50,50"/>
    </sequence>
    <switch name="Diagnosis" on="Gender">
        <case is="Male">
            <mix percent="10,90">
                <case><gen type="template" value="medical.diagnosisMale"/></case>
                <case><gen type="template" value="medical.diagnosis"/></case>
            </mix>
        </case>
        <case is="Female">
            <mix percent="10,90">
                <case><gen type="template" value="medical.diagnosisFemale"/></case>
                <case><gen type="template" value="medical.diagnosis"/></case>
            </mix>
        </case>
    </switch>
</env>
```

`tdcv2 diagnosis.tdc (count=10, seed=hospital-3)`

```
Male,Otitis Media
Male,Generalized Anxiety Disorder
Female,Acne Vulgaris
Male,Urethral Stricture
Female,Social Anxiety Disorder
Female,Rheumatoid Arthritis
Female,Schizophrenia
Female,Diabetic Retinopathy
Male,Alcohol Use Disorder
Male,Prostatic Abscess
```

El lado masculino salió cargado: `Urethral Stricture` en la fila 4 y `Prostatic Abscess`
en la fila 10 vienen de `medical.diagnosisMale`, así que dos de las cinco filas masculinas llevan
un diagnóstico masculino específico. Del lado femenino no aparece nada de
`medical.diagnosisFemale` — las cinco filas femeninas llevan condiciones generales.

Los datos son correctos, la configuración es correcta y el reparto también.
Cuente las filas de cada lado: son **cinco**. El diez por ciento de cinco filas es
**media fila**, y la ejecución le dio dos a un lado y ninguna al otro.

> [!CAUTION]
> **Una proporción sobre unas pocas filas es una muestra, no una cuenta**
>
> `percent="10"` es exacto en cada 100 filas que llegan a la rama: 10 diagnósticos
> específicos y 90 generales, en orden revuelto. Cinco filas son el comienzo de esa
> centena revuelta, así que pueden contener ninguno de los diez, uno o varios, y lo decide
> únicamente el `seed`. La ejecución de arriba no tuvo mala suerte. Deje la configuración
> igual y cambie solo la semilla: en 1 000 semillas, el diagnóstico masculino específico
> faltó en el 56 % de las ejecuciones, apareció una vez en el 35 %, y dos o más veces en el
> 9 %.
>
> Cada vez que una proporción sea pequeña, multiplíquela por la cantidad de filas
> que realmente llegarán a ella. Por debajo de 1, la columna es una lotería.

El sorteo ocurre una sola vez, cuando usted elige la semilla, y no otra vez en cada
ejecución. La configuración de arriba devuelve los mismos diez registros siempre:
una columna que salió vacía sigue vacía, y volver a ejecutarla no prueba nada. Es
el [determinismo](../core-concepts/determinism.md#top) funcionando tal como se
promete, y es justo lo que vuelve difícil de detectar la trampa. La salida es
estable, reproducible y no corresponde a la proporción que usted pidió.

`check` lo advierte antes de correr y hace la cuenta por usted, una vez por rama:
[`TDC251`](../reference/errors.md#top) informa `percent="10" over 5 rows asks for 0.5
records`.

### La proporción fija las probabilidades, no la cuenta

La misma configuración, con un número cambiado; medido sobre 1 000 semillas por fila. Las
filas pedidas son de cinco, el promedio de filas masculinas en diez:

| `percent` | Filas pedidas | Sin diagnóstico masculino específico | Uno | Dos o más |
| :-------- | :------------ | -----------------------------------: | --: | --------: |
| `5`       | 0.25          | 76%                                  | 21% | 3%        |
| `9`       | 0.45          | 60%                                  | 33% | 7%        |
| `10`      | 0.5           | 56%                                  | 35% | 9%        |
| `11`      | 0.55          | 52%                                  | 37% | 11%       |
| `16`      | 0.8           | 40%                                  | 39% | 21%       |
| `20`      | 1.0           | 32%                                  | 39% | 30%       |

Las probabilidades se mueven de forma gradual con la proporción, y ninguna proporción
vuelve segura una ejecución corta. Incluso `percent="20"`, que pide exactamente una de
cinco filas, falla en más o menos un tercio de las ejecuciones. Las filas masculinas son
el comienzo de una ventana revuelta de cien, y esa ventana puede colocar sus diagnósticos
específicos en cualquier lugar.

Antes de 0.6.0, las proporciones se acomodaban sobre las filas de la ejecución, así que
una proporción menor que una fila era todo o nada: la mayoría daba 0 o 1 con cada
semilla, y solo una proporción de exactamente media fila dependía de la semilla. Ahora
cada ejecución corta es una muestra de una ventana completa, así que toda proporción
pequeña depende de la semilla.

### Cómo volverlo seguro

Déle a la rama una ventana completa. Una proporción de 10 % es exacta en cada 100 filas
que llegan a ella, así que el lado masculino necesita 100 filas. Con `count="200"` el
reparto 50/50 da exactamente 100 filas masculinas, y la rama del diagnóstico masculino
específico se lleva exactamente 10 de ellas, con cada semilla:

`tdcv2 diagnosis.tdc (count=200, con conteo por rama)`

```
Male, específico     10
Male, general        90
Female, específico   10
Female, general      90
```

Una proporción mayor por sí sola no vuelve segura una ejecución corta; solo mejora las
probabilidades. Con `percent="20,80"` y `count="10"`, el diagnóstico masculino específico
todavía falta en más o menos un tercio de las semillas. Si un valor tiene que aparecer,
asegúrese de que las filas que llegan a su rama sumen ventanas completas.

## Ramas compuestas

Esto es lo que `<mix>` le da y una lista pelada de cadenas no puede dar: un `<case>`
puede armar su valor con varias piezas — un fragmento literal
[`<data>`](../core-concepts/output-formatting.md#top), uno o más
[generadores](../generators/overview.md#top) y `<mix>` anidados. En este contexto
`<data>` es solo un **trozo literal del valor** (texto de pegamento), no formato de
salida — para eso vea
[Máscaras y mayúsculas](../guides/masks-and-case.md#top).

```xml
<mix name="Charge" percent="10,12,34,">
    <case><data>reembolso: </data><gen type="number" value="1..10"/></case>
    <case><data>contracargo: </data><gen type="number" value="11..20"/></case>
    <case><gen type="number" value="21..40"/></case>
    <case><gen type="number" value="41..100"/><data> (marcado)</data></case>
</mix>
```

`tdcv2 charge.tdc (primeras 8 filas)`

```
31
32
24
36
reembolso: 4
contracargo: 16
43 (marcado)
58 (marcado)
```

Cada rama armó su propia forma: `reembolso: 4` es el literal `reembolso: ` más un
[`number`](../generators/number.md#top) en `1..10`; `43 (marcado)` es un número en
`41..100` seguido del literal ` (marcado)`; la tercera rama es un número pelado sin
ningún envoltorio. Agrupe las 100 filas por rama y las proporciones siguen siendo
exactas:

`tdcv2 charge.tdc (count=100, con conteo por rama)`

```
reembolso     10
contracargo   12
simple        34
marcado       44
```

`10 / 12 / 34 / 44`. La última rama no tiene porcentaje propio — la coma final de
`percent="10,12,34,"` la deja abierta, así que se lleva el resto, `44`.

## Una distribución genera — no da formato

`<mix>` **produce datos**, así que vive únicamente en `<env>`. No se puede poner
dentro del bloque de salida: un `<mix>` directamente en un `<line>` se rechaza antes
de la corrida con el error `TDC132`, porque el
[bloque de salida](../core-concepts/output-formatting.md#top) es solo para la
disposición. Declare `<mix name="…">` en `<env>` e interpole `${{Nombre}}` donde
quiera el valor.

Si necesita una elección que **no** sea por porcentaje, dos vecinos la cubren:

- **`<switch>`** elige por una **clave** — una tabla de consulta, como
  `país → moneda`.
- Una [`<sequence>`](../core-concepts/sequences.md#top) con ramas condicionales
  [`<gen if="…">`](../core-concepts/sequences.md#top) elige por una **condición
  arbitraria** — gana la primera rama verdadera.

## Marcar valores atípicos con `flag`

Una rama se puede etiquetar como anómala — `<case anomaly="true">` — y usted puede
pedirle al mix una columna de respuestas mediante `flag`. El resultado es un
conjunto de datos contra el cual **probar un detector de anomalías**: los valores
atípicos están ahí, y una columna acompañante registra exactamente en qué filas
cayeron.

```xml
<mix name="Temp" percent="75,25" flag="Bad">
    <case><gen type="number" value="20..24"/></case>
    <case anomaly="true"><gen type="number" value="90..99"/></case>
</mix>
```

`${{Bad}}` vale `true` justo en las filas que salieron de la rama etiquetada — el
25 % de ellas — y `false` en todas las demás. La etiqueta se deriva de la **misma
decisión** que eligió la rama, así que nunca puede contradecir al valor.
`anomaly="true"` es solo una etiqueta: el valor atípico en sí es lo que produzca el
generador de esa rama, y por eso usted conserva el control total sobre cómo se ve.
Este es apenas un rincón de un tema más amplio — la inyección de valores atípicos y
la columna `flag` reciben su tratamiento completo en la guía de anomalías.

La marca es una columna como cualquier otra: `parent="Bad.true"` construye una secuencia solo en
las filas atípicas, y una fórmula o un `stat` pueden leerla. Pero un `stat` con `op="count"` sobre
la marca cuenta todas las filas: cada fila tiene marca, `true` o `false`. Para contar las
anomalías, convierta primero la marca en un número:

```xml
<sequence name="IsBad"><gen type="formula" expr="Bad == 'true' ? 1 : 0"/></sequence>
<sequence name="Anomalies"><gen type="stat" of="IsBad" op="sum"/></sequence>
```
## Siguiente paso

- **[Generador text](../generators/text.md#top)** — proporciones `percent` exactas para
  una lista simple de opciones, cuando las ramas son palabras sueltas.
- **[Secuencias](../core-concepts/sequences.md#top)** — la fuente con nombre junto a la
  cual vive `<mix>`, y el modelo `parent` que comparten.
- **[Dependencias jerárquicas](../guides/hierarchical-dependencies.md#top)** — la
  historia completa de `parent`, con porcentajes anidados en varios niveles.

---

← Anterior: [Visión general](./overview.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Tablas de consulta (switch)](./switch.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/constructs/mix)**
