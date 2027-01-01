<a name="top"></a>

[English](../../guides/missing-data.md#top) · [Русский](../../ru/guides/missing-data.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/missing-data)**

← Anterior: [Anomalías y valores atípicos](./anomalies.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Salida tipada y Parquet](./typed-output-parquet.md#top) →

---

# Datos faltantes — `missing`

**Se usa cuando** necesita probar cómo aguanta su código los huecos. Los datos reales
casi nunca están completos: un teléfono que nunca se capturó, un ingreso que se perdió,
un campo simplemente en blanco. Si solo prueba con filas «perfectas», el primer null en
producción rompe todo. El atributo `missing` mezcla vacíos **a propósito** para que
usted vea la falla antes que sus usuarios.

`missing` es un atributo transversal: funciona en todo
[`<gen>`](../generators/overview.md#top) que produce un valor propio. Los generadores que toman su
valor de otras columnas lo rechazan (`TDC015`): `formula`, `running`, `stat`, `pool` y un `date`
con `of=`.

Las salidas de ejemplo de abajo son ilustrativas: las filas exactas que produce un
`seed` dado pueden cambiar entre versiones del core, pero el comportamiento que el
atributo garantiza no cambia.

![](../../img/guides/anomalies-missing.svg)

*El mismo generador, 80 filas, con cada modificador encendido por turnos.*

- **A** — la serie limpia
- **B** — con anomaly= — los puntos marcados son los valores atípicos inyectados
- **C** — con missing= — las marcas de abajo son filas que no produjeron ningún valor

## Cómo activarlo

Ponga `missing="p"` en un `<gen>`, donde `p` es una fracción de `0` a `1` — la
proporción de valores que quedan vacíos:

```xml
<gen type="number" value="30000..90000" missing="0.3"/>
```

Exactamente el 30% de los ingresos sale vacío, 300 filas de cada 1000; el resto son
números ordinarios.

La proporción se reparte igual que [`percent=`](../core-concepts/determinism.md#top):
`missing="0.3"` son 3 vacíos en cada 10 filas, `missing="0.25"` son 25 en cada 100, y lo
único aleatorio es el orden dentro de ellas. Qué filas quedan vacías no depende de ningún
otro campo ni del valor mismo. En estadística esto se llama **MCAR** — Missing Completely
At Random, «faltantes completamente al azar».

Por omisión, un valor faltante es un **string vacío**. ¿Quiere su propio marcador
(`NULL`, `NA`, `—`)? Use `missing_as` — [vea abajo](#un-marcador-visible--missing_as).

## Antes y después — qué cambia realmente un vacío

**El problema.** Hasta que no vea el mismo campo «entero» y «agujerado» uno junto al
otro, es difícil saber qué está pasando: qué valor se perdió y cuál nunca estuvo ahí.

**La herramienta.** Tome una lista de ciudades y arme **dos** columnas a partir de ella:
`Full` tal cual, y `Holey` — la misma lista con `missing`.
[`order="sequential"`](masks-and-case.md#top) recorre la lista estrictamente en orden, así
que las dos columnas se alinean fila por fila y usted ve exactamente qué se cayó:

```xml
<env count="8" seed="demo">
  <sequence name="Full"> <gen type="text" value="Toluca,Mérida,Colima,Puebla,Durango,Morelia,Tijuana,Cancún" order="sequential"/></sequence>
  <sequence name="Holey"><gen type="text" value="Toluca,Mérida,Colima,Puebla,Durango,Morelia,Tijuana,Cancún" order="sequential" missing="0.4"/></sequence>
</env>
...
<data>full=${{Full}} | holey=${{Holey}}</data>
```

`tdcv2 cities.tdc (count=8, seed=demo)`

```
full=Toluca | holey=Toluca
full=Mérida | holey=
full=Colima | holey=Colima
full=Puebla | holey=
full=Durango | holey=Durango
full=Morelia | holey=Morelia
full=Tijuana | holey=
full=Cancún | holey=Cancún
```

A la izquierda todo está en su lugar; a la derecha **las mismas** filas, pero `Mérida`,
`Puebla` y `Tijuana` desaparecieron. El valor no se cambió por otro ni se recorrió hacia
arriba: simplemente quedó vacío. (`missing="0.4"` son 4 vacíos en cada 10 filas. Aquí hay
8, y ya cayeron 3 de los 4.)

## Un marcador visible — `missing_as`

**El problema.** Un string vacío es invisible en una exportación: en un CSV es nada más
«nada entre dos comas», y a simple vista no se distingue un vacío de un valor corto. Los
datasets reales suelen señalar el hueco de forma explícita — `NULL`, `NA`, `—`.

**La herramienta.** `missing_as="marcador"` imprime su texto donde iría el vacío. Las
filas que se pierden son **las mismas** (las elige el `seed` y el nombre de la columna,
no el marcador); lo único que cambia es qué queda parado en el hueco:

> [!NOTE]
> **El marcador se formatea como cualquier otro valor**
>
>
> `mask=` y `case=` corren **después** de rellenar el hueco, así que también reforman el
> marcador: `missing_as="n/a" case="upper"` escribe `N/A`. Escriba el marcador tal como
> quiere que aparezca y, si una máscara lo estropea, ponga el formato en una secuencia
> aparte. Una celda vacía sigue vacía: en ella no hay nada que formatear.
>

```xml
<sequence name="Holey">
  <gen type="text" value="Toluca,Mérida,Colima,Puebla,Durango,Morelia,Tijuana,Cancún"
       order="sequential" missing="0.4" missing_as="NULL"/>
</sequence>
```

`tdcv2 cities.tdc (missing_as=NULL)`

```
full=Toluca | holey=Toluca
full=Mérida | holey=NULL
full=Colima | holey=Colima
full=Puebla | holey=NULL
full=Durango | holey=Durango
full=Morelia | holey=Morelia
full=Tijuana | holey=NULL
full=Cancún | holey=Cancún
```

Los huecos están en las mismas filas 2, 4 y 7 que antes, pero ahora se **ven**. Ponga
`missing_as="—"` o `missing_as="NA"` y obtiene su propio marcador en los mismos lugares.

## Cuántos huecos — variando la tasa

**El problema.** Usted quiere saber cómo se comporta el sistema con vacíos «raros» y con
vacíos «frecuentes». Una sola tasa no se lo muestra.

**La herramienta.** Cambie solo `missing` y deje todo lo demás igual. `X` es un valor
presente, `[]` es un hueco. Tres columnas, 20 filas:

```xml
<env count="20" seed="demo">
  <sequence name="A"><gen type="text" value="X" order="sequential" missing="0.1"/></sequence>
  <sequence name="B"><gen type="text" value="X" order="sequential" missing="0.3"/></sequence>
  <sequence name="C"><gen type="text" value="X" order="sequential" missing="0.6"/></sequence>
</env>
...
<data>0.1:[${{A}}]  0.3:[${{B}}]  0.6:[${{C}}]</data>
```

`tdcv2 rates.tdc (count=20, seed=demo)`

```
0.1:[X]  0.3:[]  0.6:[]
0.1:[X]  0.3:[X]  0.6:[X]
0.1:[X]  0.3:[X]  0.6:[X]
0.1:[X]  0.3:[X]  0.6:[X]
0.1:[X]  0.3:[X]  0.6:[X]
0.1:[X]  0.3:[]  0.6:[]
0.1:[X]  0.3:[X]  0.6:[]
0.1:[X]  0.3:[X]  0.6:[]
0.1:[X]  0.3:[]  0.6:[]
0.1:[]  0.3:[X]  0.6:[]
0.1:[X]  0.3:[X]  0.6:[X]
0.1:[X]  0.3:[]  0.6:[]
0.1:[X]  0.3:[]  0.6:[]
0.1:[X]  0.3:[X]  0.6:[X]
0.1:[X]  0.3:[X]  0.6:[X]
0.1:[]  0.3:[]  0.6:[]
0.1:[X]  0.3:[X]  0.6:[]
0.1:[X]  0.3:[X]  0.6:[X]
0.1:[X]  0.3:[X]  0.6:[]
0.1:[X]  0.3:[X]  0.6:[]
```

Cuente los `[]` vacíos de cada columna: `0.1` → 2 huecos de 20, `0.3` → 6, `0.6` → 12.
En cada columna es exactamente la tasa × 20, y a cada diez filas les toca la mitad: 1, 3 y
6.

## Faltantes en varios campos

`missing` se combina con un rango simple, un
[`template`](../generators/template.md#top), un patrón
[`regex`](../generators/regex.md#top), una distribución estadística. Aquí hay un registro
armado con tres campos: un nombre (sin vacíos), un teléfono (`missing="0.3"`, marcador
`N/A`) y un ingreso (`missing="0.25"`, con el marcador vacío por omisión):

```xml
<env count="8" seed="falta" local="es">
  <sequence name="Name">   <gen type="template" value="person.male.firstName"/></sequence>
  <sequence name="Phone">  <gen type="regex" value="\+52 55 [0-9]{4}-[0-9]{4}" missing="0.3" missing_as="N/A"/></sequence>
  <sequence name="Income"> <gen type="number" value="30000..90000" missing="0.25"/></sequence>
</env>
...
<data>${{Name}} | phone: ${{Phone}} | income: ${{Income}}</data>
```

`tdcv2 record.tdc (count=8, seed=falta)`

```
Segismundo | phone: +52 55 0799-7766 | income:
Álvaro | phone: +52 55 9080-9226 | income: 70687
Dámaso | phone: N/A | income: 74842
Primitivo | phone: N/A | income: 82273
Silvestre | phone: +52 55 6794-5318 | income:
Severiano | phone: +52 55 5344-1029 | income: 55652
Alfredo | phone: +52 55 1697-4757 | income: 45147
Melitón | phone: +52 55 5547-3053 | income: 47706
```

Las filas 3 y 4 traen `N/A` en el teléfono; las filas 1 y 5 tienen el ingreso vacío (el
marcador por omisión no es nada en absoluto). Los vacíos de los dos campos son
**independientes**: un hueco en una columna no dice nada sobre la otra.

## Qué filas pueden quedar vacías — `missing_when`

`missing="p"` por sí solo borra valores sin mirar nada más. Esa es una de las tres
formas en que los datos reales se pierden, y la más pobre: esos huecos no llevan
información, así que no enseñan nada ni se pueden predecir.

`missing_when="…"` añade las otras dos. Es una condición escrita en el mismo
[lenguaje de expresiones](../reference/expressions.md#top) que `if=`, y decide qué
filas son **elegibles** siquiera. `missing="p"` es entonces la proporción de las filas
elegibles, no de todo el archivo: con `0.8` se vacían 8 de cada 10 filas que la condición
escoge.

| Lo que escribe | Cómo se llama | De dónde viene el hueco |
| --- | --- | --- |
| `missing="0.2"` | **MCAR** | de nada — todas las filas son igual de probables |
| `missing="0.8" missing_when="Age < 30"` | **MAR** | de **otra columna** que aún se ve |
| `missing="0.8" missing_when="_value > 60000"` | **MNAR** | del **valor mismo**, que ya no está |

Los nombres importan porque deciden qué se le puede exigir a un modelo entrenado
con el archivo. Los huecos MCAR no enseñan nada. Los MAR se predicen desde lo que
queda en la fila — una imputación tiene de dónde agarrarse. Los MNAR solo se
predicen desde lo que se quitó: el caso difícil, y en el que su tubería tiene más
probabilidades de equivocarse.

### MAR — el hueco depende de otra columna

```xml
<sequence name="Age"><gen type="number" value="18..70"/></sequence>
<sequence name="Income">
    <gen type="number" value="30000..90000" missing="0.8" missing_as="NULL" missing_when="Age < 30"/>
</sequence>
```

`tdcv2 mar.tdc (count=8, seed=ages)`

```
age: 66 | income: 33520
age: 56 | income: 76606
age: 28 | income: NULL
age: 26 | income: 62806
age: 67 | income: 40610
age: 33 | income: 86092
age: 68 | income: 86789
age: 18 | income: NULL
```

Cada vacío cae en una fila de menos de 30 años; nadie mayor perdió su ingreso. De las tres
filas de menos de 30, una conservó el suyo: `0.8` deja en paz 2 de cada 10.
`Age` se lee exactamente como la leería `if="Age < 30"`, así que valen las mismas
reglas: la columna debe declararse **arriba** de la que la nombra.

### MNAR — el hueco depende del valor que ya no está

Dentro de `missing_when`, `_value` es el valor que este generador produjo para la
fila: justo lo que el vacío habría escondido. Es un nombre que da el lenguaje,
como `_count` y `_last`; ninguna configuración lo declara.

```xml
<sequence name="Income">
    <gen type="number" value="30000..90000" missing="0.8" missing_as="NULL" missing_when="_value > 60000"/>
</sequence>
```

`tdcv2 mnar.tdc (count=8, seed=mnar)`

```
income: NULL
income: 53006
income: 52544
income: 76265
income: 52481
income: NULL
income: NULL
income: 35921
```

Cada vacío está donde había un ingreso de más de 60 000, y solo uno de esos ingresos
sobrevivió. Los que ganan más son los que no contestaron — que es exactamente el sesgo que
MNAR nombra, y exactamente lo que un modelo entrenado con las filas visibles no puede ver.

`_value` es el valor **después** de [`anomaly=`](anomalies.md#top), porque ese es el
valor que la fila habría llevado. Así que `missing_when="_value > 150000"` junto a
un `anomaly=` vacía justamente los picos, y la columna `anomaly_flag` está de
acuerdo: una celda vaciada ya no tiene pico que etiquetar.

### La letra pequeña

- **La tasa sigue haciendo falta.** `missing_when` sin `missing` no decide nada, y
  se rechaza en vez de ignorarse.
- **Una palabra suelta es un literal**, aquí como en todo el lenguaje:
  `missing_when="Tier == hi"` compara con la palabra `hi`. Un nombre de columna mal
  escrito se reporta (`TDC215`) en vez de leerse en silencio como palabra.
- **No junto con `repeat=`.** Una celda repetida guarda varios valores en una fila
  y la condición pregunta por uno; en vez de adivinar qué lectura quería, la
  combinación se rechaza.
- **Cualquier motor.** La condición se evalúa fila a fila, así que una corrida en
  streaming y otra en memoria producen el mismo archivo.

## Detalles

- **Determinista.** El mismo `seed` produce los mismos vacíos — vea [Determinismo y
  proporciones](../core-concepts/determinism.md#top). Un dataset «agujerado» se reproduce
  byte por byte, corrida tras corrida.
- **De las filas de la columna.** En una columna con `parent=`, o en un `<case>`, la
  proporción se cuenta sobre las filas que llegan a ella: `missing="0.3"` son ahí 3 vacíos en
  cada 10 de ellas. En una columna con [`repeat=`](../constructs/multiple-values.md#top) se
  cuenta sobre los elementos de las listas.
- **Cualquier motor, cualquier volumen.** Los vacíos se deciden por número de fila, así
  que la memoria no crece con el dataset — vea [Salidas grandes y
  streaming](large-outputs.md#top).
- **`missing="0"`** significa que no hay ningún vacío — exactamente como si el atributo
  no estuviera.

## Vea también

- **[Secuencias](../core-concepts/sequences.md#top)** — las columnas a las que les está
  haciendo huecos, y cómo `${{Name}}` las lee.
- **[Text](../generators/text.md#top)** y **[Number](../generators/number.md#top)** — los
  generadores usados en los ejemplos de arriba.
- **[Máscaras y mayúsculas](masks-and-case.md#top)** — `order="sequential"` y los demás
  atributos transversales de los generadores.

---

← Anterior: [Anomalías y valores atípicos](./anomalies.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Salida tipada y Parquet](./typed-output-parquet.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/missing-data)**
