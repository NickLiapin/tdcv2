<a name="top"></a>

[English](../../core-concepts/sequences.md#top) · [Русский](../../ru/core-concepts/sequences.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/core-concepts/sequences)**

← Anterior: [Estructura de la configuración](./configuration.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Salida y formato](./output-formatting.md#top) →

---

# Secuencias

Un `<sequence>` declara una columna nombrada de valores, con una longitud de `count`.
Piénselo como una columna terminada que existe antes de que empiece el renderizado: el
[generador](../generators/overview.md#top) llena todas las filas, y en cada fila de salida
se toma un valor por su nombre, ya sea con [interpolación](output-formatting.md#top)
`${{Name}}` o dentro de una condición `if`.

Ese es el modelo **lógico**, y todo lo de esta página se deduce de él. Si la columna
realmente vive en memoria es otra pregunta que el motor responde por usted: el motor por
omisión calcula cada valor a partir de su número de fila mientras la fila pasa, y nunca
guarda la columna, mientras que `mode="memory"` sí construye el arreglo. Los valores son los
mismos en ambos casos, salvo las combinaciones que `uniq` mantiene únicas — vea
[Determinismo y proporciones](determinism.md#seed--aleatoriedad-reproducible).

Las secuencias viven en `<env>`, junto a `count` y `seed`. El diseño de una fila (en
`<block>`) nunca genera valores por sí mismo: solo lee las columnas que sus secuencias ya
produjeron.

Las salidas de ejemplo de abajo son **ilustrativas**: muestran la forma del resultado y
pueden variar entre versiones del núcleo.

![](../../img/concepts/sequences.svg)

*Seis filas de una ejecución real. Cada secuencia llena su propia columna; una fila es lo que se obtiene al leerlas de forma transversal.*

- **A** — una secuencia — una columna, que se llena de manera independiente
- **B** — una segunda secuencia, que no sabe nada de la primera
- **C** — una tercera
- **D** — una fila: la misma posición tomada de cada columna y ensamblada en una línea de salida

## Atributos

| Atributo  | Obligatorio | Qué hace                                                                     |
| :-------- | :---------- | :--------------------------------------------------------------------------- |
| `name`    | **sí**      | El nombre de la secuencia — con él se la referencia, p. ej. `${{City}}`      |
| `parent`  | no          | Restringe esta secuencia a un subconjunto de filas. Sintaxis: `Parent.Value` |
| `comment` | no          | Una nota de texto libre; el motor la ignora                                  |

Una secuencia necesita al menos un hijo [`<gen>`](../generators/overview.md#top), que produce los
valores reales, o un [`<compute>`](../compute/overview.md#top), que los calcula.

## Una secuencia simple

**Se usa cuando** hace falta una sola columna que se pueda referenciar por nombre desde
cualquier parte del diseño. Se declara una vez en `<env>` y se lee con `${{City}}`:

```xml
<tdc>
    <env count="5" seed="demo">
        <sequence name="City">
            <gen type="text" value="Guadalajara,Monterrey,Puebla"/>
        </sequence>
    </env>
    <block>
        <line><data>${{City}}</data></line>
    </block>
</tdc>
```

`tdcv2 city.tdc (count=5, seed=demo)`

```
Monterrey
Guadalajara
Monterrey
Monterrey
Monterrey
```

Por omisión los valores se eligen **al azar** de la lista, y el
[`seed`](determinism.md#top) fija exactamente cuáles le tocan. ¿Quiere el orden estricto de
la lista? Agregue `order="sequential"` — vea
[Máscaras y mayúsculas](../guides/masks-and-case.md#top).

Una secuencia «simple» se define por tener **exactamente un `<gen>` sin nombre**. El
acceso es `${{NombreDeLaSecuencia}}`.

### Con proporciones

La misma forma de una sola columna cubre también las selecciones ponderadas. Dele al
generador [`text`](../generators/text.md#top) una lista `percent` y los valores salen en
proporciones exactas:

```xml
<sequence name="Gender">
    <gen type="text" value="Hombre,Mujer" percent="60,40"/>
</sequence>
```

Con `count=100` esto produce exactamente 60 `Hombre` y 40 `Mujer`: `percent` es un
reparto exacto, aquí ya en cada 10 filas, no una probabilidad por fila. Vea
[Determinismo y proporciones](determinism.md#top) para saber cómo se hace valer `percent`.

`tdcv2 gender.tdc (count=100)`

```
Hombre   60
Mujer    40
```

## Una secuencia compuesta por valor

**Úsela cuando** un valor se arma a partir de varios: un nombre completo a partir del
nombre, un espacio y el apellido. Deje los `<gen>` **sin nombre** y ponga el texto literal
entre ellos:

```xml
<sequence name="FullName">
    <gen type="template" value="person.male.firstName"/>
    <data> </data>
    <gen type="template" value="person.lastName"/>
</sequence>
```

`tdcv2 people.tdc`

```
Robert Williams
James Johnson
John Smith
```

`${{FullName}}` es un solo valor, así que entra tal cual en un registro, en una columna
CSV o en una de Parquet: no hay nada que unir en la salida.

El texto de un `<data>` así se toma tal como está escrito, llaves incluidas: `${{…}}` se
rellena solo en el `<data>` de una `<line>` o de un `<case>`. `check` avisa cuando encuentra
uno aquí (`TDC326`). Para construir un valor a partir de otra columna — un correo a partir de
un nombre — use una secuencia con [`<compute>`](../compute/overview.md#top), o escriba las partes
una junto a otra en la línea: `<data>${{FirstName}}.${{N}}@mail.com</data>`.

Los `<gen>` con y sin nombre conviven en un mismo cuerpo. Los que no llevan nombre
construyen el valor propio de la secuencia; el que sí lo lleva es un campo aparte, se
lee como `${{Name.Field}}` y no entra en la concatenación. Con el texto pasa igual: si todos
los `<gen>` tienen nombre y al lado hay un `<data>-</data>`, ese texto es el valor de la
secuencia; un `<data></data>` vacío no añade nada.

## Una secuencia compuesta

**Se usa cuando** una «entidad» tiene varios campos relacionados —nombre, apellido,
edad— que van juntos. Agrúpelos en una sola secuencia en vez de tres separadas, y dele a
**cada** `<gen>` un `name`:

```xml
<sequence name="Person">
    <gen name="FirstName" type="template" value="person.male.firstName"/>
    <gen name="LastName"  type="template" value="person.lastName"/>
    <gen name="Age"       type="number"   value="18..60"/>
</sequence>
```

A los campos se llega con un punto:

```xml
<line><data>${{Person.FirstName}} ${{Person.LastName}}, edad ${{Person.Age}}</data></line>
```

`tdcv2 people.tdc (count=3, seed=demo, local=es)`

```
Leandro Zambrano, edad 39
Leandro Juárez, edad 35
Rodolfo Miranda, edad 26
```

### Un campo constante

Un `<data>` con `name` es un **campo constante**: el mismo texto en todos los registros:

```xml
<sequence name="Row">
    <gen name="id"     type="increment" value="1"/>
    <data name="source">import-2026</data>
</sequence>
```

`${{Row.source}}` vale `import-2026` en todos los registros. Un campo constante puede estar en
cualquier secuencia, también en una con [ramas `if=`](#una-secuencia-condicional). Su nombre se
lee sin los espacios de alrededor, y `<data name="note"/>` es un campo constante con texto vacío.

> [!TIP]
> **Por qué no `<gen type="text" value="import-2026"/>`**
>
> Con este texto los dos dan la misma columna, y ninguno mueve otra. La diferencia es que `value=`
> es una **lista**: `value="Paris, France"` son dos valores, y a cada registro le toca uno de ellos.
> Un `<data>` toma su texto tal como está escrito, comas y espacios incluidos.

### Reglas de las compuestas

- Un `<gen>` con `name` es un **campo**; sin nombre forma parte del valor propio de la
  secuencia (ver [secuencia compuesta por valor](#una-secuencia-compuesta-por-valor)
  arriba). Un cuerpo con todos los `<gen>` nombrados y sin texto al lado es una compuesta
  por campos y no tiene valor propio.
- Los nombres de campo deben ser **únicos** dentro de la secuencia (error `TDC111` si hay
  un duplicado).
- Todos los campos comparten el **mismo filtro
  [`parent`](../guides/hierarchical-dependencies.md#top)**. Si hay un padre definido, cada
  campo se llena solo en las filas que coinciden y queda vacío en el resto.
- Referenciar una secuencia compuesta **sin** un campo —`${{Person}}`— deja el texto en la
  salida **tal cual**. Ese marcador intacto es la pista de que en realidad quería
  `${{Person.FieldName}}`.

### Campos en condiciones `if`

El acceso con punto también funciona dentro de las condiciones, no solo en `${{...}}`:

```xml
<line if="Person.Age >= 18"><data>adulto</data></line>
<line if="Person.Age < 18"><data>menor</data></line>
```

## Una secuencia condicional

**Se usa cuando** el valor de una columna depende de otra columna. Se enumeran varias
ramas `<gen if="…">`; gana la **primera** rama cuya condición sea verdadera. Un `<gen>`
**sin nombre** (sin `if`) actúa como el «si no»:

```xml
<sequence name="Age">
    <gen type="number" value="0..90"/>
</sequence>

<sequence name="AgeGroup">
    <gen if="Age < 18" type="text" value="Menor"/>
    <gen if="Age < 65" type="text" value="Adulto"/>
    <gen               type="text" value="Mayor"/>
</sequence>
```

Como las ramas se prueban de arriba hacia abajo, `Age < 65` solo llega a ver filas que ya
fallaron `Age < 18`, así que en la práctica significa «18–64». El acceso es por el nombre
de la secuencia, `${{AgeGroup}}`:

`tdcv2 agegroup.tdc`

```
14  Menor
42  Adulto
71  Mayor
9   Menor
58  Adulto
```

Una secuencia condicional sigue siendo una sola columna: se lee como `${{AgeGroup}}`,
igual que una simple. Las varias etiquetas `<gen>` solo deciden _qué_ valor llena cada
fila.

Así que nada junto a las ramas entra en el valor: un `<data>` sin nombre no pertenecería a
ninguna, y `check` lo rechaza (`TDC327`). El texto alrededor del valor elegido va en la línea que
lo imprime, `<data>Grupo: ${{AgeGroup}}</data>`; el texto que cambia según la rama es un `<case>`
de [`<mix>`](../constructs/mix.md#top) o de [`<switch>`](../constructs/switch.md#top).

Un `<data>` con nombre es aquí, como en cualquier secuencia, un [campo
constante](#un-campo-constante). No forma parte del valor y mantiene su texto en cada fila, sea
cual sea la rama que se cumplió:

```xml
<sequence name="AgeGroup">
    <data name="scheme">who-2024</data>
    <gen if="Age < 18" type="text" value="Menor"/>
    <gen               type="text" value="Adulto"/>
</sequence>
```

`${{AgeGroup}}` es `Menor` o `Adulto`; `${{AgeGroup.scheme}}` es `who-2024` en cada fila.

[`parent=`](#secuencias-dependientes-parent) funciona aquí como en cualquier secuencia: en una
fila fuera de las filas del padre no se cumple ninguna rama, tampoco la de respaldo, y el valor
y sus campos constantes quedan vacíos.

**Una proporción dentro de una rama** se cuenta sobre las filas que toma esa rama, no sobre
todo el archivo. Aquí exactamente uno de cada cinco registros masculinos recibe `SPECIAL`:

```xml
<sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>

<sequence name="Tag">
    <gen if="Gender.Male" type="text" value="SPECIAL,ordinary" percent="20,80"/>
    <gen                  type="text" value="other"/>
</sequence>
```

En 200 filas:

```text
 20  Male SPECIAL
 80  Male ordinary
100  Female other
```

Una elección ponderada `(?%{…})` de `advanced_regex` dentro de una rama se cuenta igual.

La condición de la rama puede ser un valor de una lista, `Age > 60`, dos columnas a la vez o
ninguna: la proporción se cuenta sobre las filas que toma la rama, con las mismas reglas que en
un archivo entero, y la ejecución va
en flujo.

Un `<gen>` junto a ramas `if=` no lleva `name=` (`TDC015`): la secuencia tiene un solo valor, el
de la rama que se cumplió, no un campo por rama.

## Secuencias dependientes (`parent`)

Una secuencia puede depender de otra con `parent="Parent.Value"`. La hija se calcula
**solo** en las filas donde el padre coincide, y cualquier porcentaje dentro de ella se
mide contra ese subconjunto, no contra el `count` completo. Este es el corazón del modelo
jerárquico de TDC:

```xml
<sequence name="Gender">
    <gen type="text" value="Hombre,Mujer" percent="50,50"/>
</sequence>

<sequence name="MaleName" parent="Gender.Hombre">
    <gen type="template" value="person.male.firstName"/>
</sequence>

<sequence name="FemaleName" parent="Gender.Mujer">
    <gen type="template" value="person.female.firstName"/>
</sequence>
```

`MaleName` se materializa solo en las filas donde `Gender == Hombre`; en las demás queda
vacía. El tratamiento completo —porcentajes anidados, varios niveles— está en
**[Dependencias jerárquicas](../guides/hierarchical-dependencies.md#top)**.

### Una secuencia compuesta con `parent`

Lo compuesto y `parent` se combinan directamente. Aquí cada género obtiene su propia
entidad agrupada, y el subconjunto masculino lleva un campo `Rank` adicional:

```xml
<sequence name="Gender">
    <gen type="text" value="Hombre,Mujer" percent="50,50"/>
</sequence>

<sequence name="Male" parent="Gender.Hombre">
    <gen name="FirstName" type="template" value="person.male.firstName"/>
    <gen name="LastName"  type="template" value="person.lastName"/>
    <gen name="Rank"      type="text"     value="Soldado,Capitán" percent="70,30"/>
</sequence>

<sequence name="Female" parent="Gender.Mujer">
    <gen name="FirstName" type="template" value="person.female.firstName"/>
    <gen name="LastName"  type="template" value="person.lastName"/>
</sequence>

<block>
    <line if="Gender == Hombre"><data>H: ${{Male.FirstName}} ${{Male.LastName}} (${{Male.Rank}})</data></line>
    <line if="Gender == Mujer"><data>M: ${{Female.FirstName}} ${{Female.LastName}}</data></line>
</block>
```

`tdcv2 ranks.tdc (count=6, seed=demo, local=es)`

```
H: Isaac Valbuena (Soldado)
H: Gabriel Zavala (Capitán)
H: Hermenegildo Bejarano (Soldado)
M: Francisca Zorrilla
M: Sonsoles Ibarra
H: Sebastián Muñiz (Soldado)
```

Lo que esto garantiza:

- Los tres campos `Male.*` se materializan **solo** en las filas masculinas; en las
  femeninas quedan vacíos (y viceversa).
- `Male.Rank` se reparte `70% Soldado, 30% Capitán` **dentro del subconjunto masculino**:
  los porcentajes se cuentan contra el número de hombres, no contra el `count` total. El
  reparto es exacto en cada 10 hombres; los cuatro hombres de arriba son una parte de esa
  decena, y con `count="200"` los 100 hombres tienen exactamente 70 `Soldado` y 30 `Capitán`.

## Determinismo y orden de los campos

El valor de un campo sale de la [semilla](determinism.md#top), del nombre del campo y del número de
fila. Su lugar entre los demás campos no interviene, así que **intercambiar dos etiquetas
`<gen name="…">`, o agregar una más, deja los valores como estaban**:

```xml
<!-- Estos dos producen LOS MISMOS valores con el mismo seed -->
<sequence name="Person">
    <gen name="FirstName" type="template" value="person.male.firstName"/>
    <gen name="Age"       type="number"   value="18..60"/>
</sequence>

<sequence name="Person">
    <gen name="Age"       type="number"   value="18..60"/>
    <gen name="FirstName" type="template" value="person.male.firstName"/>
</sequence>
```

**El nombre sí interviene.** Cambie el nombre de un campo o de la secuencia y cambian sus valores.
El orden importa en dos lugares: entre los `<gen>` **sin nombre** de
[una secuencia compuesta por valor](#una-secuencia-compuesta-por-valor), que se distinguen por su
posición, y dentro de [`<distinct>`](../constructs/unique-values.md#top), donde el campo posterior es
el que se vuelve a sortear cuando dos salen iguales. Hay más sobre lo que la semilla sí garantiza y
lo que no en [Determinismo y proporciones](determinism.md#top).

## Fuentes de valores relacionadas

Otras dos fuentes nombradas viven junto a `<sequence>` en `<env>` y también se leen con
`${{Name}}`:

- **[`<mix>`](../constructs/mix.md#top)** — una distribución por porcentaje exacto, donde
  cada rama puede ser un compuesto completo de literales y generadores (no solo un valor
  suelto).
- **[`<switch>`](../constructs/switch.md#top)** — una tabla de búsqueda determinista de
  clave → valor.

Cuando solo necesita una columna de valores aleatorios o ponderados, la herramienta es
`<sequence>`.

## Siguiente

- **[Generadores](../generators/overview.md#top)** — el `<gen>` que produce los valores de
  una secuencia.
- **[Determinismo y proporciones](determinism.md#top)** — cómo encajan `seed`, `count` y
  `percent`.
- **[Dependencias jerárquicas](../guides/hierarchical-dependencies.md#top)** — el modelo
  completo de `parent`.

---

← Anterior: [Estructura de la configuración](./configuration.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Salida y formato](./output-formatting.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/core-concepts/sequences)**
