<a name="top"></a>

[English](../../generators/text.md#top) · [Русский](../../ru/generators/text.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/text)**

← Anterior: [Descripción general](./overview.md#top) · **[Contenido](../README.md#top)** · Siguiente: [number](./number.md#top) →

---

# El generador `text`

**Úselo cuando** tenga una lista corta y fija de opciones de dónde elegir: género,
estatus, categoría, tipo de pago, nivel. Y si necesita proporciones exactas de cada
una (digamos, 60 % de una y 40 % de la otra), eso es un solo atributo extra.

Las salidas de ejemplo de abajo son ilustrativas: los valores exactos que produce un
`seed` dado pueden cambiar entre versiones del núcleo, pero las **cantidades** que
garantiza una máscara `percent` nunca cambian.

## De un vistazo

| Atributo  | Obligatorio | Qué hace                                                                             |
| :-------- | :---------- | :----------------------------------------------------------------------------------- |
| `value`   | **sí**      | Las opciones, separadas por comas: `"a,b,c"`                                         |
| `percent` | no          | Proporción exacta de cada opción; vea [más abajo](#proporciones-exactas-con-percent) |

Además de estos, `text` acepta los atributos transversales de los generadores:
`case=` / `mask=` para el [formato de salida](../guides/masks-and-case.md#top) y
`order=` / `cycle=` para el [orden de los valores](overview.md#top).

## `value` — una lista de opciones

El parámetro principal. Para `text`, `value` es una **lista separada por comas** con
las opciones de dónde tomar valores; el generador elige una al azar para cada fila.

> [!CAUTION]
> **La coma es el separador, y no hay forma de escaparla**
>
> Tres consecuencias que conviene conocer de antemano:
>
> - **Los espacios alrededor de una opción se recortan.** `value=" x , y "` da `x` e `y`,
>   no `" x "` ni `" y "`. Una opción que deba conservar un espacio al principio o al final
>   tiene que venir de un [archivo](file.md#top).
> - **Una opción no puede contener una coma.** `value="Smith, Jr.,Brown"` son tres opciones
>   — `Smith`, `Jr.` y `Brown` —, no las dos que quería el autor.
> - **Una coma suelta crea una opción VACÍA.** `value="a,,b"` son tres opciones, una de
>   ellas la cadena vacía, así que un tercio de las filas sale en blanco. Para dejar filas
>   en blanco a propósito está [`missing=`](../guides/missing-data.md#top), que lo dice.

```xml
<sequence name="Color">
    <gen type="text" value="red,green,blue"/>
</sequence>
```

`tdcv2 color.tdc (count=6)`

```
red
green
green
blue
red
red
```

Sin `percent`, las opciones se reparten **por partes iguales**, y por partes iguales
significa cantidades exactas, no un dado por fila. TDC reparte los valores en
**ventanas**: con tres opciones, cada 300 filas contienen cada valor exactamente 100 veces,
en un orden revuelto según el `seed`. El mismo `seed` siempre reproduce la misma
secuencia. Los valores pueden repetirse libremente de una fila a otra (`green` dos veces
arriba); si necesita que cada fila sea distinta, vea
[Valores únicos](../constructs/unique-values.md#top).

El valor de una fila nunca depende de `count`. Con la misma semilla, una ejecución de 6
filas es exactamente las primeras seis filas de una de 6 000, así que una prueba corta le
muestra cómo empieza la ejecución larga. El costo está en la última ventana: una ejecución
que se detiene a mitad de una sale cerca de partes iguales, no exactamente igual. Vea
[Determinismo](../core-concepts/determinism.md#top).

¿Quiere las opciones en el orden estricto de la lista en vez de al azar? Agregue
`order="sequential"` — vea [Resumen de generadores](overview.md#top).

> [!NOTE]
> **`value` se lee distinto en cada generador**
>
> `value` es la entrada principal de todos los generadores, pero su **significado
> depende de `type`**. En `text` es una lista de palabras completas; en
> [`number`](number.md#top) es un rango numérico como `1..100`; en [`date`](date.md#top) es
> un rango de fechas o una palabra de modo como `today`; en [`regex`](regex.md#top) es un
> patrón. Mismo atributo, gramática distinta — esta página cubre solo la lectura de
> `text`.

## Proporciones exactas con `percent`

Esto es lo que distingue a `text` de un simple selector aleatorio. Agregue `percent` y
cada 100 filas contienen los valores exactamente en esas proporciones. Lo aleatorio es
solo el _orden_ dentro de cada centena — por eso `percent` y `order="sequential"` se
excluyen (`TDC271`): recorrer la lista en orden ya fija qué valor recibe cada fila, y no
queda proporción que repartir.

```xml
<sequence name="Gender">
    <gen type="text" value="Hombre,Mujer" percent="60,40"/>
</sequence>
```

Las filas salen revueltas:

`tdcv2 gender.tdc (first 6 rows)`

```
Hombre
Mujer
Hombre
Mujer
Hombre
Mujer
```

…pero cuente una centena completa y el reparto es exacto. Sobre `count="100"`:

`tdcv2 gender.tdc (count=100, tallied)`

```
Hombre   60
Mujer    40
```

Exactamente 60 `Hombre` y 40 `Mujer` — no «como 60 %», sino 60. Cada centena completa
contiene el mismo reparto, así que 1 000 filas dan 600 y 400, y 1 000 000 de filas dan
600 000 y 400 000. Solo el orden depende de la semilla.

Entre dos centenas completas el reparto es cercano, no exacto: 250 filas dan 149 `Hombre`
y 101 `Mujer`. Las primeras 200 filas contienen 120 y 80, y las últimas 50 son la mitad de
la centena siguiente.

Antes de 0.6.0, el reparto era exacto con cualquier `count`, porque las proporciones se
acomodaban sobre toda la ejecución. Eso hacía que cada fila dependiera de `count`:
cambiarlo revolvía la columna desde la primera fila. Ahora una ejecución corta es el
comienzo de una larga, y el reparto es exacto en cada centena completa.

### Proporciones que no dividen parejo

Tres proporciones iguales son 33.33 % cada una, y ningún bloque de 100 filas puede
contener eso exactamente. Así que la ventana crece hasta que cada proporción cabe en un
número entero de filas. Para tres proporciones iguales la ventana es de 300 filas, y cada
valor ocupa exactamente 100 de ellas:

```xml
<sequence name="Grade">
    <gen type="text" value="A,B,C" percent=",,"/>
</sequence>
```

`tdcv2 grade.tdc (count=300, tallied)`

```
A   100
B   100
C   100
```

La misma configuración sobre 100 filas da 38 / 32 / 30, porque 100 filas son un tercio de
la ventana. Si necesita un reparto exacto en cada centena, escriba las proporciones como
porcentajes enteros: `percent="34,33,33"` da exactamente 34 / 33 / 33 sobre 100 filas.

> [!NOTE]
> **Cuánto mide una ventana**
>
> Reduzca las proporciones a los enteros más pequeños con la misma razón y súmelos: `60,40`
> se vuelve `3,2` (suma 5), tres proporciones iguales se vuelven `1,1,1` (suma 3). Si la suma
> es 100 o menos, la ventana es el múltiplo de 100 más pequeño que la suma divide: 100 filas
> para `60,40`, 300 para tres proporciones iguales. Si la suma pasa de 100, la ventana es la
> suma misma: `percent="46,"` sobre cinco valores significa `46` y cuatro proporciones de
> `13.5`, y la ventana es de 200 filas.

Las proporciones explícitas se comportan igual de literalmente:

```xml
<sequence name="Tier">
    <gen type="text" value="gold,silver,bronze" percent="50,30,20"/>
</sequence>
```

`tdcv2 tier.tdc (count=100, tallied)`

```
gold     50
silver   30
bronze   20
```

### Cantidades pequeñas

Una ejecución más corta que una ventana es una muestra de esa ventana, y una muestra puede
salir desbalanceada. Con `percent="50,50"` y `count="3"`, las tres filas son las primeras
tres de una centena revuelta que contiene 50 de cada valor:

`tdcv2 coin.tdc (value=Heads,Tails percent=50,50 count=3)`

```
Heads
Tails
Heads
```

Aquí el reparto es `2 + 1`. Con otras semillas es `1 + 2`, y en más o menos una ejecución
de cada cinco las tres filas llevan el mismo valor.

La muestra importa sobre todo cuando la proporción es **pequeña**. `percent="10"` sobre 5
filas pide media fila. En 2 000 semillas, el valor raro faltó en el 57 % de las
ejecuciones, apareció una vez en el 34 %, y dos veces o más en el resto. Una opción rara
puede desaparecer por completo de una ejecución corta mientras la configuración se ve
correcta. Multiplique la proporción por la cantidad de filas antes de confiar en ella; el
ejemplo resuelto está en
[Una proporción menor que un registro](../constructs/mix.md#una-proporción-menor-que-un-registro).

### Máscaras `percent` cortas

No hace falta llenar todas las posiciones. La regla es:

- **Un número fija la proporción de ese valor.**
- **Cada posición vacía reparte por partes iguales lo que queda de 100** — y «vacía»
  significa tanto una coma pelona dentro de la máscara _como_ cualquier posición más
  allá del final de una máscara más corta que la lista de valores.

La columna `Valores` de abajo es el largo de la lista de valores a la que se aplica la
máscara (la misma máscara se expande distinto para un número distinto de valores):

| Máscara  | Valores | Se expande a                 | Por qué                                                       |
| :------- | :------ | :--------------------------- | :------------------------------------------------------------ |
| `60`     | 2       | `60,40`                      | valor 1 = 60; el valor 2 se lleva el resto                    |
| `,58`    | 2       | `42,58`                      | valor 2 = 58; el valor 1 se lleva el resto                    |
| `,10,10` | 4       | `40,40,10,10`                | valores 3–4 = 10; los valores 1–2 reparten los 80 restantes   |
| `46,`    | 5       | `46,13.5,13.5,13.5,13.5`     | valor 1 = 46; los valores 2–5 reparten los 54 restantes (÷4)  |
| `,,25,,` | 5       | `18.75,18.75,25,18.75,18.75` | valor 3 = 25; los otros cuatro reparten los 75 restantes (÷4) |

Tome `46,` sobre una lista de cinco valores: solo se fijó la primera proporción, así
que los otros cuatro valores dividen en partes iguales el sobrante
`100 − 46 = 54` — `13.5` cada uno. La coma final solita nada más señala «y los demás
quedan abiertos».

Así que el ejemplo exacto de 60/40 de arriba se puede escribir aún más corto: la
segunda proporción es simplemente «el resto»:

```xml
<gen type="text" value="Hombre,Mujer" percent="60"/>
```

Si la máscara está **completa**, sus números deben sumar 100. Si tiene posiciones
vacías, los números que sí están deben sumar **a lo más** 100.

## Proporciones dentro de un subconjunto

Cuando la secuencia tiene un [`parent`](../core-concepts/sequences.md#top), los
porcentajes se cuentan entre las filas del **subconjunto filtrado**, no de toda la
ejecución: cada 100 filas del subconjunto contienen las proporciones exactas. Esa es la
clave de las dependencias jerárquicas — un reparto de «70 % Soldado / 30 % Capitán» que
aplica solo a los hombres, por ejemplo. Vea
**[Dependencias jerárquicas](../guides/hierarchical-dependencies.md#top)**.

## `percent` más allá de `text`

La misma gramática de máscara y las mismas ventanas mueven también las
proporciones de las ramas de un bloque `<mix>`: ahí el largo de la máscara se compara
contra el número de ramas `<case>` anidadas, y un `percent` omitido reparte los casos
de manera uniforme. Así que una vez que entendió `percent` aquí, lo entendió en todos
los lugares donde aparece.

## Formato

Como cualquier generador, `text` acepta `case=` / `mask=` y `order=` para transformar
su salida — por ejemplo, poner en mayúsculas la palabra elegida, o forzar el orden
secuencial. Vea **[Máscaras y mayúsculas](../guides/masks-and-case.md#top)**.

## Siguiente

- **[Number](number.md#top)** — enteros, rangos y cadenas de dígitos de ancho fijo.
- **[File](file.md#top)** — la misma idea de «elegir de una lista», pero la lista vive en un archivo o en una columna CSV.

---

← Anterior: [Descripción general](./overview.md#top) · **[Contenido](../README.md#top)** · Siguiente: [number](./number.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/text)**
