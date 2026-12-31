<a name="top"></a>

[English](../../generators/date.md#top) · [Русский](../../ru/generators/date.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/date)**

← Anterior: [File](./file.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Symbol](./symbol.md#top) →

---

# El generador `date`

**Se usa cuando** se necesita una fecha o una fecha con hora — un cumpleaños, la fecha
de un documento, la marca de tiempo de un evento — dentro de un rango y escrita en un
formato específico.

Las fechas corren sobre el runtime de fechas portable propio de TDC: un parser estricto,
un calendario UTC y un formateador localizado, sin depender de moment.js. La misma
configuración está diseñada para producir las mismas fechas en todas las
implementaciones.

Las salidas de ejemplo de abajo son ilustrativas — los valores exactos dependen de la semilla
y pueden cambiar según la versión del core. Lo que se mantiene fijo es la forma y el
formato.

## De un vistazo

| Atributo              | Qué hace                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| :-------------------- | :------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `value`               | `birth`, `today`, `now`, una fecha suelta o un rango `START..END`                                                                                                                                                                                                                                                                                                                                                                                                               |
| `range`               | Un rango `START..END` — una escritura más nueva de la misma idea                                                                                                                                                                                                                                                                                                                                                                                                                |
| `from` / `to`         | Los dos extremos de un rango, dados por separado                                                                                                                                                                                                                                                                                                                                                                                                                                |
| `order`               | `sequential` recorre el rango en vez de sortear de él — vea [Un eje de fechas](#un-eje-de-fechas-recorrer-el-rango-en-vez-de-sortear-de-él)                                                                                                                                                                                                                                                                                                                                     |
| `step`                | Cuánto avanza cada fila en un eje recorrido: `15m`, `1h30m`, `2d`, `3mo`, `1y`                                                                                                                                                                                                                                                                                                                                                                                                  |
| `weekdays`            | Qué días de la semana conserva un eje recorrido: `mon..fri`, `sun,wed`                                                                                                                                                                                                                                                                                                                                                                                                          |
| `cycle`               | `false` rechaza en vez de dar la vuelta cuando un rango ACOTADO recorrido se agota                                                                                                                                                                                                                                                                                                                                                                                              |
| `format`              | Formato de salida (vea [Formato de la salida](#formato-de-la-salida)); por omisión `L`                                                                                                                                                                                                                                                                                                                                                                                          |
| `local`               | Integrados: `ar`, `cs`, `de`, `el`, `en`, `es`, `fi`, `fr`, `hi`, `hu`, `id`, `it`, `ja`, `ko`, `nl`, `pl`, `pt`, `ru`, `sv`, `th`, `tr`, `uk`, `vi`, `zh-cn`, `zh-tw`. Cualquier otro locale funciona cuando su pack está instalado y trae palabras de fecha. La mayoría de los integrados responden también a un alias de tres letras — `ara`, `ces`, `deu`, `ell`, `eng`, `spa`, `fin`, `fra`, `hun`, `ind`, `ita`, `jpn`, `kor`, `nld`, `pol`, `por`, `tur`, `ukr`, `vie` —, y `hi`, `ru`, `sv`, `th`, `zh-cn`, `zh-tw` no tienen ninguno (el `zh` a secas se acepta y lee la tabla tradicional). Se hereda de [`<env>`](../reference/tags.md#top) si se omite |
| `oldest` / `youngest` | Ventana de edad en años para `value="birth"` (por omisión `80` y `10`)                                                                                                                                                                                                                                                                                                                                                                                                          |
| `precision`           | `day`, `second` o `millisecond`                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| `of`                  | Medir desde otra columna de fechas en vez de sortear — vea «Un intervalo» más abajo                                                                                                                                                                                                                                                                                                                                                                                             |
| `plus`                | Cuánto desde ella: `7d`, `3..10d`, `1..3mo`, `-10..-3d`                                                                                                                                                                                                                                                                                                                                                                                                                         |

Solo uno de `value`, `range` o el par `from`/`to` se usa para describir un rango — son
tres escrituras de lo mismo. No dé ninguno y el rango va de `1970-01-01` al momento
actual; vea [Sin límites](#sin-límites--el-reloj-cierra-el-rango).

`order`, `step`, `weekdays` y `cycle` pertenecen a un rango **recorrido**. Sin
`order="sequential"` los otros tres no tienen sobre qué actuar, así que se rechazan: `step` y
`weekdays` con `TDC248`, `cycle` con `TDC015`.

## Una fecha aleatoria dentro de un rango

Dele a `value` un rango en la forma `START..END` (ambos extremos **incluidos**) y
obtendrá una fecha aleatoria sorteada de manera uniforme dentro de él.

```xml
<gen type="date" value="2020-01-01..2025-12-31" format="YYYY-MM-DD"/>
```

`tdcv2 demo.tdc (5 rows)`

```
2024-08-15
2022-02-04
2020-06-21
2025-10-04
2021-03-31
```

Los extremos forman parte de la ventana. Un rango de una semana lo deja ver fácilmente —
con suficientes filas, aparecen tanto `2024-06-01` como `2024-06-07`:

```xml
<gen type="date" value="2024-06-01..2024-06-07" format="YYYY-MM-DD"/>
```

`tdcv2 demo.tdc (6 rows)`

```
2024-06-06
2024-06-03
2024-06-01
2024-06-07
2024-06-02
2024-06-02
```

Las fechas de entrada se parsean de forma **estricta**, en alguna de estas formas:

- fecha: `YYYY-MM-DD`, `YYYY.MM.DD` o `YYYY/MM/DD`;
- fecha y hora: `YYYY-MM-DDTHH:mm`, `YYYY-MM-DDTHH:mm:ss` o `YYYY-MM-DDTHH:mm:ss.SSS`;
- rango: `START..END`.

El texto libre (`June 6th`, `06/06/24`) **no** se acepta — use una de las formas
estrictas de arriba.

### El atributo `range` — la misma ventana, una escritura más nueva

`range="START..END"` significa exactamente lo mismo que `value="START..END"`. Se lee
mejor cuando `value` quedaría con aspecto de palabra clave, y es la escritura que
comparte con la plantilla [`date.range`](../generators/template.md#top).

```xml
<gen type="date" range="2020-01-01..2024-12-31" format="YYYY-MM-DD"/>
```

`tdcv2 demo.tdc (5 rows)`

```
2023-11-08
2021-09-30
2020-05-23
2024-10-19
2021-01-14
```

El atributo [`format`](../reference/attributes.md#top) solo controla cómo se escribe la
fecha — nunca cambia la ventana, y la ventana nunca depende del formato.

### `from` y `to` — los extremos dados por separado

Cuando resulta más claro nombrar cada extremo por su cuenta, use `from` y `to`. Es la
escritura más natural para ventanas de fecha y hora, donde el rango quedaría como una
cadena única muy larga.

```xml
<gen type="date"
     from="2026-05-02T09:00:00"
     to="2026-05-02T09:00:05"
     format="YYYY-MM-DDTHH:mm:ss"/>
```

`tdcv2 demo.tdc (5 rows)`

```
2026-05-02T09:00:04
2026-05-02T09:00:01
2026-05-02T09:00:03
2026-05-02T09:00:00
2026-05-02T09:00:02
```

### Sin límites — el reloj cierra el rango

Un generador `date` al que no se le dio **ningún** extremo produce una fecha igual. La
ventana va de `1970-01-01` al momento actual, así que el generador lee el reloj aunque
nada en la configuración mencione una fecha:

```xml
<gen type="date" format="YYYY-MM-DD"/>
```

`tdcv2 demo.tdc  —  la misma semilla, con un año de diferencia`

```
--now 2026-04-23    --now 2027-04-23
1972-06-01          1972-06-17
1994-11-20          1995-04-30
1972-05-06          1972-05-21
```

Esta es la forma más fácil de perder la reproducibilidad sin darse cuenta. Dele al
generador dos extremos, o fije el reloj con
[`--now`](../reference/cli.md#--now--fijar-el-reloj).

**Un** extremo no es una tercera opción para un rango del que se SORTEA: `from` sin `to` es
`TDC150`, y `range="2020-01-01.."` es `TDC151`. Donde un valor se sortea, un solo extremo no
dice nada sobre qué sortear. Un extremo SÍ alcanza cuando el rango se
[recorre](#un-eje-de-fechas-recorrer-el-rango-en-vez-de-sortear-de-él) — de eso trata la
sección siguiente.

## Un eje de fechas: recorrer el rango en vez de sortear de él

Todo lo anterior **sortea**: cada fila toma una fecha al azar de la ventana. Pida una fila
por día durante un año y obtendrá repeticiones y huecos, porque eso es lo que significa
sortear.

Agregue `order="sequential"` y el rango se **recorre**. La fila 0 es el comienzo, la fila 1
está un paso más adelante, y la fila _i_ es `comienzo + i × paso`. Este es el eje de tiempo
que una ejecución necesita cuando los datos son una serie y no una muestra: lecturas,
transacciones, una bitácora.

### `from` solo — un eje sin final

Un eje recorrido toma solo un comienzo. Su última fila es `comienzo + (count − 1) × paso`
—la fila 0 es el comienzo mismo—, o sea una consecuencia del largo de la ejecución y no
algo que usted calcule y escriba:

```xml
<gen type="date" from="2026-01-01" order="sequential" format="YYYY-MM-DD"/>
```

`tdcv2 axis.tdc (count=5)`

```
2026-01-01
2026-01-02
2026-01-03
2026-01-04
2026-01-05
```

Suba `count` a un millón y el eje recorre un millón de días. Nada se expande en una lista,
así que el rango no cuesta memoria por largo que sea.

El único límite es el calendario. Una fecha se imprime con un año de cuatro cifras, así que un
eje que pasaría del año 9999 antes de la última fila detiene la ejecución con un error en vez
de imprimir un año de cinco cifras. Dele un `to` dentro del calendario, o un `step` menor.

### `step` — cuánto avanza cada fila

Por omisión, un día. `step` toma un número y una unidad, y las unidades se suman:

| Escrito    | Significa              | Grupo      |
| :--------- | :--------------------- | :--------- |
| `15m`      | 15 minutos             | fijo       |
| `1h30m`    | 90 minutos             | fijo       |
| `2` o `2d` | 2 días                 | fijo       |
| `1w`       | 7 días                 | fijo       |
| `3mo`      | 3 meses de calendario  | calendario |
| `1y6mo`    | 18 meses de calendario | calendario |

`m` es el **minuto**, como en toda notación de esta forma. El mes es `mo`, porque `m` ya
está tomado; y no `M`, porque una diferencia de cuarenta y cuatro mil entre tres minutos y
tres meses no debería depender de la caja de una letra.

```xml
<gen type="date" from="2026-01-01T09:00:00" order="sequential"
     step="15m" format="YYYY-MM-DD HH:mm"/>
```

`tdcv2 axis.tdc (count=4)`

```
2026-01-01 09:00
2026-01-01 09:15
2026-01-01 09:30
2026-01-01 09:45
```

Un paso es O fijo O de calendario, nunca ambos. `15m` son siempre 900 000 milisegundos; un
mes son de 28 a 31 días. Se suman solo dentro de su propio grupo, y `step="1mo15d"` se
rechaza (`TDC247`): «un mes y quince días» son 43, 44, 45 o 46 días según cuál mitad se
aplique primero, y una configuración cuyo significado depende de un orden invisible es peor
que una que no se analiza. Escriba `45d`, o `1mo`.

### Un paso de calendario conserva el día del mes

Cada paso se mide **desde el comienzo**, nunca se acumula. Esa distinción es invisible en
días y decide la respuesta en meses:

```xml
<gen type="date" from="2026-01-31" order="sequential" step="1mo" format="YYYY-MM-DD"/>
```

`tdcv2 axis.tdc (count=4)`

```
2026-01-31
2026-02-28
2026-03-31
2026-04-30
```

Febrero se recorta al 28 y marzo vuelve al 31. Avanzar desde el febrero recortado habría
dado el 28 de marzo y habría arrastrado con él a todos los meses siguientes.

### `weekdays` — conservar solo algunos días

Un filtro, no un paso:

```xml
<gen type="date" from="2026-01-01" order="sequential"
     weekdays="mon..fri" format="ddd YYYY-MM-DD"/>
```

`tdcv2 axis.tdc (count=6)`

```
Thu 2026-01-01
Fri 2026-01-02
Mon 2026-01-05
Tue 2026-01-06
Wed 2026-01-07
Thu 2026-01-08
```

Del viernes al lunes hay un salto de tres días, y por eso justamente esto no es un paso: un
paso mantiene pareja la separación y un filtro la rompe. Mantenerlos aparte es lo que
permite combinarlos — «cada 12 horas, solo en días hábiles» necesita las dos palabras:

```xml
<gen type="date" from="2026-01-02T00:00:00" order="sequential"
     step="12h" weekdays="mon..fri" format="ddd YYYY-MM-DD HH:mm"/>
```

`tdcv2 axis.tdc (count=6)`

```
Fri 2026-01-02 00:00
Fri 2026-01-02 12:00
Mon 2026-01-05 00:00
Mon 2026-01-05 12:00
Tue 2026-01-06 00:00
Tue 2026-01-06 12:00
```

Los rangos usan `..`, como todo rango en TDC, y una lista usa comas: `weekdays="sun,wed"`.
Un rango **da la vuelta**, así que `fri..mon` es viernes, sábado, domingo, lunes — una
semana es un círculo, y prohibir recorrerlo dejaría la mitad de los rangos sin poder
escribirse.

Dos clases de paso rechazan `weekdays` (`TDC250`), por dos razones distintas.

Un **número entero de semanas** cae siempre en el mismo día de la semana, así que el
filtro coincidiría con todas las filas o con ninguna — una columna llena o una vacía, sin
decir nada al respecto. Eso se mide sobre el largo del paso, así que `14d` se rechaza
igual que `2w`, mientras que `10d` pasa.

Un **paso de calendario** — `1mo`, `3mo`, `1y` — se rechaza por la razón opuesta: _no_
fija el día de la semana. El día 15 recorre jueves, domingo, domingo, miércoles, viernes
y lunes a lo largo de la primera mitad de 2026. Qué filas sobrevivirían al filtro lo
decidiría el calendario y no lo que dice la configuración, así que el paso y el filtro
piden elegir uno de los dos.

Si lo que querías era una **fecha mensual desplazada al siguiente día hábil** — como un
sistema de facturación mueve una factura que cae en domingo —, hoy eso no se puede
expresar, y el filtro no lo haría: descartaría febrero entero en lugar de moverlo. Un
**calendario de días hábiles** es otra cosa y sí funciona: `step="1d"` junto con
`weekdays="mon..fri"`, como arriba.

### Un rango acotado da la vuelta

Déle los dos extremos a un rango recorrido y volverá al principio cuando se acabe, como hace
una lista corta:

```xml
<gen type="date" range="2026-01-01..2026-01-03" order="sequential" format="YYYY-MM-DD"/>
```

`tdcv2 axis.tdc (count=7)`

```
2026-01-01
2026-01-02
2026-01-03
2026-01-01
2026-01-02
2026-01-03
2026-01-01
```

`cycle="false"` convierte el agotarse en un rechazo:

`tdcv2 axis.tdc (rango de 2 días, count=4, cycle=false)`

```
error[TDC340]: cycle="false" ends the walk after 2 values, so row 3 of 4 has none
```

Un eje **abierto** no tiene final donde dar la vuelta, así que allí `cycle` no significa
nada.

## Un cumpleaños con `value="birth"`

`value="birth"` produce una fecha de nacimiento relativa a la fecha actual, acotada por
una ventana de edad. `youngest` y `oldest` son edades **en años** (por omisión `10` y
`80`), así que `youngest="18" oldest="65"` da adultos en edad laboral.

```xml
<gen type="date" value="birth" youngest="18" oldest="65" format="MM/DD/YYYY"/>
```

`tdcv2 demo.tdc (5 rows)`

```
07/05/1997
11/23/1985
02/14/2003
09/30/1971
06/18/1990
```

**Por qué usarlo en vez de un rango fijo:** la ventana sigue al momento actual, así que
la misma configuración seguirá produciendo edades plausibles el año que viene sin tocar
las fechas. Para un cumpleaños atado a una persona sintética completa, la plantilla
[`person.b_day`](../generators/template.md#top) acepta los mismos atributos
`oldest`/`youngest`/`format`.

Por eso mismo las fechas se mueven. La ventana avanza con el reloj, así que mañana la
misma semilla da otra fecha de nacimiento: la edad se sostiene, la fecha no. Donde la
salida tenga que quedarse quieta — una prueba de snapshot, una fixture, un reporte de
bug — fije el reloj con [`--now`](../reference/cli.md#--now--fijar-el-reloj).

## `today` y `now`

`value="today"` es la fecha actual; `value="now"` es la fecha **y** la hora actuales.
Ambos leen el reloj del runtime, así que son las marcas naturales para campos del tipo
«generado el» o «vigente al».

```xml
<gen type="date" value="today" format="LL"/>
<gen type="date" value="now"   format="YYYY-MM-DDTHH:mm:ss.SSS"/>
```

`tdcv2 demo.tdc`

```
value="today" format="LL"                       April 23, 2026
value="now"   format="YYYY-MM-DDTHH:mm:ss.SSS"   2026-04-23T12:00:00.000
```

Leer el reloj es justamente el punto de ambos, y es lo que los vuelve no reproducibles:
la semilla no decide qué día es hoy. Fije el reloj con
[`--now`](../reference/cli.md#--now--fijar-el-reloj) y `today` y `now` devuelven el
instante que usted nombró, en cada corrida.

## `precision` — el paso para rangos de fecha y hora

`precision` fija el paso más pequeño con el que se mueve un rango: `day`, `second` o
`millisecond`. Para una ventana de cinco segundos avanzando de segundo en segundo:

```xml
<gen type="date"
     from="2026-05-02T09:00:00"
     to="2026-05-02T09:00:05"
     precision="second"
     format="YYYY-MM-DDTHH:mm:ss"/>
```

`tdcv2 demo.tdc (5 rows)`

```
2026-05-02T09:00:04
2026-05-02T09:00:01
2026-05-02T09:00:03
2026-05-02T09:00:00
2026-05-02T09:00:02
```

Cuando se omite `precision`, el valor por omisión sigue al tipo de rango:

| Tipo de rango             | Paso por omisión   | Qué cambia `precision`                             |
| :------------------------ | :----------------- | :------------------------------------------------- |
| solo fecha (`YYYY-MM-DD`) | un **día**         | rara vez hace falta — ya son días completos        |
| fecha y hora              | un **milisegundo** | `precision="second"` pone los milisegundos en cero |

Use `precision="second"` cuando quiera marcas de tiempo limpias y de aspecto humano en
lugar de ruido de milisegundos; use `precision="millisecond"` (el valor por omisión para
fecha y hora) cuando necesite resolución por debajo del segundo.

`precision` es de una fecha **sorteada en un rango**. Una fecha fija no tiene nada que redondear, y un
rango recorrido con `order="sequential"` avanza según `step`, así que ahí se rechaza (`TDC015`).

## Un intervalo: una fecha medida desde otra fecha

Los registros reales están llenos de parejas: ingreso y alta, pedido y envío,
emisión y caducidad, el principio y el final de un turno. La segunda fecha no es
independiente de la primera — es la primera más una duración — y dos rangos
separados no pueden decirlo. Ponen el alta _antes_ del ingreso en buena parte de
las filas.

`of` nombra la columna desde la que medir y `plus` dice cuánto:

```xml
<sequence name="Admitted">
  <gen type="date" from="2026-01-01" to="2026-03-01" format="YYYY-MM-DD"/>
</sequence>
<sequence name="Discharged">
  <gen type="date" of="Admitted" plus="2..14d" format="YYYY-MM-DD"/>
</sequence>
```

`tdcv2 stay.tdc (6 filas)`

```
2026-02-06  2026-02-16
2026-02-14  2026-02-23
2026-01-11  2026-01-16
2026-01-11  2026-01-24
2026-02-27  2026-03-06
2026-01-08  2026-01-14
```

Cada alta es posterior a su propio ingreso, entre 2 y 14 días — y la _duración_
de cada estancia se sortea por fila, que es justo lo que dos rangos
independientes tiran a la basura.

### `plus` — la distancia

| Escrito como | Significa                                                         |
| :----------- | :---------------------------------------------------------------- |
| `7d`         | exactamente siete días, en cada fila                              |
| `3..10d`     | de tres a diez días, sorteado por fila (ambos extremos incluidos) |
| `1..3mo`     | de uno a tres meses, por el calendario                            |
| `-10..-3d`   | de tres a diez días **antes** de la fuente                        |
| `45`         | un número a secas significa días                                  |
| `Length m`   | el número de la columna `Length`, en minutos, el de cada fila     |

Las unidades son las que [`step`](#step--cuánto-avanza-cada-fila) ya usa:
`s`, `m`, `h`, `d`, `w`, `mo`, `y` — y como allí, `m` es el minuto y `mo` el mes.

Un solo valor es la misma distancia en cada fila:

```xml
<sequence name="Shipped">
  <gen type="date" of="Ordered" plus="1d" format="YYYY-MM-DD"/>
</sequence>
```

`tdcv2 ship.tdc (4 filas)`

```
2026-05-23  2026-05-24
2026-05-06  2026-05-07
2026-05-13  2026-05-14
2026-05-21  2026-05-22
```

Escriba primero el límite menor, como en cualquier otro rango. Para contar hacia
**atrás**, ponga ambos límites en negativo: `plus="-10..-3d"` son de tres a diez
días antes. `plus="10..3d"` es una errata y se rechaza (`TDC264`) en vez de
darse la vuelta en silencio.

Meses y años avanzan por el calendario y no por un número fijo de días, así que
`2026-01-31` más un mes es `2026-02-28` — el mismo ajuste que hace
[`step`](#un-paso-de-calendario-conserva-el-día-del-mes).

Una fecha se imprime con un año de cuatro cifras, así que un desplazamiento tiene que caer en
los años 1 a 9999. Uno que cae fuera detiene la ejecución con un error que nombra la columna
del desplazamiento y la fila. Acorte `plus`, o aleje la fuente del borde del calendario.

### Una distancia leída de otra columna

El fin de una cita es su inicio más **su propia** duración, y la duración es de cada fila: un
literal es la misma distancia en todas, y un rango se sortea, no se lee. Escriba el nombre de
una columna y una unidad, y la distancia se lee de esa columna, fila por fila:

```xml
<sequence name="Start">
  <gen type="date" from="2026-03-02T08:00" to="2026-03-02T17:00" format="HH:mm"/>
</sequence>
<sequence name="Length"><gen type="text" value="15,30,45,60"/></sequence>
<sequence name="End">
  <gen type="date" of="Start" plus="Length m" format="HH:mm"/>
</sequence>
```

`tdcv2 appointments.tdc (4 filas)`

```
09:26–10:11  (45 min)
09:45–10:45  (60 min)
15:37–15:52  (15 min)
11:39–12:09  (30 min)
```

Un signo menos al principio cuenta hacia atrás — `plus="-Length m"` da la hora de empezar a
prepararse — y un nombre a secas significa días, como un número a secas. Un campo de una
referencia a un [pool](../pools/overview.md#top) es una columna como cualquier otra:
`plus="Room.turnover m"`. La columna tiene que estar declarada más arriba, igual que para `of`,
y guardar un número por fila (`TDC240`). No se sortea nada, así que no mueve ninguna otra
columna.

Cada celda tiene que ser un número entero. Una fila con la celda vacía — una que
[`missing`](../guides/missing-data.md#top) dejó en blanco — se queda sin fecha, igual que una fila
sin fecha de origen. Una fracción detiene el run nombrando la fila: `1.5` horas son noventa
minutos, y redondear a una o dos horas pondría una hora equivocada en una celda que parece
correcta. Cuente en la unidad más pequeña.

### El desplazamiento lee el valor, no el texto impreso

Una columna de fechas imprime una _representación_ de su fecha. `03/02/2026` es
el 3 de febrero con `local="en"` y el 2 de marzo con `local="ru"`, y
`format="MMMM D"` tira el año por completo. Por eso el desplazamiento no lee la
celda en absoluto: la columna desde la que mide guarda la fecha que generó, y la
aritmética corre sobre ella. Vale cualquier `format` y cualquier locale.

```xml
<env count="4" seed="visit" local="ru">
  <sequence name="Visit"><gen type="date" from="2026-03-01" to="2026-03-31"/></sequence>
  <sequence name="Followup"><gen type="date" of="Visit" plus="2w"/></sequence>
</env>
```

`tdcv2 visit.tdc (4 filas)`

```
20.03.2026  03.04.2026
22.03.2026  05.04.2026
27.03.2026  10.04.2026
09.03.2026  23.03.2026
```

El único caso en que no hay nada que leer es una fecha que TDC no generó — una
columna cargada con [`file`](./file.md#top), por ejemplo. Allí solo existe el texto,
así que debe estar en forma ISO (`YYYY-MM-DD`), que significa lo mismo en
cualquier locale. Lo demás se rechaza en vez de adivinarse.

Lo mismo vale para una fuente recorrida. Un eje que avanza por horas e imprime solo la
fecha sigue pasando la hora de cada fila a las fechas que se miden desde él.

El `format` y el `local` propios del desplazamiento deciden cómo se imprime **él**, sea cual
sea el de la fuente. Una fuente impresa en ruso puede tener un desplazamiento impreso en
alemán, y un desplazamiento sin `local` se imprime en el idioma del `<env>`.

### La fuente puede estar recorrida, sorteada o ser otro desplazamiento

`of=` lee lo que sea que produjo la columna nombrada. Una fuente **recorrida** es la pareja
que los registros reales piden más a menudo: los pedidos avanzan por el calendario día a día,
y la entrega es unos días después de **su propio** pedido:

```xml
<sequence name="Ordered">
  <gen type="date" from="2026-01-01" order="sequential" step="1d" format="YYYY-MM-DD"/>
</sequence>
<sequence name="Delivered">
  <gen type="date" of="Ordered" plus="2..9d" format="YYYY-MM-DD"/>
</sequence>
```

`tdcv2 orders.tdc (4 filas)`

```
2026-01-01  2026-01-06
2026-01-02  2026-01-06
2026-01-03  2026-01-12
2026-01-04  2026-01-11
```

La única fuente desde la que no hay una fecha que medir es una **repetida**: una celda
construida con `repeat=` contiene varias fechas unidas por un separador. Eso se rechaza por
su nombre en lugar de responderse con una columna vacía.

### Encadenar, y celdas vacías

Un desplazamiento es en sí mismo una fecha que produjo este motor, así que una
tercera columna puede medir desde él: firmado, caduca un año después, avisar un
mes antes de eso.

```xml
<sequence name="Signed"><gen type="date" from="2026-01-15" to="2026-02-15" format="D MMMM YYYY"/></sequence>
<sequence name="Expires"><gen type="date" of="Signed" plus="1y" format="D MMMM YYYY"/></sequence>
<sequence name="Remind"><gen type="date" of="Expires" plus="-30d" format="D MMMM YYYY"/></sequence>
```

`tdcv2 lease.tdc (4 filas)`

```
5 February 2026 | 5 February 2027 | 6 January 2027
31 January 2026 | 31 January 2027 | 1 January 2027
13 February 2026 | 13 February 2027 | 14 January 2027
20 January 2026 | 20 January 2027 | 21 December 2026
```

Una fila cuya fuente no tiene fecha — una que un filtro `parent` dejó fuera, o
una que [`missing`](../guides/missing-data.md#top) vació — tampoco recibe fecha. No
hay desde dónde medir, e inventarla pondría un valor de aspecto convincente en
una celda que la configuración dijo que debía estar vacía.

`parent=` en el propio desplazamiento funciona igual: las filas que el padre no eligió quedan
vacías, y las que eligió reciben las mismas fechas que tendrían sin el filtro.

### En una rama

Un desplazamiento lee solo su propia fila, así que también puede ser una de las ramas de una
elección por fila: un [`<case>`](../constructs/switch.md#case--una-rama-con-un-generador), a
cualquier profundidad, o una de las ramas `<gen if="…">` de una secuencia. Cada fila de la rama
se mide desde su propia fecha.

```xml
<tdc>
  <env count="6" seed="ship" local="es">
    <sequence name="Ordered"><gen type="date" from="2026-03-01" to="2026-03-31" format="D [de] MMMM"/></sequence>
    <sequence name="Method"><gen type="text" value="mensajería,recogida"/></sequence>
    <switch name="Ready" on="Method">
      <case is="mensajería"><gen type="date" of="Ordered" plus="2..5d" format="D [de] MMMM"/></case>
      <case is="recogida"><data>el mismo día, en el mostrador</data></case>
    </switch>
  </env>
  <block><line><data>${{Ordered}} | ${{Method}} | ${{Ready}}</data></line></block>
</tdc>
```

`tdcv2 shipping.tdc`

```
23 de marzo | mensajería | 27 de marzo
6 de marzo | recogida | el mismo día, en el mostrador
13 de marzo | recogida | el mismo día, en el mostrador
21 de marzo | recogida | el mismo día, en el mostrador
7 de marzo | mensajería | 10 de marzo
17 de marzo | recogida | el mismo día, en el mostrador
```

Un `plus=` con rango dentro de una rama sortea el paso de cada fila a partir del flujo propio de
esa fila, así que una fila conserva su paso cuando cambia el reparto de la rama a su alrededor.

Una fecha se puede medir desde una columna, un campo de un registro (`of="Stay.from"`), un campo
de un [pool](../pools/overview.md#top), una rama o un caso, y una plantilla que imprime una fecha,
como `person.b_day`. Un origen vacío da un resultado vacío, y un origen con `repeat=` se rechaza
(`TDC240`): una lista no tiene una sola fecha desde la que contar. En un pool
[por fila](../pools/per-row.md#top) o [por grupo](../pools/per-group.md#top) cada campo también es
una lista; mida desde su fecha dentro del pool, donde un miembro lee una sola.

### Qué descarta `of`

`of` sitúa la fecha respecto a otra columna, así que los atributos que acotan su
sorteo **propio** ya no dicen nada: `value`, `from`, `to`, `range`, `oldest`,
`youngest`, `order`, `step`, `precision` y `weekdays`. Escribir alguno junto a `of` se rechaza (`TDC264`)
en vez de ignorarse — una configuración que pide fechas de junio y obtiene fechas
de enero tiene razón sobre lo que pidió y no sobre lo que obtuvo.

La columna nombrada en `of` debe estar declarada **encima** del desplazamiento
(`TDC240`), la misma regla que siguen [`running`](./running.md#top) y
[`stat`](./stat.md#top).

Un desplazamiento es una columna calculada a partir de otra, así que no es parte ni campo de
una `<sequence>` compuesta (`TDC295`): las partes de un registro se sortean juntas, y una fecha
calculada que acaba en otra fila ya no la describe. Declárelo como una secuencia propia.

La capa de formato también queda descartada, por la misma razón que en un total
acumulado: un desplazamiento se construye en orden de declaración, antes de que esa capa
se ejecute. `mask`, `case`, `missing`, `missing_as`, `repeat`, `anomaly`,
`anomaly_factor` y `percent` se rechazan (`TDC015`) en vez de ignorarse. Aplíquelos donde
el valor se **imprime** — `${{Later|mask:x}}`, `${{Later|upper}}` — que es donde
funcionan hoy.

Un `type="date"` normal sin `of` lee cada uno de ellos con normalidad; es el
desplazamiento el que no puede.

Un desplazamiento lee solo su propia fila: la fecha desde la que mide y, con
`plus="Length m"`, la distancia. Un `plus=` con rango sortea cada fila desde un flujo ligado a
esa fila. Así que un desplazamiento va [en flujo](../guides/large-outputs.md#top) como cualquier
otra columna: una configuración llena de desplazamientos corre con memoria acotada, `--jobs` la
reparte, y todos los motores imprimen los mismos bytes.

## Formato de la salida

`format` es una plantilla de marcadores. Cambia únicamente cómo se **escribe** una
fecha — el valor de fondo queda intacto. El valor por omisión es `L` (una fecha corta
dependiente del locale).

Para comparar fechas en un `if=` o en una fórmula, imprímalas con el año primero:
[Comparación y verdad](../reference/comparison.md#fechas).

Todos los tokens sobre un mismo instante fijo — **martes 5 de marzo de 2024,
09:04:07**. El día y el mes son de una cifra a propósito, para que las parejas
«con cero / sin cero» se distingan a simple vista:

| Token      | Significa                         | Ejemplo                        |
| :--------- | :-------------------------------- | :----------------------------- |
| `YYYY`     | año de 4 dígitos                  | `2024`                         |
| `YY`       | año de 2 dígitos                  | `24`                           |
| `MMMM`     | nombre completo del mes           | `March`                        |
| `MMM`      | nombre corto del mes              | `Mar`                          |
| `MM`       | mes de 2 dígitos                  | `03`                           |
| `M`        | mes sin cero inicial              | `3`                            |
| `DD`       | día de 2 dígitos                  | `05`                           |
| `D`        | día sin cero inicial              | `5`                            |
| `dddd`     | nombre completo del día           | `Tuesday`                      |
| `ddd`      | nombre corto del día              | `Tue`                          |
| `HH`       | hora de 2 dígitos (24 h)          | `09`                           |
| `H`        | hora sin cero inicial             | `9`                            |
| `mm`       | minuto de 2 dígitos               | `04`                           |
| `m`        | minuto sin cero inicial           | `4`                            |
| `ss`       | segundo de 2 dígitos              | `07`                           |
| `s`        | segundo sin cero inicial          | `7`                            |
| `SSS`      | milisegundos                      | `000`                          |
| `Z`        | desplazamiento UTC con dos puntos | `+00:00`                       |
| `ZZ`       | desplazamiento UTC sin dos puntos | `+0000`                        |
| `ISO`      | fecha en formato ISO 8601         | `2024-03-05`                   |
| `ISO_TIME` | fecha y hora en ISO 8601          | `2024-03-05T09:04:07`          |
| `L`        | fecha corta según el locale       | `03/05/2024`                   |
| `LL`       | fecha larga según el locale       | `March 5, 2024`                |
| `LLL`      | fecha larga con la hora           | `March 5, 2024 09:04`          |
| `LLLL`     | la misma, con el día de la semana | `Tuesday, March 5, 2024 09:04` |

> [!NOTE]
> **Son tokens, y un casi-token se rechaza**
>
> Cada nombre de la tabla se combina con los demás. `LL [at] HH:mm` da
> `March 5, 2024 at 09:04`; las formas con nombre no son palabras clave que solo funcionen
> solas.
>
> **Una letra que parece un token sin serlo es un error, no texto.** `hh:mm A` es el reloj
> de 12 horas y la marca AM/PM de Moment, que TDC no tiene. No pasa `check`, y el error dice
> qué hacer:
>
> ```
> error[TDC152]: date format: "hh" is not a token — write it as [hh] if it is meant to be literal text
> ```
>
> Lo mismo pasa con los tokens de otros lenguajes. `yyyy` es el año en Java y .NET, y aquí el
> año es `YYYY`; `Do` en Moment significa «11th», y aquí no existe ese token. Para el año y el
> ordinal, el error nombra el token que hay que escribir:
>
> ```
> error[TDC152]: date format: "yyyy" is not a token — write it as [yyyy] if it is meant to be literal text
> help: did you mean "YYYY"?
> ```
>
> `LT` y `LTS` son la hora en Moment, y aquí la hora es `HH:mm`. Una `T` con una hora justo después
> sigue siendo la letra: `LTHH:mm` da `03/05/2024T09:04`.
>
> **Una letra repetida más veces de las que tiene su token también es un error.** `DDD` es el día
> del año en Moment y Java. TDC no tiene ese token, y el más largo con esa letra es `DD`. Lo mismo
> vale para `HHH`, `MMMMM` y `YYYYYY`. Los tokens de letras distintas pueden ir pegados:
> `YYYYMMDD` da `20240305`.
>
> **Un token se lee dondequiera que estén sus letras, también dentro de una palabra.** En
> `version YYYY` la `s` es un token, y la salida es `ver7ion 2024`. Ponga cada palabra entre
> [corchetes](#texto-literal-entre-corchetes): `[version] YYYY` da `version 2024`, y
> `DD [of] MM` da `05 of 03`.
>
> **`mm` son minutos; el mes es `MM`.** `%m` y un `yyyy-mm-dd` escrito a mano significan el
> mes, así que `YYYY-mm-DD` es un desliz fácil — y en una fecha sin hora imprime
> `2025-00-24` en cada fila. Un formato con minutos y sin hora ni segundos al lado recibe una
> advertencia; `HH:mm` y `mm:ss` no se tocan:
>
> ```
> warning[TDC310]: "mm" in format="YYYY-mm-DD" is minutes, and nothing else here is a time of day
> ```

Los nombres de mes y de día, y las cuatro formas de `L`, siguen el locale — ver
[abajo](#formatos-dependientes-del-locale-l-y-ll). Todo lo demás es igual en cualquier idioma.

La misma fecha bajo cuatro formatos — misma semilla, así que la fecha es idéntica en cada
línea y solo cambia la escritura:

```xml
<gen type="date" value="2020-01-01..2024-12-31" format="YYYY-MM-DD"/>
<gen type="date" value="2020-01-01..2024-12-31" format="DD.MM.YYYY"/>
<gen type="date" value="2020-01-01..2024-12-31" format="DD MMM YYYY"/>
<gen type="date" value="2020-01-01..2024-12-31" format="LL"/>
```

`tdcv2 demo.tdc`

```
YYYY-MM-DD    DD.MM.YYYY    DD MMM YYYY    LL
2023-11-08    08.11.2023    08 Nov 2023    November 8, 2023
2021-09-30    30.09.2021    30 Sep 2021    September 30, 2021
2020-05-23    23.05.2020    23 May 2020    May 23, 2020
```

### Texto literal entre corchetes

Todo lo que va entre corchetes se copia tal cual, así que se puede envolver una fecha en
texto fijo:

```xml
<gen type="date" value="2024-03-15..2024-03-15" format="[date:] YYYY-MM-DD"/>
```

`tdcv2 demo.tdc`

```
date: 2024-03-15
```

### Formatos dependientes del locale: `L` y `LL`

`L`, `LL`, `LLL` y `LLLL` siguen al locale, tomado del atributo `local` (o de
`local` en [`<env>`](../reference/tags.md#top)), igual que los tokens de nombre `MMMM`,
`MMM`, `dddd` y `ddd`. El locale por omisión es `en`. Las plantillas
numéricas como `YYYY-MM-DD` y `DD.MM.YYYY` nunca dependen del locale — solo de la
plantilla que se escribe.

Los locales enumerados junto a `local` en la [tabla de arriba](#de-un-vistazo) vienen
integrados en el motor. Cualquier otro traduce sus fechas cuando su pack de datos está
instalado e incluye un `DATE_LOCALE.json`: el georgiano, el letón y el kazajo imprimen sus
propios meses y días de la semana, incluida la forma del mes dentro de una fecha
(`15 იანვარს`). El archivo trae `L` y `LL`; `LLL` y `LLLL` se toman de él cuando los tiene,
y si no son `LL` más la hora, con el día de la semana delante.

Un locale sin palabras de fecha, puesto en `<env>`, imprime inglés con una advertencia
(`TDC272`). Puesto en el propio `<gen>`, se rechaza (`TDC153`). Un `DATE_LOCALE.json` con
un error se rechaza en los dos casos (`TDC170`), y el mensaje dice qué tiene mal.

Aquí está la fecha fija `2024-03-15` con `format="LL"`, primero en el locale inglés por
omisión y luego la misma fecha renderizada de nuevo con `local="ru"` para mostrar el
nombre del mes localizado y la forma larga — una demostración deliberada de
localización:

```xml
<gen type="date" value="2024-03-15..2024-03-15" format="LL"/>            <!-- en por omisión -->
<gen type="date" value="2024-03-15..2024-03-15" format="LL" local="ru"/> <!-- ruso -->
```

`tdcv2 demo.tdc`

```
default (en)   March 15, 2024
local="ru"     15 марта 2024 г.
```

`L` se desplaza igual: `03/15/2024` en `en`, `15.03.2024` en `ru`.

Un mes escrito **después de un número de día** toma la forma que el idioma usa ahí, y el nombre
corto sigue la misma regla que el completo. En ruso `D MMMM` es `15 марта` y `D MMM` es
`15 мар.`; sin día delante, `MMMM YYYY` y `MMM YYYY` dan `март 2024`.

## Trampas comunes, todas en un lugar

- Las fechas de entrada se parsean de forma **estricta** — use `YYYY-MM-DD` (o `.` / `/`), no texto libre.
- Ambos extremos del rango están **incluidos**.
- `value`, `range` y `from`/`to` son tres escrituras de una misma ventana — use la que mejor se lea.
- `L` / `LL` cambian con `local`; `YYYY-MM-DD` y compañía no.
- Los rangos de solo fecha avanzan por día; los de fecha y hora por milisegundo, salvo que se fije `precision`.
- `order="sequential"` RECORRE el rango; sin él cada fila es un sorteo independiente.
- En un eje recorrido `m` es el minuto y `mo` es el mes. `step="1mo15d"` se rechaza —
  escriba `45d` o `1mo`.
- `weekdays` filtra, `step` marca el ritmo. Se combinan, y ninguno reemplaza al otro.
- `today`, `now`, `value="birth"` y un generador **sin** límites leen el reloj, así que
  la semilla sola no los reproduce — fije el reloj con
  [`--now`](../reference/cli.md#--now--fijar-el-reloj).
- `of` mide desde otra columna y `plus` dice cuánto. La columna nombrada debe estar declarada
  **encima**, y los atributos que acotan el sorteo propio del generador (`from`, `to`, `value`,
  `range`, `order`, `step`, `oldest`, `youngest`, `precision`, `weekdays`) se rechazan a su lado.
- Un desplazamiento trabaja sobre la fecha que generó la columna fuente, no sobre el texto que
  imprimió, así que vale cualquier `format` y cualquier `local`. Solo una fecha que TDC no
  generó — leída de un fichero — tiene que estar en forma ISO.
- Las fechas viven en los años 1 a 9999, los que un año de cuatro cifras puede escribir. Un
  desplazamiento o un recorrido sin final que salga de ellos detiene la ejecución con un error.
- `format` aplica **solo** a fechas. Sobre identificadores de plantilla (SSN, IBAN, teléfono…) es un error — dele forma a esos con [filtros de interpolación](../core-concepts/output-formatting.md#top).

## Vea también

- [`format`](../reference/attributes.md#top), [`range`](../reference/attributes.md#top) y [`local`](../reference/attributes.md#top) en la referencia de atributos.
- **[Template](../generators/template.md#top)** — `person.b_day` y `date.range` comparten este mismo formateo de fechas.

---

← Anterior: [File](./file.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Symbol](./symbol.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/date)**
