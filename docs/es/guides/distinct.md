<a name="top"></a>

[English](../../guides/distinct.md#top) · [Русский](../../ru/guides/distinct.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/distinct)**

← Anterior: [Datos coherentes y relacionales](./coherent-data.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Leer archivos y CSV](./files-and-csv.md#top) →

---

# La etiqueta `<distinct>`

**Conviene usarla cuando** dos campos de la misma fila sacan del mismo conjunto y no
deben caer en el mismo valor: un primer nombre y un segundo nombre que no deberían salir
`José José`, un país de nacimiento y un país de residencia que no deberían ser
idénticos. `<distinct>` dice: _sus hijos directos, dentro de una fila, deben diferir
entre sí._

Esta es una regla **horizontal** — mira a lo ancho de los campos de una sola fila. Su
gemela vertical es [`uniq`](../constructs/unique-values.md#top), que evita que la **fila completa** se
repita en cualquier parte del dataset. Use cualquiera, o ambas en una misma
configuración sobre campos **distintos**: sobre los mismos campos la combinación se
rechaza (`TDC267`).

> [!NOTE]
> **Las salidas de ejemplo son ilustrativas**
>
> Las extracciones exactas de abajo son las que produce una corrida típica; pueden cambiar
> según la versión del core y el `seed`. Lo que nunca cambia es la **estructura** que
> garantiza `<distinct>`: dos hijos de un grupo jamás son iguales dentro de una fila.

![](../../img/guides/distinct-uniq.svg)

*Con qué frecuencia salió cada combinación de dos campos. En horizontal: el primer campo; en vertical: el segundo.*

- **A** — con distinct, sobre 60 filas: la diagonal queda vacía, porque una fila nunca puede repetir un valor entre sus campos
- **B** — con uniq, sobre 6 filas: ninguna celda pasa de 1, porque una combinación nunca puede repetirse entre filas — las celdas vacías son combinaciones a las que esta ejecución simplemente no llegó

## El problema: dos campos colisionan

Tome un primer nombre y un segundo nombre de la **misma** lista. Los dos campos
[`<gen>`](../generators/overview.md#top) corren de forma independiente, así que tarde o
temprano alguna fila saca la misma palabra dos veces. Aquí ambos campos usan una lista
corta de cuatro nombres, así que las colisiones salen a la luz de inmediato:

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

## La solución: envolver los campos

Envuelva ambos campos en `<distinct>`. Todo lo demás queda igual: los mismos
generadores, la misma lista, incluso el mismo `seed`:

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

**La ganancia.** Ahora ninguna fila lleva dos veces el mismo nombre. La fila 4 cambió su segundo `Antonio` por el
`José` de la fila 5, y la fila 7 cambió su segundo `Juan` por el `Manuel` de la fila 8. Las demás
filas quedan **idénticas byte por byte**. Un intercambio no crea valores nuevos, así que en la
segunda columna cada nombre aparece exactamente las mismas veces que antes.

## Dos niveles

`<distinct>` funciona en dos lugares, con **la misma regla en ambos**: los hijos
directos de `<distinct>` producen valores distintos en cada fila. Lo que cambia es qué
cuenta como «hijo».

### 1. Dentro de una `<sequence>` — envuelve campos `<gen>`

Aquí `<distinct>` va dentro de una
[`<sequence>`](../core-concepts/sequences.md#top) y envuelve los campos `<gen name="…">`.
Se lee como «First ≠ Middle»: `José Manuel` se permite, `José José` no.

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

`tdcv2 person.tdc (6 rows) — First Middle`

```
Hilario Ignacio
Ismael Enrique
Sixto Eusebio
Elías Epifanio
Policarpo Hermenegildo
Saúl Orlando
```

**Por qué aquí:** ambos campos sacan del mismo conjunto de nombres de
[`template`](../generators/template.md#top) y, aun así, los dos valores de cada fila
siempre difieren. Este es el caso de todos los días — dos atributos de una misma entidad
que comparten fuente pero no deben coincidir. Un valor sí puede repetirse _hacia abajo_ en una
columna: `<distinct>` mira a lo ancho de una fila, nunca a lo largo del dataset.

### 2. Dentro de `<env>` — envuelve bloques `<sequence>` completos

En el nivel superior, `<distinct>` va dentro de
[`<env>`](../core-concepts/configuration.md#top) y envuelve bloques `<sequence>` enteros.
El ejemplo clásico es «país de nacimiento» contra «país de residencia»: dos extracciones
independientes de la misma lista de países coinciden de vez en cuando dentro de una
fila.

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

**Por qué aquí:** los dos valores viven ahora en secuencias separadas, así que ninguna
secuencia por sí sola puede compararlos — el grupo tiene que subir un nivel, hasta
`<env>`. El país de nacimiento y el país de residencia de una misma fila nunca coinciden.

## Cómo funciona

Los miembros que toman sus valores de una lista **se reparten juntos**: una lista `text`, un
[pack](../data-packs/overview.md#top), un archivo, los casos de un [`<mix>`](../constructs/mix.md#top).
Cuando a una fila le tocaría dos veces el mismo texto, cambia un valor con una fila cercana. Un
intercambio solo mueve valores, así que cada [`percent`](../generators/text.md#top) sigue siendo exacto en
cada miembro, y también los pesos de un pack:

```xml
<sequence name="Case">
    <distinct>
        <gen name="A" type="text" value="Fiebre,Tos,Dolor de cabeza" percent="50,30,20"/>
        <gen name="B" type="text" value="Fiebre,Tos,Dolor de cabeza" percent="50,30,20"/>
    </distinct>
</sequence>
```

En 1000 filas cada columna tiene 500 veces `Fiebre`, 300 veces `Tos` y 200 veces `Dolor de cabeza`, y
ninguna fila repite una de ellas.

Un miembro sin cuotas, como un número, una fecha o un patrón, **se vuelve a extraer** hasta que
difiere. Junto a una lista, es él quien cede. Un miembro que solo puede dar un valor, como una rama de
[`<switch>`](../constructs/switch.md#top) con texto simple, lo conserva, y ceden los demás. No hace falta
pensar en qué orden escribir los miembros. Si en un mismo `<case>` hay una lista junto a un número,
solo se vuelve a extraer el número. En un patrón con una
[elección ponderada](../generators/advanced-regex.md#la-elección-ponderada), como
`(?%{70:RU;30:US})-[0-9]`, el país se queda y solo se vuelve a extraer el dígito. Lo mismo
hace un [paquete de datos](../data-packs/writing-your-own.md#top) que guarda cuotas en su interior: las
partes con cuota se quedan, y los números, las fechas y los patrones de al lado se vuelven a extraer.

Lo mismo vale para un miembro que está solo en algunas filas:

```xml
<sequence name="Sex"><gen type="text" value="F,M" percent="60,40"/></sequence>
<distinct>
    <switch name="Known" on="Sex">
        <case is="F"><data>Anemia</data></case>
        <default><data>Gota</data></default>
    </switch>
    <sequence name="Suspected">
        <gen type="text" value="Anemia,Gota,Asma" percent="20,30,50"/>
    </sequence>
</distinct>
```

En 1000 filas, `Known` es `Anemia` en las 600 filas de `F` y `Gota` en las otras 400. `Suspected` sigue
teniendo 200 veces `Anemia`, 300 veces `Gota` y 500 veces `Asma`: cada `Anemia` está en una fila de `M`,
y cada `Gota` en una fila de `F`.

La salida para un `seed` dado no cambia. Es la misma en el motor en memoria y en streaming — vea
[Salidas grandes](large-outputs.md#top).

## Detalles y trampas

Cada uno de estos puntos es una regla que conviene tener presente:

### Se comparan los valores, no las fuentes

`<distinct>` mira la **cadena** producida, no de dónde vino. Si dos campos leen de
archivos distintos pero resulta que emiten la misma palabra, sigue contando como
colisión, y el grupo los separa.

### Los grupos son independientes

Puede tener varios bloques `<distinct>` y no se estorban entre sí. Un grupo para el
primer y segundo nombre y otro grupo aparte para, digamos, dos números de teléfono
imponen cada uno su propia regla, sin interferencias.

```xml
<sequence name="Person">
    <distinct>
        <gen name="First"  type="template" value="person.male.firstName"/>
        <gen name="Middle" type="template" value="person.male.firstName"/>
    </distinct>
    <distinct>
        <gen name="HomePhone" type="regex" value="\+52 \([0-9]{3}\) [0-9]{3}-[0-9]{4}"/>
        <gen name="CellPhone" type="regex" value="\+52 \([0-9]{3}\) [0-9]{3}-[0-9]{4}"/>
    </distinct>
</sequence>
```

**Por qué:** cada grupo delimita su propia restricción. El primer y el segundo nombre
nunca pueden ser iguales entre sí; el teléfono de casa y el celular tampoco; pero un
nombre queda libre de coincidir con una serie de dígitos que se renderice igual — los
dos grupos no se ven el uno al otro.

### Los campos fuera de `<distinct>` no conservan restricción

Solo los hijos directos de un grupo `<distinct>` quedan restringidos. Cualquier campo
que se deje afuera se genera con normalidad y puede repetir libremente un valor que haya
producido un campo del grupo.

### Cuando una cuota no se puede conservar

En dos configuraciones una cuota se mueve. Los valores siguen siendo distintos en cada fila, y [`check`](../reference/errors.md#top) avisa con `TDC345`:

- **Un texto sin sitio.** Una fila solo puede llevar un texto una vez, así que las cuotas de un mismo
  texto pueden sumar como máximo 100% entre todos los miembros. Pida `Fiebre` en el 60% de las filas en
  un miembro y en el 50% en otro, y una fila de cada diez tendrá que romper una cuota. El miembro escrito
  primero conserva la suya, y el otro se vuelve a extraer en esas filas. Las filas de una rama tienen el
  mismo límite: en el ejemplo de arriba, `Suspected` puede llevar `Anemia` en el 40% de las filas como
  máximo, porque `Known` la imprime en el otro 60%.
- **Filas que solo se conocen durante la ejecución.** Las filas de un
  [`parent=`](hierarchical-dependencies.md#top), un `if=` o un `<switch>` se conocen de antemano cuando
  siguen los valores de una lista, como `Sex` arriba. Cuando siguen un número, una fecha o un patrón,
  como en `if="Age > 60"`, no se conocen, y ese miembro se reparte aparte de los que están en otras filas.
  Donde los dos coinciden, uno se vuelve a extraer y su cuota se mueve. Dé a los dos el mismo `parent=` o
  `if=` y se reparten juntos.

### Con muy pocos valores falla de forma limpia

Si una lista tiene menos valores distintos que la cantidad de campos que deben diferir
—digamos, una sola palabra para dos campos—, la restricción es imposible de satisfacer.
En vez de quedarse en un ciclo infinito, TDC se rinde tras 1000 intentos en una fila y lo
dice. A diferencia de `uniq`, que comprueba la viabilidad antes de generar, este falla
durante la corrida — rápido, pero no antes de que empiece:

`tdcv2 person.tdc`

```
tdcv2: stream mode: <distinct> in sequence "Person": could not find a value
for field "B" different from the others after 1000 attempts — its source
likely has too few distinct values.
```

**Por qué:** una petición imposible debe fallar de forma ruidosa, no colgarse. Lo que
cambia frente a [`uniq`](../constructs/unique-values.md#top) es el momento: `uniq` prueba la
viabilidad de toda la columna antes de generar, mientras que `<distinct>` se entera en la
primera fila que no puede satisfacer.

### En el nivel `<env>`, los grupos aceptan solo secuencias de un valor

Un `<distinct>` dentro de `<env>` puede envolver únicamente secuencias de **un solo
valor** — un [`<gen>`](../generators/overview.md#top) simple, con o sin texto `<data>` alrededor,
un `<mix>` o un `<switch>`. Una
secuencia compuesta (de varios campos) no tiene un valor único que comparar, así que
ponerla en el grupo se rechaza con el error `TDC129`:

`tdcv2 migration.tdc`

```
error[TDC129]: <sequence name="Person"> inside a config-level <distinct> must produce a single value
note: A <distinct> around sequences uses one value per sequence. Use a simple
<gen> or a <switch> sequence, not a compound (multi-field) one.
```

**Por qué:** la regla horizontal necesita un valor por hijo para poder comparar. Dentro
de una secuencia, envuelva directamente los campos `<gen>` (la forma de nivel 1 de
arriba); en el nivel `<env>`, mantenga cada secuencia agrupada en un solo valor.

### Dos referencias a un mismo `<pool>` — comparadas por REGISTRO, no por valor

Una secuencia con `<gen type="pool">` es la excepción, y es justo el caso para el que más
se escribe el grupo: dos personas sacadas del mismo pool que no deben ser la misma.

Una referencia guarda un miembro entero, así que no hay valor que comparar — el grupo
compara **qué miembro tomó la fila**. Ponga las referencias en el grupo y ninguna fila
entrega el mismo registro a dos de ellas:

```xml
<pool name="Doctors" count="6">
  <sequence name="name" uniq="true"><gen type="text" value="Adams,Brooks,Chase,Dunn,Ellis,Frost"/></sequence>
</pool>
<distinct>
  <sequence name="Duty"><gen type="pool" value="Doctors"/></sequence>
  <sequence name="Seen"><gen type="pool" value="Doctors"/></sequence>
</distinct>
```

`tdcv2 clinic.tdc (6 filas, seed=clinic)`

```
on duty: Chase | seen by: Frost
on duty: Adams | seen by: Ellis
on duty: Adams | seen by: Chase
on duty: Brooks | seen by: Adams
on duty: Frost | seen by: Ellis
on duty: Dunn | seen by: Ellis
```

La comparación es por identidad, no por apellido: dos miembros que coincidieran en algún
campo seguirían siendo dos registros distintos, y el grupo los separa por eso.

Se combina con `filter=`. El filtro decide qué miembros puede tener esta fila; el grupo
reparte a cada referencia uno distinto de ésos. Ambas promesas se cumplen a la vez. Un
filtro también puede leer otra referencia del mismo grupo, si está declarada más arriba:
`filter="dept == Lead.dept"` da a la fila una segunda persona del departamento de la primera.

Tres formas se rechazan con `TDC302`, porque ninguna puede significar nada:

- una referencia junto a una secuencia corriente — una guarda un registro y la otra una
  cadena, y no hay campo sobre el que comparar;
- referencias a pools **distintos** — un médico nunca es el mismo registro que una sala,
  así que el grupo se cumpliría sin hacer nada;
- más referencias que miembros tiene el pool — no existe tal disposición.

`<uniq>` en el nivel `<env>` trabaja con referencias del mismo modo, un eje más allá:
no hay dos **filas** con la misma combinación de miembros. Una fila que repite otra anterior
recibe otros miembros, siempre de los que acepta su propio `filter=`. Un pool de 6 ofrece 36
pares ordenados: 36 filas los reciben todos y una ejecución de 37 se rechaza. Con filtros hay
menos pares, y el mensaje dice para cuántas filas alcanzan.

Para encontrar una repetición, `<uniq>` compara cada fila con todas las demás. Por eso esta
forma corre en el motor en memoria, igual que un total acumulado; `<distinct>` se resuelve por
fila y fluye sin problema.

## `<distinct>` frente a `uniq`, de un vistazo

| Mecanismo    | Eje        | Alcance         | Significado                                              |
| :----------- | :--------- | :-------------- | :------------------------------------------------------- |
| `<distinct>` | horizontal | una fila        | los campos **no son iguales entre sí** dentro de la fila |
| `uniq`       | vertical   | todas las filas | la **combinación de campos** nunca se repite             |

Resuelven problemas distintos, y una misma configuración puede usar ambas — sobre
campos **distintos**. Sobre los mismos campos `check` lo rechaza con `TDC267`: `uniq`
reordena las columnas terminadas sin saber qué pares descartó la reparación, así que la
deshace. Para la regla vertical, vea [Valores únicos](../constructs/unique-values.md#top).

## Puede contener

| Etiqueta                                       | Dónde                  | Qué contiene                 |
| :--------------------------------------------- | :--------------------- | :--------------------------- |
| [`<gen/>`](../generators/overview.md#top)         | dentro de `<sequence>` | Campos que deben diferir     |
| [`<sequence>`](../core-concepts/sequences.md#top) | dentro de `<env>`      | Secuencias que deben diferir |
| [`<mix>`](../constructs/mix.md#top)               | dentro de `<env>`      | Un mix con nombre que debe diferir del resto |
| [`<switch>`](../constructs/switch.md#top)         | dentro de `<env>`      | Un switch con nombre que debe diferir del resto |

## Véase también

- **[Valores únicos](../constructs/unique-values.md#top)** — `uniq`, la gemela vertical: filas completas
  que nunca se repiten en el dataset.
- **[Secuencias](../core-concepts/sequences.md#top)** — las secuencias compuestas y los
  campos, las estructuras sobre las que opera `<distinct>`.
- **[Determinismo y proporciones](../core-concepts/determinism.md#top)** — por qué un
  `seed` fijo reproduce la misma salida y qué significa una cuota exacta.

---

← Anterior: [Datos coherentes y relacionales](./coherent-data.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Leer archivos y CSV](./files-and-csv.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/distinct)**
