<a name="top"></a>

[English](../../generators/number.md#top) · [Русский](../../ru/generators/number.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/number)**

← Anterior: [text](./text.md#top) · **[Contenido](../README.md#top)** · Siguiente: [template](./template.md#top) →

---

# El generador `number`

**Úselo cuando** necesite un entero —un id, un código, un precio, una edad— dentro de
un rango; o una cadena de exactamente _N_ dígitos (incluso cientos o miles de ellos,
mucho más allá de lo que cabe en un tipo numérico común).

El generador `number` tiene varios modos, y se elige según cuál de `value` y `length`
se le dé. Esta página recorre cada uno.

## De un vistazo

| Atributo     | Obligatorio | Qué hace                                                                            |
| :----------- | :---------- | :---------------------------------------------------------------------------------- |
| `value`      | no          | `bit`, un número `"50"`, una lista `"10,20,35"`, un rango `"100..999"`, o una mezcla |
| `length`     | no          | Ancho fijo `"10"`, un rango `"2-10"`, o grupos `"2,10-12"`                          |
| `percent`    | no          | Proporciones para los grupos de `length`, p. ej. `length="2,10-12" percent="85,15"` |
| `first_zero` | no          | `true` / `false` — si se permite un cero inicial                                    |
| `include`    | no          | Agrega números o rangos a `value`                                                   |
| `exclude`    | no          | Quita números o rangos de `value`                                                   |
| `decimals`   | no          | Dígitos después del punto decimal, `0`–`10` — vuelve fraccionaria la columna        |

**Sin** `value` y **sin** `length`, `number` emite un solo dígito aleatorio del `0`
al `9`.

`tdcv2 demo.tdc`

```
7
2
9
0
4
```

## Un solo bit

`value="bit"` da un `0` o un `1` al azar — práctico para banderas tipo booleano.

```xml
<gen type="number" value="bit"/>
```

`tdcv2 demo.tdc`

```
1
1
1
1
0
```

## Un número, o unos pocos

`value` acepta un único número cuando la columna siempre lo contiene, y una lista
separada por comas cuando contiene uno de varios:

```xml
<gen type="number" value="50"/>        <!-- siempre 50 -->
<gen type="number" value="10,20,35"/>  <!-- uno de los tres -->
```

`tdcv2 demo.tdc`

```
50        35
50        20
50        35
50        20
50        10
```

La lista se sortea de nuevo en cada fila, así que las proporciones son iguales solo de
forma aproximada: sobre 3 000 filas `value="10,20,35"` da 1015, 953 y 1032. Cuando los
conteos tienen que ser exactos, escriba la lista en [`text`](text.md#top), que reparte 1 000 de
cada uno.

A cambio, en `number` cada valor es un número por construcción. Una lista `text` puede
llevar palabras, y [`anomaly=`](../guides/anomalies.md#top) no puede multiplicar una palabra:
con `value="hello,50"` los picos salen solo la mitad de las veces pedidas.

## Un rango

Déle a `value` un rango en la forma `from..to` (inclusivo) y obtiene un entero
aleatorio dentro de él.

```xml
<gen type="number" value="1000..9999"/>
```

`tdcv2 demo.tdc`

```
7990
6325
8602
6092
3258
```

Dos reglas sobre la sintaxis:

- El separador es **siempre** `..`, nunca un guion solo.
- Un `-` solo dentro de `value` es el **signo de menos** de un número negativo, así
  que los rangos negativos funcionan sin más:

```xml
<gen type="number" value="-500..-200"/>
```

`tdcv2 demo.tdc`

```
-267
-322
-246
-330
-425
```

### Los ceros a la izquierda se conservan

Si el rango se escribe con ceros a la izquierda, el ancho se preserva — excelente
para códigos de ancho fijo:

```xml
<gen type="number" value="0000..9999"/>
```

`tdcv2 demo.tdc`

```
7767
5916
8446
5658
2509
```

En un archivo Parquet esa columna es texto, así que los ceros se conservan también allí.

## Varios rangos a la vez

Pase una lista separada por comas de rangos entre corchetes y TDC elige primero un
rango al azar, y luego un número dentro de él.

```xml
<gen type="number" value="[0..100],[345..678],[1934..2026]"/>
```

`tdcv2 demo.tdc`

```
1952
662
1975
664
85
```

> [!NOTE]
> **Detalle de la distribución**
>
> Con una **lista** de rangos, cada _rango_ es igual de probable, y luego un número
> _dentro_ del rango elegido es igual de probable — de modo que los números
> individuales **no** quedan uniformes sobre el conjunto completo. Si quiere una
> elección genuinamente uniforme sobre un rango al que le faltan unos cuantos huecos,
> use `exclude` (más abajo) en su lugar.

## Ancho fijo con `length` (relleno)

Cuando da **ambos**, `value` y `length`, `length` funciona como ancho de
presentación: los números cortos se rellenan con ceros a la izquierda y los más
largos se imprimen tal cual. Misma semilla, así que los números son idénticos — lo único
que cambia es el ancho:

```xml
<gen type="number" value="1..999"/>            <!-- valor crudo -->
<gen type="number" value="1..999" length="4"/> <!-- misma serie, ancho 4 -->
```

`tdcv2 demo.tdc`

```
raw    length="4"
770  →  0770
350  →  0350
79   →  0079
959  →  0959
208  →  0208
```

Los números no cambiaron — nada más se rellenaron a cuatro dígitos. En este modo de
relleno se permite un cero inicial por omisión (para que un valor corto pueda
alcanzar el ancho).

El signo menos cuenta como un carácter y siempre va primero: `-45` con `length="4"` es `-045`. Los ceros
a la izquierda del propio rango cuentan solo dígitos, así que `value="-05..05"` da `-03` y `05`.

## `decimals` — una columna fraccionaria

**Problema.** Un precio, una tasa, una medición. `value="1..999"` da números enteros;
`decimals="2"` da el mismo rango con dos dígitos después del punto.

```xml
<gen type="number" value="1..999" decimals="2"/>
```

`tdcv2 price.tdc`

```
776.15
591.50
843.99
```

`decimals` toma un entero de **0 a 10**, en un rango, en una distribución y en un
[`timeseries`](timeseries.md#top) por igual. Cualquier otra cosa la rechaza `check`, antes de la
corrida:

`tdcv2 check price.tdc (decimals="11")`

```
error[TDC316]: decimals="11" is not a whole number from 0 to 10
```

Un valor que se redondea a cero se imprime como cero: `-0.001` con `decimals="2"` es `0.00`, no
`-0.00`. Un valor negativo que no se redondea a cero conserva su signo.

**Reemplaza** a `length` en vez de sumarse a él — un valor fraccionario no tiene ancho
entero que rellenar, así que el par es `TDC278`:

`tdcv2 check price.tdc`

```
error[TDC278]: length="8" is not read beside decimals="2" — a fractional value has no integer width to pad
```

Tampoco se combina con
[`include` / `exclude`](#agregar-y-quitar-números-include--exclude). Para una columna
fraccionaria sacada de una **forma** y no de un rango plano, vea
[Distribuciones estadísticas](../guides/statistical-distributions.md#top).

## Modo cadena de dígitos

Déle `length` **sin** `value` y el generador cambia de modo: arma el resultado dígito
por dígito y siempre devuelve una cadena de exactamente ese largo. Esto no es un
número de JavaScript — es texto —, así que puede generar identificadores de cientos o
miles de dígitos.

```xml
<gen type="number" length="10" first_zero="true"/>
```

`tdcv2 demo.tdc`

```
7299399441
5929481897
8462586083
5905900972
2876831899
```

<!-- doc-check: 200 rows, 15 lines match /^0/ -->

Aquí `first_zero="true"` permite un cero inicial. Ninguna de estas cinco empieza por uno
— un cero inicial sale una vez de cada diez, así que una muestra corta a menudo no lo
tiene. Sobre 200 filas aparece 15 veces; sin el atributo, 0 veces. Eso es todo lo que
hace: sin él, el primer dígito en este modo nunca es cero.

### Largo variable

`length` puede ser a su vez un rango, o grupos con proporciones:

```xml
<gen type="number" length="2-10"/>                       <!-- largo aleatorio de 2 a 10 -->
<gen type="number" length="2,10-12" percent="85,15"/>    <!-- 85 % cortos, 15 % largos -->
```

`tdcv2 demo.tdc`

```
length="2-10"            → 70270136
length="2,10-12" 85/15   → 77
```

El `percent` de aquí funciona exactamente igual que en [`text`](text.md#proporciones-exactas-con-percent):
sobre `count="100"`, exactamente 85 valores son de largo 2 y 15 son de largo 10 a 12.

## `first_zero` — controlar el cero inicial

`first_zero` decide si el **primer** dígito puede ser `0`. El valor por omisión
depende del modo:

- **Modo relleno** (con `value`): el cero inicial está **permitido** por omisión,
  para que el relleno alcance el ancho. `first_zero="false"` lo prohíbe — TDC
  entonces saca un valor que ya trae suficientes dígitos:

```xml
<gen type="number" value="0..9999" length="4"/>                    <!-- cero permitido -->
<gen type="number" value="0..9999" length="4" first_zero="false"/> <!-- sin cero -->
```

`tdcv2 demo.tdc`

```
default        first_zero="false"
7701      →     7701
3494      →     3494
0785      →     2379
9597      →     9597
2078      →     2078
```

Solo `0785` (el único valor que empezaba con cero) se reemplaza por un `2379` de
cuatro dígitos completos; todo lo demás ya no tenía cero inicial y queda intacto.

- **Modo cadena de dígitos** (sin `value`): el cero inicial está **prohibido** por
  omisión. Pase `first_zero="true"` cuando la cadena pueda empezar con cero (el
  ejemplo de diez dígitos de arriba).

## Agregar y quitar números: `include` / `exclude`

Para abrirle un par de huecos a un rango sin tener que deletrear una lista de
subrangos, use `exclude` (quitar) e `include` (agregar). Los valores son números o
rangos `a..b`, separados por comas.

```xml
<gen type="number" value="0..9" exclude="3"/>               <!-- del 0 al 9 menos el 3 -->
<gen type="number" value="1000..9999" exclude="1234,5678"/> <!-- ids menos dos -->
<gen type="number" value="0..100" exclude="40..60"/>        <!-- sin la parte de en medio -->
<gen type="number" value="0..9" include="100"/>             <!-- del 0 al 9 y también el 100 -->
```

`tdcv2 demo.tdc`

```
value="0..9" exclude="3"               → 7
value="1000..9999" exclude="1234,5678" → 7931
value="0..100" exclude="40..60"        → 82
value="0..9" include="100"             → 8
```

Vale la pena saber:

- **La elección sí es genuinamente uniforme** sobre todo lo que queda. `value="0..9"
exclude="3"` da exactamente 1/9 para cada uno de los nueve números
  sobrevivientes — a diferencia de una lista de rangos, donde lo que pesa igual son
  los rangos, no los números.
- **Un conjunto no tiene decimales.** `include`/`exclude` forman un conjunto de números enteros
  y eligen uno uniformemente, así que `decimals=` no tiene nada que redondear. Juntos se
  rechazan (`TDC255`).
- **`exclude` tiene la última palabra.** El conjunto final es
  `(base ∪ include) − exclude`, así que un número agregado por `include` y quitado por
  `exclude` desaparece. Si no queda nada después de los modificadores, eso es el error
  `TDC087`.

Estos modificadores necesitan un `value` de tipo **rango**; no aplican al modo cadena
de dígitos (solo con `length`).

## Detalles a tener presentes, todos juntos

- Los rangos usan `..`, nunca `-` (un `-` solo es un signo de menos).
- El ancho con ceros a la izquierda se conserva: `value="0000..9999"` → `"0034"`.
- El modo cadena de dígitos devuelve **texto**, no un número — seguro para ids enormes.
- En una lista de rangos, lo uniforme son los rangos, no los números individuales —
  use `exclude` para una elección uniforme con huecos.

## Vea también

- [`length`](../reference/attributes.md#top) y [`first_zero`](../reference/attributes.md#top) en la referencia de atributos.
- **[Text](text.md#top)** — la misma maquinaria de `percent` exacto, para listas.

---

← Anterior: [text](./text.md#top) · **[Contenido](../README.md#top)** · Siguiente: [template](./template.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/number)**
