<a name="top"></a>

[English](../../data-packs/overview.md#top) · [Русский](../../ru/data-packs/overview.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/data-packs/overview)**

← Anterior: [Señales a partir de fórmulas](../guides/signals-from-formulas.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Instalar paquetes de datos](./installing-packs.md#top) →

---

# Paquetes de datos

Un **paquete de datos** (data pack) es un archivo autodescriptivo con una lista de
valores (nombres de pila, apellidos, colores, lo que sea) que TDC recoge automáticamente
y expone en una **dirección con puntos** corta. Se agregan datos nuevos **sin tocar el
código**: basta con dejar un archivo en una carpeta de datos.

> Las salidas de ejemplo de abajo son ilustrativas: los valores exactos pueden cambiar
> entre versiones del núcleo, pero la forma y las proporciones se mantienen.

![](../../img/concepts/pack-axes.svg)

*Tres ejes independientes y una dirección que alcanza a todos ellos.*

- **A** — datos internacionales, iguales en cualquier locale
- **B** — el eje del idioma: cómo se escriben los nombres y las palabras
- **C** — el eje del país: lo que es específico de un solo país
- **D** — una dirección — cuál conjunto la responde depende de la ejecución, no de la dirección

## Las reglas

- **Un archivo = una lista homogénea = una dirección.** Los nombres de pila masculinos y
  los femeninos son listas distintas, cada una en su propio archivo.
- **Solo datos y generadores declarativos: nada de código ejecutable.** Un paquete es o
  bien un «tome un valor de una lista», o bien un generador escrito en el DSL propio de
  TDC (vea [Cree su propio paquete](writing-your-own.md#top)). Nada de código arbitrario:
  eso conserva la garantía de TDC de dar el mismo resultado en todos los lenguajes y hace
  que los paquetes de terceros sean seguros de descargar y ejecutar.
- **UTF-8 simple, un valor por línea, en un archivo `.txt` o `.tdc`.** Un archivo con otra
  extensión, o sin ella, no se lee como paquete: ningún mensaje lo avisa, y su dirección no
  existe.

## Cómo se forma la dirección

Hay dos maneras, y se combinan.

### A partir de la estructura de carpetas (por omisión)

La dirección es la ruta del archivo relativa a la carpeta de datos, sin la extensión:

```text
data/packs/en/person/male/firstName.txt   →   en.person.male.firstName
data/packs/es/person/lastName.txt         →   es.person.lastName
```

Los nombres de las carpetas se convierten en los segmentos separados por puntos. No hay
nada que declarar: la ubicación **es** la dirección. Use esto para todo lo que quepa en
un árbol de carpetas ordenado; para la mayoría de los paquetes no hace falta más.

Una carpeta suya funciona igual: `mypack/codes.txt` recibe la dirección `mypack.codes`.

Un nombre de carpeta es la excepción: `countries/` nunca se vuelve un segmento. Un archivo
en `countries/usa/docs/ssn.txt` se direcciona `usa.docs.ssn` — los packs de país se
direccionan por el país, y la carpeta solo existe para mantener el almacén ordenado.

### A partir de un encabezado (anulación)

Si un archivo queda suelto, o necesita una dirección que no coincide con su carpeta,
ponga un **encabezado** al principio, delimitado por líneas `---`:

```text
---
description: Nombres de colores
address: common.color.name
---
chrome
plasma-blue
void-black
```

Entonces TDC usa `address:` en lugar de la ruta. Empiécela con un código de locale,
un nombre de país, `common` o el nombre de la carpeta suya en la que está el archivo. Use esto
cuando la dirección y la distribución en disco no puedan coincidir: un archivo compartido, una lista de terceros, un paquete generado.

### Campos del encabezado

Todos los campos del encabezado son opcionales. Los que forman la dirección o indican su
origen se explican abajo; los campos que cambian la manera de leer el cuerpo (listas
ponderadas, archivos externos, generadores) tienen sus propios ejemplos resueltos en
[Cree su propio paquete](writing-your-own.md#top).

| Campo         | Significado                                                         | Dónde se explica                               |
| :------------ | :------------------------------------------------------------------ | :--------------------------------------------- |
| `description` | Una descripción para humanos: «qué es esto»                         | abajo                                          |
| `address`     | Una dirección explícita, que anula la calculada a partir de la ruta | abajo                                          |
| `locale`      | En qué idioma habla el paquete (`en`, `es`, `fr`…)                  | abajo                                          |
| `file`        | Apuntar a un archivo de datos externo en vez de un cuerpo integrado | abajo                                          |
| `column`      | Con `file`: tomar una columna con nombre o número de un CSV         | abajo                                          |
| `delimiter`   | El separador de columnas o valores (por omisión `,`)                | abajo                                          |
| `weight`      | Hacer ponderado el paquete: la columna de frecuencia                | [Cree su propio paquete](writing-your-own.md#top) |
| `weighted`    | `true` — el cuerpo son líneas `valor,peso`                          | [Cree su propio paquete](writing-your-own.md#top) |
| `generator`   | `tdc` — el cuerpo es un `<gen>`, no una lista                       | [Cree su propio paquete](writing-your-own.md#top) |
| `inject`      | Un marcador de interpolación propio para un generador               | [Cree su propio paquete](writing-your-own.md#top) |

#### `description` — metadatos

Texto libre que describe el paquete. No afecta la salida: está ahí para las personas y
para el autocompletado del editor que lo lee (vea
[Soporte del editor](../getting-started/editor-support.md#top)). Manténgalo corto: «nombres
de ciudades de México», «códigos de estado HTTP».

#### `address:` — anular la ruta calculada

`address:` reemplaza la dirección derivada de la ruta. El archivo de abajo está suelto y
aun así se resuelve en `common.color.name`:

```text
---
address: common.color.name
---
chrome
plasma-blue
void-black
```

```xml
<gen type="template" value="common.color.name"/>
```

`tdcv2 colors.tdc (4 filas)`

```
plasma-blue
void-black
chrome
plasma-blue
```

Recurra a esto cuando un archivo no pueda estar donde su dirección dice que debería: una
lista compartida, o un paquete que no acomodó usted mismo.

#### `locale:` — en qué idioma habla el paquete

`locale:` marca el idioma del paquete para que la resolución sensible al locale pueda
encontrarlo. La misma ruta lógica se resuelve en datos distintos según el locale:
`person.lastName` da apellidos ingleses bajo el `en` por omisión, y
`es.person.lastName` da apellidos españoles una vez instalado el paquete `es`
(`tdcv2 pack add es`).

```xml
<gen type="template" value="person.lastName"/>
```

`tdcv2 last-en.tdc (4 filas)`

```
Smith
Johnson
Williams
Brown
```

```xml
<gen type="template" value="es.person.lastName"/>
```

`tdcv2 last-es.tdc (4 filas)`

```
Ovalle
Acosta
Olivera
Carrillo
```

Póngalo cuando los datos del paquete dependan del idioma y su dirección todavía no lleve
el segmento del locale. Vea el generador [`template`](../generators/template.md#top) para
saber cómo se reparte la misma ruta entre locales.

`locale:` además **aporta el segmento que le falta a la ruta**. Un archivo dejado
directamente en su propia carpeta — sin un árbol de locales por encima — deriva la
dirección `gadget`, que no empieza por ningún locale y por tanto no pertenece a ninguna
parte. Su propia cabecera lo resuelve:

```text
---
description: mi propia lista
locale: en
---
Blender
Grinder
```

```xml
<gen type="template" value="gadget"/>
```

El paquete queda registrado en `en.gadget`, y `value="gadget"` bajo `en` lo encuentra.
Así, un archivo llega a su dirección por una de tres vías: `address:` si la cabecera la
nombra, si no la **ruta** en disco, y `locale:` completa el locale cuando la ruta sola
deja la dirección sin sitio. Las tres funcionan igual en todas las implementaciones.

Un archivo suelto en la raíz de una carpeta de datos, con cabecera pero sin `address:` ni
`locale:`, no es direccionable y se omite. La CLI lo dice al cargar con una advertencia
`TDC171`. Un archivo suelto sin ninguna cabecera se omite sin mensaje, porque puede ser un
archivo de datos corriente que una configuración lee por su nombre.

#### Una variante regional hereda de su idioma base

`en-gb`, `pt-br` y `de-at` son locales como cualquier otra, y casi ninguna trae datos
propios. Una ejecución que nombra una de ellas recibe los de su idioma base:
`local="en-gb"` toma de `en`, `local="pt-br"` de `pt`. Las fechas dan el mismo paso, así
que `de-at` escribe `März` y no `March`.

Las mayúsculas en un locale no importan: `zh-CN`, `zh-cn` y `ZH-CN` son el mismo locale. En una
dirección sí: `person.lastname` se rechaza con [TDC071](../reference/errors.md#top), que sugiere
`person.lastName`.

Eso es lo que abarata escribir un paquete de variante: solo lleva lo que de verdad
difiere. Ponga un único `en-gb/geo/city.txt` y las ciudades británicas ganan, mientras
todas las demás direcciones siguen viniendo de `en`:

```text
packs/
  en-gb/
    geo/
      city.txt      ← solo esto difiere
```

El paso se da **una sola vez**, y nunca llega hasta el inglés. Ese único paso es la razón
de que el chino tradicional se publique como `zh` y no como `zh-tw`: Taiwán, Hong Kong y
Macao escriben con la misma grafía, los tres nombres `zh-tw`, `zh-hk` y `zh-mo` llegan a
`zh` en un solo paso, y ninguno llegaría a un paquete que llevara el nombre de otro.
`zh-cn` trae su propio paquete completo y nunca recurre a una base, de modo que `zh` es
exactamente la casilla que comparten las variantes tradicionales. Las tablas de fechas se
dividen igual: `zh-cn` escribe el día abreviado `周日` y las tradicionales `週日`.

#### Un archivo externo como cuerpo — `file:`, `column:`, `delimiter:`

En lugar de un cuerpo integrado, un encabezado puede apuntar a un archivo existente:
práctico para listas grandes, o para reutilizar un CSV que ya tiene. `file:` es la ruta
(relativa al archivo del paquete), `column:` elige una columna por nombre o por número, y
`delimiter:` fija el separador (un carácter o un alias: `tab`, `semicolon`, `pipe`).

```text
---
description: Nombres de ciudades de México
file: ../../sources/mx/cities.csv
column: name
delimiter: ,
---
```

```xml
<gen type="template" value="mexico.city.name"/>
```

`tdcv2 cities.tdc (4 filas)`

```
Mérida
Puebla
Querétaro
Querétaro
```

El paquete no tiene valores integrados: el cuerpo **es** la columna con ese nombre dentro
del CSV. Esos mismos tres campos también sostienen una lista **ponderada**; esa variante
se explica en [Cree su propio paquete](writing-your-own.md#top).

## Cómo usar una dirección

Llame a una dirección como a cualquier generador
[`template`](../generators/template.md#top). Traiga las partes que quiera a
[secuencias](../core-concepts/sequences.md#top) con nombre y ármelas en el `.tdc`:

```xml
<tdc>
    <env count="4" seed="demo">
        <sequence name="First"><gen type="template" value="person.male.firstName"/></sequence>
        <sequence name="Last"><gen type="template" value="person.lastName"/></sequence>
    </env>
    <block><line><data>${{First}} ${{Last}}</data></line></block>
</tdc>
```

`tdcv2 people.tdc (4 filas)`

```
Brandon Jarvis
Seth Kennedy
Joseph Suarez
James Jensen
```

La dirección `person.lastName` es simplemente el archivo `en/person/lastName.txt` dentro
de la carpeta de datos; llamar a un generador `template` sobre ella devuelve valores de
esa lista.

### La forma del registro la arma usted

El paquete le da las partes; la **forma** del registro la construye usted en el `.tdc`.
Un «First Last» inglés y un «First Last1 Last2» español son solo arreglos distintos del
mismo tipo de paquete:

```xml
<tdc>
    <env count="4" seed="es98">
        <sequence name="First"><gen type="template" value="es.person.male.firstName"/></sequence>
        <sequence name="Last1"><gen type="template" value="es.person.lastName"/></sequence>
        <sequence name="Last2"><gen type="template" value="es.person.lastName"/></sequence>
    </env>
    <block><line><data>${{First}} ${{Last1}} ${{Last2}}</data></line></block>
</tdc>
```

`tdcv2 es-people.tdc (4 filas)`

```
Moisés Acosta Abad
Cristóbal Riquelme Fajardo
Javier Sepúlveda Ruano
Eustaquio Paredes Luján
```

Ninguna de estas cuatro filas saca **el mismo** apellido dos veces, pero cualquiera podría:
`Last1` y `Last2` son dos extracciones independientes de una sola lista, sin ninguna prohibición
integrada contra la coincidencia. Cuando dos campos de una fila tienen que diferir,
envuélvalos en [`<distinct>`](../constructs/unique-values.md#top); la mecánica se explica en
[Cree su propio paquete](writing-your-own.md#top).

## Más que listas

Un paquete no se limita a una lista plana. También puede ser:

- una lista **ponderada** — cada valor sale tan a menudo como dice su frecuencia real,
  repartido por ventanas de filas como con [`percent`](../generators/text.md#top). Con pesos
  del tamaño de un censo la ventana es más larga que cualquier ejecución normal, pero las
  proporciones también se mantienen dentro de ella: cada conteo se aparta de su frecuencia en
  una o dos filas;
- un pequeño **generador** en el DSL — una plantilla de
  [`regex`](../generators/regex.md#top), un nombre armado a partir de listas vecinas, o un
  [`<mix>`](../reference/tags.md#top) que reparte por porcentaje exacto.

Por convención, los archivos de generador usan la extensión `.tdc` (los datos simples se
quedan en `.txt`) para que sea fácil distinguirlos. Ambos tipos son seguros de distribuir
y descargar —un generador es un DSL analizado y aislado, nunca código arbitrario— y
ambos se explican de principio a fin en
[Cree su propio paquete](writing-your-own.md#top).

## Dónde viven los paquetes

- El **conjunto integrado** —`common`, `en` y `usa`— está dentro del programa instalado y se
  escanea automáticamente al arrancar.
- **Los conjuntos descargados** van a su almacén de paquetes: `tdcv2 pack add es`.
- **Sus propias carpetas** se agregan con la bandera de CLI `--data-path <carpeta>`
  (repetible), o con `dataPaths` de la biblioteca. Vea
  [Instalar paquetes de datos](installing-packs.md#top) para el flujo `tdcv2 init` /
  `tdcv2 pack`.

## Errores

Los problemas se detectan al cargar, **antes** de que corra cualquier generación:

- **Dos archivos que reclaman una misma dirección** → `TDC170`, nombrando ambos
  archivos. Renombre o mueva uno.
- **Un archivo de paquete que no llega a ninguna dirección** — está suelto en la raíz de una
  carpeta de datos, con cabecera pero sin `address:` ni `locale:` → `TDC171`, una advertencia
  que nombra el archivo. Añada uno de los dos, o mueva el archivo a una carpeta.
- **Un error de tecleo en una dirección** dentro de la configuración
  (`value="person.male.firstNam"`) → `TDC071`, `unknown template path`.

`tdcv2 typo.tdc`

```
error[TDC071]: unknown template path "person.male.firstNam"
 --> typo.tdc:3:60
  |
3 |         <sequence name="First"><gen type="template" value="person.male.firstNam"/></sequence>
  |                                                            ^^^^^^^^^^^^^^^^^^^^
  |
help: did you mean "person.male.firstName"?
```

Los archivos ocultos (los que empiezan con `.`), y `README` / `LICENSE` / `CHANGELOG`,
son ignorados por el escáner.

El autocompletado de direcciones en el editor funciona con esos mismos encabezados
`description:` y ya se distribuye — vea
[Soporte del editor](../getting-started/editor-support.md#top).

## Describir una carpeta

Una carpeta de paquetes puede decir quién la escribió, bajo qué licencia y en qué
versión, llevando un `_pack.json` — vea
[Escribir el suyo](writing-your-own.md#describir-una-carpeta--_packjson). Nada de él
llega a los datos generados; `tdcv2 pack info` lo lee de vuelta.

## Vea también

- **[Instalar paquetes de datos](installing-packs.md#top)** — `tdcv2 init` y `tdcv2 pack`.
- **[Cree su propio paquete](writing-your-own.md#top)** — encabezados, generadores,
  paquetes ponderados.
- **[El generador `template`](../generators/template.md#top)** — llamar direcciones y
  resolución por locale.

---

← Anterior: [Señales a partir de fórmulas](../guides/signals-from-formulas.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Instalar paquetes de datos](./installing-packs.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/data-packs/overview)**
