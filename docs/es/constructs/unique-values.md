<a name="top"></a>

[English](../../constructs/unique-values.md#top) · [Русский](../../ru/constructs/unique-values.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/constructs/unique-values)**

← Anterior: [Una fila por elemento (each)](./relational-tables.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Configuraciones que se comprueban solas (assert)](./self-checking.md#top) →

---

# Valores únicos

Los datasets reales tienen dos reglas distintas de «sin duplicados», y TDC ofrece una
herramienta separada para cada una:

| Mecanismo    | Alcance         | Significado                                              |
| :----------- | :-------------- | :------------------------------------------------------- |
| `<distinct>` | una fila        | los campos **no son iguales entre sí** dentro de la fila |
| `uniq`       | todas las filas | la **combinación de campos** es única en todo el dataset |

Conviene verlas como gemelas sobre dos ejes. `<distinct>` trabaja en **horizontal** —
dentro de una sola fila, de modo que nunca sale `José José` ni «nació en París, vive en
París». `uniq` trabaja en **vertical** — a lo largo de todo el dataset, de modo que el
mismo par `(nombre, apellido)` nunca aparece dos veces. Use cualquiera de las dos, o
ambas en una misma configuración sobre campos **distintos**. Sobre los mismos campos la
combinación se rechaza (`TDC267`): `uniq` reordena las columnas ya terminadas y no sabe
qué pares descartó la reparación de `<distinct>`, así que la desharía.

> [!NOTE]
> **Las salidas de ejemplo son ilustrativas**
>
> Los valores de abajo son los que produce una corrida típica. Las extracciones exactas
> pueden cambiar según la versión del core y el `seed`; lo que queda fijo es la
> **estructura** que garantiza cada herramienta (ninguna colisión dentro de la fila para
> `<distinct>`, ninguna combinación repetida para `uniq`).

![](../../img/guides/distinct-uniq.svg)

*Con qué frecuencia salió cada combinación de dos campos. En horizontal: el primer campo; en vertical: el segundo.*

- **A** — con distinct, sobre 60 filas: la diagonal queda vacía, porque una fila nunca puede repetir un valor entre sus campos
- **B** — con uniq, sobre 6 filas: ninguna celda pasa de 1, porque una combinación nunca puede repetirse entre filas — las celdas vacías son combinaciones a las que esta ejecución simplemente no llegó

## `<distinct>` — distintos dentro de una fila

Dos campos [`<gen>`](../generators/overview.md#top) que sacan de la **misma** lista corren
de forma independiente, así que tarde o temprano alguna fila toma el mismo valor dos
veces. Aquí un primer nombre y un segundo nombre vienen ambos de una lista corta de
cuatro nombres, así que las colisiones aparecen de inmediato:

```xml
<sequence name="Person">
    <gen name="First"  type="text" value="José,Antonio,Juan,Manuel"/>
    <gen name="Middle" type="text" value="José,Antonio,Juan,Manuel"/>
</sequence>
...
<data>${{Person.First}} ${{Person.Middle}}</data>
```

`tdcv2 person.tdc (8 rows)`

```
José Juan
Manuel José
José Manuel
Antonio Antonio
Manuel José
Juan José
Juan Juan
Antonio Manuel
```

Las filas 4 y 7 son `Antonio Antonio` y `Juan Juan` — una persona con el mismo primer y
segundo nombre no debería existir en los datos.

**La solución.** Se envuelven ambos campos en `<distinct>` — todo lo demás queda igual,
incluso el `seed`:

```xml
<sequence name="Person">
    <distinct>
        <gen name="First"  type="text" value="José,Antonio,Juan,Manuel"/>
        <gen name="Middle" type="text" value="José,Antonio,Juan,Manuel"/>
    </distinct>
</sequence>
```

`tdcv2 person.tdc (8 rows)`

```
José Juan
Manuel José
José Manuel
Antonio José
Manuel Antonio
Juan José
Juan Manuel
Antonio Juan
```

Ahora ninguna fila lleva dos veces el mismo nombre. La fila 4 cambió su segundo `Antonio` por el
`José` de la fila 5, y la fila 7 cambió su segundo `Juan` por el `Manuel` de la fila 8. Las demás
filas quedan **idénticas byte por byte**. Un intercambio no crea valores nuevos, así que en la
segunda columna cada nombre aparece exactamente las mismas veces que antes.

### Dos niveles

`<distinct>` funciona en dos lugares, con la misma regla en ambos: **los hijos directos
de `<distinct>` producen valores distintos en cada fila.**

**1. Dentro de una [`<sequence>`](../core-concepts/sequences.md#top)** — envuelve los
campos `<gen name="…">`. Se lee como «First ≠ Middle»:

```xml
<env count="6" seed="es" local="es">
    <sequence name="Person">
        <distinct>
            <gen name="First"  type="template" value="person.male.firstName"/>
            <gen name="Middle" type="template" value="person.male.firstName"/>
        </distinct>
    </sequence>
</env>
```

`tdcv2 person.tdc (6 rows)`

```
Gustavo Mateo
Esteban Máximo
Daniel Aurelio
Edgar Eleuterio
Elpidio Florencio
Jeremías José
```

Ambos campos sacan del mismo conjunto de nombres y, aun así, los dos valores de cada
fila siempre difieren.

**2. Dentro de [`<env>`](../core-concepts/configuration.md#top)** — envuelve bloques
`<sequence>` completos. Un caso clásico es «país de nacimiento» contra «país de
residencia»: dos extracciones independientes de la misma lista de países caen de vez en
cuando en el mismo país dentro de una fila.

```xml
<env count="100" seed="s" local="es">
    <distinct>
        <sequence name="Birth"><gen type="template" value="location.country"/></sequence>
        <sequence name="Live"><gen type="template" value="location.country"/></sequence>
    </distinct>
</env>
```

`tdcv2 migration.tdc (6 rows) — Birth -> Live`

```
Camerún -> Malí
Portugal -> Barbados
Islas Marshall -> Eslovaquia
Estados Unidos -> China
Rumania -> Kiribati
Chad -> Nueva Zelanda
```

Ahora el país de nacimiento y el país de residencia de una misma fila nunca coinciden.

### Cómo funciona, y los detalles

Los miembros que toman sus valores de una lista (una lista `text`, un pack, un archivo, los casos de
un [`<mix>`](mix.md#top)) **se reparten juntos**. Cuando a una fila le tocaría dos veces el mismo texto,
cambia un valor con una fila cercana. Un intercambio solo mueve valores, así que cada
[`percent`](../generators/text.md#top) sigue siendo exacto en cada miembro.

Un miembro sin cuotas, como un número, una fecha o un patrón, **se vuelve a extraer** hasta que
difiere. Junto a una lista, es él quien cede. La salida para un `seed` dado no cambia, ni en el motor
en memoria ni en streaming.

Detalles que vale la pena conocer:

- **Se comparan los valores, no las fuentes.** Si dos campos leen de archivos distintos
  pero resulta que producen la misma palabra, `<distinct>` los separa de todos modos.
- **Los grupos son independientes.** Un `<distinct>` para el primer y segundo nombre y
  otro aparte para otra cosa no se estorban; puede tener varios.
- **Un vacío no es un valor.** Se permiten dos celdas vacías en una fila, vengan de donde vengan,
  y también el texto de `missing_as=`. En un grupo `<uniq>` es distinto: allí un vacío cuenta como
  un valor.
- **Los campos fuera de `<distinct>`** no conservan restricción alguna.
- **Cada `<gen>` de dentro necesita un `name=`.** `<distinct>` encuentra los valores de una fila por
  los nombres de sus campos, así que un `<gen>` sin nombre es el error `TDC343`. También lo es un
  `<distinct>` alrededor de ramas `<gen if="…">`: una sola rama escribe el valor de la fila y no hay
  nada que comparar.
- **Con muy pocos valores falla de forma limpia.** Si una lista tiene menos valores
  distintos que la cantidad de campos que deben diferir (digamos, una palabra para dos
  campos), TDC lanza un error claro en vez de quedarse en un ciclo infinito.
- **Un miembro con un solo valor lo conserva.** Un [`<switch>`](switch.md#top) cuyos casos son texto
  simple da siempre el mismo valor. Los demás miembros le ceden el sitio, esté escrito donde esté.
- **Dos configuraciones no pueden conservar todas las cuotas.** Se pide un mismo texto en más filas de
  las que hay, o un miembro está en filas que solo se conocen durante la ejecución, como con
  `if="Age > 60"`. Los valores
  siguen siendo distintos en cada fila, y `check` avisa con `TDC345`. Vea
  [Cuando una cuota no se puede conservar](../guides/distinct.md#cuando-una-cuota-no-se-puede-conservar).
- **En el nivel `<env>` el grupo acepta solo secuencias de un valor** — un `<gen>`
  simple, un [`<mix>`](mix.md#top) o un [`<switch>`](switch.md#top). Una secuencia compuesta
  (de varios campos) se rechaza ahí con el error `TDC129`.

## `uniq` — la combinación nunca se repite

`uniq="true"` en una [`<sequence>`](../core-concepts/sequences.md#top) **compuesta**
significa que la combinación de **todos** sus campos no se repite en ninguna parte del
dataset. `(José, García)` y `(José, Ruiz)` están bien; dos `(José, García)` no.

En una secuencia **simple** — un solo `<gen>` sin nombre — `uniq="true"` significa que
el propio valor no se repite: el sorteo corre **sin reemplazo**. Un pack ponderado
conserva su sentido (los nombres frecuentes tienen más probabilidad de entrar), pero
nada aparece dos veces. Cuando la fuente tiene menos valores distintos que registros, la
corrida se rehúsa por adelantado nombrando ambos números — nunca una repetición
silenciosa. Fuentes soportadas: listas `text`, packs `template`, columnas `file`,
rangos enteros simples (`value="1..100000"`) y
patrones [`regex`](../generators/regex.md#top) y [`advanced_regex`](../generators/advanced-regex.md#top),
que son finitos y por eso se pueden contar — en `advanced_regex` las cuotas siguen siendo exactas,
y cada cuota debe tener sitio para sus propias filas; `increment`/`decrement` son únicos por
construcción. Un generador cuyos valores no pueden contarse (`date`, …) se rechaza con un mensaje
que lo dice tal cual.

```xml
<sequence name="Person" uniq="true">
    <gen name="first" type="template" value="person.male.firstName"/>
    <gen name="last"  type="template" value="person.lastName"/>
</sequence>

<block>
    <line><data>${{Person.first}} ${{Person.last}}</data></line>
</block>
```

Ningún par `(first, last)` se repite. Con 200 nombres y 500 apellidos hay hasta 100 000
pares únicos; si pide más, obtiene un error honesto por adelantado (vea abajo).

### Antes y después, en un conjunto diminuto

Dos campos con conjuntos diminutos — `first ∈ {Ana, Beto}` y `last ∈ {Ruiz, León}` — dan
solo 4 pares posibles. Se piden 4 filas.

**Sin `uniq`** (cada campo aleatorio por su cuenta):

```xml
<sequence name="P">
    <gen name="first" type="text" value="Ana,Beto"/>
    <gen name="last"  type="text" value="Ruiz,León"/>
</sequence>
<block><line><data>${{P.first}} ${{P.last}}</data></line></block>
```

`tdcv2 p.tdc (4 rows, counted)`

```
Ana Ruiz    2
Beto León   2
```

Las combinaciones **se repiten**: `Ana Ruiz` y `Beto León` salieron dos veces cada una,
mientras que `Ana León` y `Beto Ruiz` no aparecieron nunca. El azar no sabe nada de
unicidad.

**Con `uniq="true"`** (la misma configuración, con un atributo añadido):

```xml
<sequence name="P" uniq="true">
    <gen name="first" type="text" value="Ana,Beto"/>
    <gen name="last"  type="text" value="Ruiz,León"/>
</sequence>
```

`tdcv2 p.tdc (4 rows, counted)`

```
Ana León    1
Ana Ruiz    1
Beto León   1
Beto Ruiz   1
```

Los 4 pares, una vez cada uno, sin repeticiones.

### Las proporciones se conservan

Un valor que sale de una lista solo **se mueve** de una fila a otra; nunca cambia cuántos
hay de cada uno. Por eso una lista con [`percent`](../generators/text.md#top) sigue siendo
exacta — la unicidad y una distribución exacta conviven. `percent="70,30"` sigue
repartiendo 70/30 incluso mientras cada combinación se mantiene única.

Un [`number`](../generators/number.md#top), una fecha ([`date`](../generators/date.md#top)) o un patrón no
tienen partes que conservar. Donde una combinación se repite, la fila posterior vuelve a sortear ese
campo hasta que la combinación es nueva, y ninguna otra fila cambia. Un número con varias longitudes
se queda en la longitud que le tocó a su fila, así que las partes de `length=` también siguen
exactas, y una columna con [`repeat="1..3"`](multiple-values.md#top) conserva cuántos valores tiene cada
fila. Si en el mismo `<case>` hay una lista junto al número, solo se vuelve a sortear el número y el
valor de la lista se queda. Un patrón con una
[elección ponderada](../generators/advanced-regex.md#la-elección-ponderada), como
`(?%{70:RU;30:US})-[0-9]`, conserva la rama que le tocó a su fila, y solo se vuelve a sortear el dígito.
Lo mismo hace un [paquete de datos](../data-packs/writing-your-own.md#top) que lleva partes en su
interior: lo que tiene una parte asignada se queda, y los números, las fechas y los patrones de al lado se vuelven a sortear.
Una celda vacía sigue vacía, y un número con `anomaly_flag=` nunca se
vuelve a sortear, porque la marca que lleva al lado habla del primer sorteo.

### `uniq` cambia con `count`

En TDC una ejecución corta es el comienzo de una larga: las primeras 100 filas de una ejecución
de 1000 son la ejecución de 100. Una **combinación** única es una de las excepciones, por
definición. Que una combinación pueda aparecer depende de todas las demás filas, así
que TDC acomoda las columnas con `uniq` a lo largo de toda la ejecución de una vez, y otro
`count` da otro acomodo. Esta es la secuencia `P` de arriba con un tercer nombre y un
tercer apellido (`Caro`, `Sanz`), con `seed="demo"`:

`tdcv2 u.tdc  —  count=4 y count=8`

```
count=4:   Ana Sanz | Caro Sanz | Beto León | Beto Ruiz
count=8:   Beto León | Caro León | Ana León | Caro Sanz | Beto Sanz | Ana Sanz | Beto Ruiz | Caro Ruiz
```

Depure el formato y los campos con una ejecución pequeña, pero no espere que sus filas
abran la grande. `uniq="true"` sobre una sola columna sigue la regla general: una ejecución más
larga solo añade filas al final. Ahí también puede cambiar únicamente una columna
[`advanced_regex`](../generators/advanced-regex.md#top). Vea [Determinismo y
proporciones](../core-concepts/determinism.md#una-ejecución-larga-empieza-por-la-corta).

### La verificación de viabilidad — antes de generar

Antes de renderizar, TDC calcula si siquiera es posible formar `count` combinaciones
únicas con sus datos. Si no lo es, obtiene un error **de inmediato**, no horas después:

`tdcv2 big.tdc`

```
tdcv2: uniq "Person" is infeasible — its data supports at most 5000 distinct rows,
but 10000 were requested. Widen a column's values or lower count.
```

El conjunto diminuto ilustra lo mismo. Solo existen 4 pares; si pide `count="5"`, TDC no
se pone a batallar: dice la verdad de inmediato:

`tdcv2 p5.tdc`

```
tdcv2: uniq "P" is infeasible — its data supports at most 4 distinct rows,
but 5 were requested. Widen a column's values or lower count.
```

Para un grupo `<uniq>` de listas y rangos, [`tdcv2 check`](../reference/cli.md#tdcv2-check) hace
el mismo cálculo sin ejecutar la configuración (`TDC341`).

> [!NOTE]
> **Deje un margen cómodo**
>
> El número máximo de combinaciones únicas está acotado por el producto de la cantidad de
> valores **distintos** de cada campo. Las listas [`text`](../generators/text.md#top) sin `percent` se
> reparten en partes iguales y un rango [`number`](../generators/number.md#top) se vuelve a sortear donde
> hace falta, así que alcanzan ese máximo. Un `percent` desigual lo baja: al valor frecuente se le
> acaban antes las parejas. También lo bajan las longitudes que se reparten entre las filas, como
> `repeat="1..3"` o `length="1,3"`: un tercio de las filas puede llevar un solo valor, y los valores
> cortos se acaban antes. En ambos casos deje un margen cómodo: muchas más combinaciones posibles que
> el `count`.
>
> Déjelo también para un número con `distribution=`. Cuando se usan casi todas las combinaciones, cada
> número hace falta más o menos las mismas veces, así que se reparten por igual y la curva se pierde.

## `<uniq>` — entre secuencias separadas

Cuando los campos viven en secuencias **distintas**, envuélvalos en `<uniq>…</uniq>`: la
**combinación de los valores de esas secuencias** se vuelve única en todas las filas:

```xml
<uniq>
    <sequence name="First"><gen type="template" value="person.male.firstName"/></sequence>
    <sequence name="Last"><gen type="template" value="person.lastName"/></sequence>
</uniq>
<block><line><data>${{First}} ${{Last}}</data></line></block>
```

En el grupo solo pueden ir secuencias de un valor (un [`<gen>`](../generators/overview.md#top)
simple, un `<mix>` o un `<switch>`); una secuencia compuesta no puede.

Aquí una celda vacía cuenta como valor. Cuando `parent=`, `if=` o un `<switch>` sin un `<case>` que
coincida deja vacío un miembro en una fila, `Ann` junto a una celda vacía también puede aparecer
una sola vez. La celda vacía se queda en su fila y se mueven los demás miembros. Una fila en la que
todos los miembros están vacíos no se compara con ninguna.

#### Un `<switch>` en el grupo lo corta en bloques

Un valor conmutado responde al sujeto de su propia fila: un nombre masculino
pertenece a una fila masculina y a ninguna otra. Así que un grupo con un
`<switch>` queda dividido por ese sujeto —las filas masculinas se intercambian
entre sí, las femeninas entre sí— y el alcance del grupo es la suma de lo que
cabe en cada bloque, no el producto de todas las columnas.

Los demás miembros se mueven libremente, y se **reparten entre los bloques
en proporción a su tamaño** antes de ordenar nada dentro de ellos. Importa más de lo que
parece. Dentro de un grupo, una lista `text` se dispone en partes exactas sobre la
columna entera; el corte le entrega luego a un bloque los valores que allí cayeron. En una forma el
bloque masculino salió con siete de un valor, tres de otro y cuatro de un tercero
donde un reparto parejo es cinco, cinco y cuatro, y esa fue la diferencia entre
rechazar una corrida y generarla.

El multiconjunto no se toca, solo se distribuye, así que cada `percent=` que usted
declaró sobrevive exacto. La columna conmutada y el sujeto por el que se cortaron los bloques se
quedan en su bloque. Una columna que no lee nada más puede tomar un valor de cualquier fila de la
ejecución.

Un `<switch>` no es la única columna que sigue a su fila. También lo hacen una dirección de pack
con una columna dentro, el parámetro de una distribución, una fórmula, un `filter=`, `of=` y un
`missing_when=`. Un valor así se intercambia solo entre las filas que coinciden en aquello de lo
que salió, así que un nombre elegido para España nunca cae en una fila que dice Francia. Cuando
esas filas no dan bastantes combinaciones distintas, la ejecución se detiene y dice cuántas hay.

Algunas columnas no se mueven nunca: los miembros de un vínculo `row=`, una lista con
`order="sequential"`, un contador, un `timeseries` y un `pattern`. Se mueven las columnas libres
que tienen al lado.

#### Hasta dónde llega un grupo

Dentro de un grupo, las listas se disponen en partes exactas sobre toda la ejecución —una lista
`text`, de pack o de archivo por igual—, y el reparto que divide una columna libre entre los bloques
del `<switch>` entrega sus unidades sobrantes por una lista global de reclamos, de modo que ningún
bloque se queda sin un valor. Un número, una fecha o un patrón se vuelve a sortear donde un registro
se repite. Cuando todas las listas tienen partes iguales, el resultado es un borde limpio: con dos
sujetos, tres nombres cada uno y cinco valores compartidos, **todo count hasta el techo de 30 se
genera, desde cualquier semilla, y todo count por encima se rechaza**. Tres nombres junto al rango
`1..9` forman 27 combinaciones, y todo count hasta 27 se genera.

Un `percent` desigual baja el techo, porque al valor frecuente de la lista se le acaban antes las
parejas. Con `percent="60,20,20"` en esos tres nombres, el frecuente tiene nueve números a los que
acompañar, así que llena nueve filas como mucho, y la corrida más grande es de 15 filas.

El rechazo dice qué permitían los datos:

`tdcv2 tight.tdc`

```
tdcv2: uniq: group "G × F × L" cannot produce 31 unique combinations — the values
drawn for these sequences allow at most 30 distinct rows. Add more values to a
member (more distinct names, wider ranges…) or lower the count.
```

La cifra es el alcance del **grupo entero** — los bloques en que lo cortó el
`<switch>`, sumados. Con listas de partes iguales, y con rangos junto a ellas, es
exactamente el count más alto que sí se genera; en los demás casos es una cota superior. Si un
count es rechazado, el arreglo es más valores en algún miembro: más nombres distintos, rangos más
anchos.

> [!NOTE]
> **No es un id único**
>
> Se trata de la unicidad de una **combinación de campos**, no de un contador. Para un
> número corrido, use [`increment`](../generators/counters.md#top).

### Cómo hacer único un valor _unido_

`uniq` es una propiedad del **sorteo**. Una secuencia cuyo valor se
[computa](../compute/overview.md#top), o se elige por fila con `if=`, no sale de ninguna
bolsa — no hay nada que tomar sin reposición —, así que `uniq=` sobre ella se rechaza
con [`TDC218`](../reference/errors.md#top) en vez de ignorarse en silencio.

Ponga `uniq` sobre las partes y únalas en la salida:

```xml
<uniq>
    <sequence name="Area"><gen type="number" value="900..999"/></sequence>
    <sequence name="Group"><gen type="number" value="1..99" length="2" first_zero="true"/></sequence>
    <sequence name="Serial"><gen type="number" value="1..9999" length="4" first_zero="true"/></sequence>
</uniq>
<block><line><data>${{Area}}${{Group}}${{Serial}}</data></line></block>
```

La terna `(Area, Group, Serial)` es única en cada fila y, como cada parte tiene un
**ancho fijo** — 3, 2 y 4 dígitos —, la cadena de nueve dígitos se puede volver a
partir en la terna de una sola manera. Una terna única da, pues, una cadena única.

Esa última frase es todo el truco, y también su límite. Si el ancho de una parte
variara, dos ternas distintas se unirían en la misma cadena: `9|15…` y `91|5…` se leen
igual cuando el límite ya no está.

## Volúmenes grandes

Qué motor corre `uniq`, y por tanto cuánta memoria ocupa, depende de cómo lo haya escrito:

- **`uniq="true"` sobre un [contador](../generators/counters.md#top)** corre en streaming. Un contador
  no se repite por sí solo, así que no hay nada que recordar y la memoria no crece.
- **`uniq="true"` sobre una secuencia compuesta de listas `text`, o un grupo `<uniq>` en el nivel
  env**, va al motor exacto en disco: acomoda cada columna y luego **revisa las tuplas y repara las
  colisiones**. La memoria se mantiene acotada mientras haya pocas repeticiones.
- **`uniq="true"` sobre una sola columna sorteada** — el caso común — extrae sin
  reposición, y para eso hacen falta la bolsa y los valores ya tomados. Ese es el motor en
  memoria: la memoria crece con `count` y la corrida queda limitada por la RAM. El mismo motor toma
  una secuencia compuesta con cualquier otro tipo de campo (un número, una fecha, un paquete) o con
  `parent=`, y un grupo `<uniq>` sobre referencias a un pool.

[Qué motor corre su configuración](../guides/large-outputs.md#qué-motor-corre-su-configuración)
tiene el enrutamiento completo.

> [!CAUTION]
> **`uniq` exacto sobre una salida enorme cuesta tiempo, y lo que más cuesta son las repeticiones**
>
> La revisión pasa por cada fila, y luego hay que reparar cada repetición. Cuanto más se acerca
> `count` al número de combinaciones que sus valores pueden formar, más repeticiones hay y más tarda
> la corrida. Con pocas, `uniq` es práctico a escala de gigabytes; los tiempos medidos están en
> [Rendimiento](../guides/performance.md#unicidad-a-escala-de-gigabytes).
>
> Si una corrida es demasiado lenta, **dé más valores a las columnas**: listas más largas, rangos más
> amplios, una columna más en el grupo. Si solo necesita algo que nunca se repita, tome un
> [contador](../generators/counters.md#top): es único **por construcción** y no cuesta nada.

La salida de emergencia `mode="memory"` (el motor pequeño en RAM) también soporta todas
las formas de `uniq` — exacto, pero acotado por la RAM. Vea **[Salidas grandes](../guides/large-outputs.md#top)**.

## Véase también

- **[Secuencias](../core-concepts/sequences.md#top)** — las secuencias compuestas y los
  campos, las estructuras sobre las que operan `uniq` y `<distinct>`.
- **[Determinismo y proporciones](../core-concepts/determinism.md#top)** — por qué una
  ejecución corta es el comienzo de una larga, y por qué `uniq` es la excepción.

---

← Anterior: [Una fila por elemento (each)](./relational-tables.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Configuraciones que se comprueban solas (assert)](./self-checking.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/constructs/unique-values)**
