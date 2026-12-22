<a name="top"></a>

[English](../../pools/overview.md#top) · [Русский](../../ru/pools/overview.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/pools/overview)**

← Anterior: [Formula (fórmula)](../generators/formula.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Acotar con filter](./filter.md#top) →

---

# Pools — una fila que se refiere a un registro entero

Un [generador](../generators/overview.md#top) produce un valor. Una
[secuencia](../core-concepts/sequences.md#top) es una columna de esos valores. Eso cubre casi
todo lo que una configuración necesita — y luego choca con un muro.

Dos mil pacientes son atendidos por treinta médicos. Cada fila de paciente necesita el
nombre, el apellido y el consultorio del médico. Tres secuencias en paralelo dan tres
sorteos independientes, así que una fila acaba con el nombre de un médico junto al
consultorio de otro. Los datos parecen plausibles y son un disparate:
`Dr. John Williams, room 118`, donde ese médico no existe.

La idea que falta es que **un médico no es un valor, es un registro** — y treinta de ellos
existen antes de que exista el primer paciente. `<pool>` es esa tabla.

```xml
<tdc>
  <env count="8" seed="clinic" local="en">
    <pool name="Doctors" count="4">
      <sequence name="firstName"><gen type="template" value="person.male.firstName"/></sequence>
      <sequence name="lastName"><gen type="template" value="person.lastName"/></sequence>
      <sequence name="room"><gen type="number" value="100..199"/></sequence>
    </pool>

    <sequence name="Patient"><gen type="template" value="person.female.firstName"/></sequence>
    <sequence name="Seen"><gen type="pool" value="Doctors"/></sequence>
  </env>
  <block>
    <line><data>${{Patient}} -> Dr. ${{Seen.firstName}} ${{Seen.lastName}}, room ${{Seen.room}}</data></line>
  </block>
</tdc>
```

`tdcv2 clinic.tdc`

```
Blanca -> Dr. Travis Stewart, room 100
Alison -> Dr. Thomas Lin, room 186
Lora -> Dr. Abraham Mitchell, room 148
Phyllis -> Dr. Wesley Henderson, room 154
Hannah -> Dr. Thomas Lin, room 186
Linda -> Dr. Thomas Lin, room 186
Helene -> Dr. Wesley Henderson, room 154
Cynthia -> Dr. Travis Stewart, room 100
```

> [!NOTE]
> **La salida es ilustrativa**
>
> Los valores vienen de un `seed` fijo, así que son reproducibles, pero las cadenas exactas
> pueden cambiar entre versiones del núcleo. Tómalos como ejemplo de _forma_, no como
> garantía.

Cuatro médicos atienden a ocho pacientes, y los tres campos de cada médico se mantienen
juntos. Thomas Lin está en el consultorio 186 en todas las filas con ese médico, porque la
fila eligió a **Lin** — no «un nombre, un apellido y un consultorio».

![](../../img/constructs/pool-member.svg)

*Cuatro miembros, ocho filas. Cada fila toma una línea entera de la tabla.*

- **A** — el pool: cuatro miembros, construidos una vez antes de la ejecución
- **B** — las filas generadas
- **C** — una elección por fila — las dos celdas de una fila vienen siempre del mismo miembro

## Pasan dos cosas, en este orden

1. **Se construye el pool.** Antes de que exista ninguna fila, TDC materializa `count`
   miembros. Esto ocurre una vez, tanto si la ejecución tiene 8 filas como 8 mil millones.
2. **Cada fila toma un miembro.** Un `<gen type="pool">` le da a su secuencia un miembro
   entero por fila, y publica todos sus campos bajo `Ref.campo`.

Todo lo demás en esta página se sigue de esas dos frases.

## De un vistazo

`<pool>` vive **directamente en [`<env>`](../core-concepts/configuration.md#top)**, junto a
`<sequence>`. Una fila lo lee a través de una secuencia que sortea de él. La tabla entera también
se puede imprimir, con
[`<line each="Doctors">`](../constructs/relational-tables.md#un-pool-entero-registro-a-registro).

| En `<pool>` | Obligatorio | Qué hace                                               |
| :---------- | :---------- | :----------------------------------------------------- |
| `name`      | sí          | El nombre que un `<gen type="pool">` indica en `value` |
| `count`     | sí          | Cuántos miembros tiene la tabla                        |
| `per`       | no          | Construye la tabla de nuevo para [cada fila](per-row.md#top) (`per="row"`) o para [un grupo de filas](per-group.md#top) (`per="Day"`) |
| `renew`     | no          | Una condición: cada fila donde se cumple empieza [una tabla nueva](per-group.md#una-tabla-nueva-cuando-pasa-algo-renew) |
| `comment`   | no          | Nota libre                                             |

| En `<gen type="pool">` | Obligatorio | Qué hace                                                                       |
| :--------------------- | :---------- | :----------------------------------------------------------------------------- |
| `value`                | sí          | De qué pool sortear                                                            |
| `filter`               | no          | De qué miembros puede sortear esta fila — [Acotar](filter.md#top)                 |
| `parent`               | no          | Dejar algunas filas sin miembro — [Acotar](filter.md#filter-no-es-if-y-if-no-está-disponible-aquí) |

## Un pool es un `<env>` en miniatura

Esta es la decisión de diseño que conviene conocer, porque responde la mayoría de las
preguntas antes de hacerlas. El cuerpo de un pool se construye con la misma maquinaria que
el `<env>` de una configuración, con el **número de miembros** en lugar del de filas.

Así que todo lo que ya sabe sigue aplicando dentro de un pool:

| Dentro de un pool                                           | Significa                                                        |
| :---------------------------------------------------------- | :--------------------------------------------------------------- |
| `<sequence>`                                                | un campo de cada miembro                                         |
| [`<mix>`](../constructs/mix.md#top)                            | un campo repartido por `percent` exacto — entre los MIEMBROS     |
| [`<switch>`](../constructs/switch.md#top)                      | un campo derivado de otro campo del mismo miembro                |
| [`<uniq>`](../constructs/unique-values.md#top) · `uniq="true"` | miembros que deben diferir entre sí                              |
| `<distinct>`                                                | dos campos de un miembro que deben diferir                       |
| `if=`                                                       | un campo que solo tienen algunos miembros                        |
| `parent=`                                                   | un campo construido sobre los miembros que otro campo seleccionó |
| `<compute>`                                                 | un campo calculado a partir de los otros campos del miembro      |

Lo que un pool **no** puede contener es salida: ni `<block>` ni etiquetas de formato. Un
pool es una tabla que otras columnas leen, no algo que se escriba en un archivo. Tampoco
puede contener otro `<pool>`: los pools siguen siendo tablas planas, y uno
[apunta a otro](linking.md#top) en vez de anidarse.

## Dos nombres y un punto

El pool tiene `name`; la secuencia que sortea de él, también. Son cosas distintas:

```xml
<pool name="Doctors" count="4"> … </pool>

<sequence name="Seen"><gen type="pool" value="Doctors"/></sequence>
```

- `Doctors` es la **tabla**. En `<block>` solo la nombra `each`, para imprimirla registro a
  registro.
- `Seen` es la **columna** que contiene un médico por fila. Sus campos se leen como
  `${{Seen.firstName}}`.

Dos secuencias pueden sortear del mismo pool, y eligen de forma independiente: `Seen` y
`Referred` serían dos médicos distintos en la misma fila, que suele ser el objetivo.

Leer la referencia sin un campo se rechaza, porque no hay nada que imprimir:

`tdcv2 clinic.tdc`

```
error[TDC229]: "Seen" draws a whole member from a pool — it has no value of its own to print
 --> clinic.tdc:8:16
  |
8 |   <block><line><data>${{Seen}}</data></line></block>
  |                ^^^^^^^^^^^^^^^^^^^^^^
  |
note: Read a field: ${{Seen.name}}.
```

## Una elección por fila

Una secuencia tiene un valor por fila. Una referencia a un pool es una secuencia, así que
tiene **un miembro** por fila, y todos los `${{Seen.…}}` de esa fila leen el mismo.

Esa única regla es para lo que existe la construcción. También es la razón por la que
«Dmitri Ivánova» — un nombre masculino con un apellido femenino — no es algo que un pool
pueda producir: el género, el nombre y el apellido son campos de un miembro, y la fila que
tomó al miembro se los llevó los tres.

La elección es **uniforme entre los miembros** — un sorteo, no un cuadrante, porque nadie
declaró una proporción; ver [proporciones declaradas o un sorteo](../generators/overview.md#proporciones-declaradas-o-un-sorteo-de-una-fuente).
También es [direccionable](../core-concepts/determinism.md#top): la fila 900.000.000 encuentra a su
médico sin que las 899.999.999 anteriores hayan existido nunca. Por eso un pool cuesta lo
mismo en todos los motores.

## Proporciones dentro del pool

Como el pool se construye con la maquinaria de siempre, `percent` funciona dentro
exactamente igual que en el nivel superior. El treinta por ciento de los médicos son
cirujanos:

```xml
<pool name="Doctors" count="100">
  <mix name="role" percent="30,70">
    <case><gen type="text" value="surgeon"/></case>
    <case><gen type="text" value="therapist"/></case>
  </mix>
  <sequence name="name"><gen type="template" value="person.lastName"/></sequence>
</pool>
```

La proporción se aplica a los **miembros**, no a las filas. Es exacta en cada centenar de ellos,
así que aquí treinta médicos son cirujanos. Un pool de diez es solo una muestra de la misma
proporción: tiene tres cirujanos en promedio, y dos o cinco con otra semilla. Con qué frecuencia se
visita a los cirujanos depende de cómo sorteen las filas — y de [`filter`](filter.md#top), que es lo
que convierte «treinta de los médicos son cirujanos» en «los pacientes que necesitan un cirujano
reciben uno».

## Miembros que difieren entre sí

`uniq` dentro de un pool significa lo mismo que fuera: dos miembros no comparten el valor.

```xml
<pool name="Rooms" count="6">
  <sequence name="number" uniq="true"><gen type="number" value="100..199"/></sequence>
</pool>
```

Seis números de consultorio distintos, sorteados sin reemplazo. Un pool cuyos miembros
pretenden ser _cosas diferentes_ suele querer esto en al menos un campo — si no, dos
miembros pueden salir idénticos y una fila no puede distinguirlos.

## La semilla propia del pool

Un pool **no** se sortea del flujo principal de la ejecución. Deriva una semilla propia:

```
<la semilla de la ejecución> + "#pool:" + <el nombre del pool>
```

Un pool llamado `Doctors` en una ejecución con `seed="main"` se construye a partir de
`main#pool:Doctors`. `<pool>` no tiene atributo `seed` — la derivación es todo el
mecanismo, y escribir uno se reporta (`TDC015`).

**Por qué se deriva.** Un valor sale de la semilla, del nombre de la columna y del número de fila.
Una semilla propia separa los campos del pool de todo lo que se llama igual: un campo `name` en
`Doctors`, un campo `name` en `Nurses` y una columna `name` de la ejecución reciben cada uno sus
propios valores. Y un pool es invisible para todo lo que no alimenta: añadir uno no mueve ninguna
columna de la ejecución.

Dos consecuencias que conviene conocer:

- Cambie la `seed` de la ejecución y el pool cambia con ella. Ese es el objetivo: un solo
  número sigue reproduciendo la ejecución entera.
- **Renombrar un pool cambia sus miembros**, porque el nombre forma parte de la semilla
  derivada. Renombrar no es cosmético; si importan los miembros exactos, deje el nombre
  como está.

## Tamaño

Un pool se mantiene en memoria durante toda la ejecución — eso es lo que hace que la
consulta desde una fila salga gratis. Medido en la implementación de referencia, un miembro
con cuatro campos cuesta unos 320 bytes.

| Miembros         | Aproximadamente | Qué pasa                  |
| :--------------- | :-------------- | :------------------------ |
| hasta 100.000    | hasta ~29 MB    | nada; se ejecuta          |
| más de 100.000   |                 | `TDC234`, una advertencia |
| más de 1.000.000 | más de ~290 MB  | `TDC235`, rechazado       |

Los dos mensajes acaban igual, porque la causa suele ser la misma: si quería decir el
número de **filas**, eso es `count` en `<env>`.

El techo es de la tabla, no de la ejecución. Un pool de treinta médicos atiende mil
millones de filas de pacientes al mismo coste que mil, y funciona en todos los
[motores](../guides/large-outputs.md#top).

## Adónde ir ahora

- [Acotar con `filter`](filter.md#top) — de qué miembros puede sortear una fila, y en qué se
  diferencia de `if`
- [Enlazar pools entre sí](linking.md#top) — varios pools, un pool que sortea de otro pool, y
  cadenas de tres niveles
- [Un pool entero](../constructs/relational-tables.md#un-pool-entero-registro-a-registro) —
  `<line each="Doctors">` imprime el pool registro por registro: una tabla de consulta, o un
  arreglo en un documento JSON
- [Un pool para cada fila](per-row.md#top) — `per="row"` construye el pool de nuevo para cada
  fila: un pedido tiene sus líneas y un paciente sus visitas
- [Un pool para un grupo de filas](per-group.md#top) — `per="Day"` y `renew=` construyen una tabla
  para un grupo de filas: los médicos de guardia de un día, el stock hasta la próxima entrega

---

← Anterior: [Formula (fórmula)](../generators/formula.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Acotar con filter](./filter.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/pools/overview)**
