<a name="top"></a>

[English](../../guides/files-and-csv.md#top) · [Русский](../../ru/guides/files-and-csv.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/files-and-csv)**

← Anterior: [Sin repeticiones dentro de una fila](./distinct.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Formatos de salida (CSV, JSON, SQL…)](./output-formats.md#top) →

---

# Leer archivos y CSV

Cuando los valores ya viven en un archivo — una lista que mantiene su equipo, una
exportación, una hoja de cálculo guardada como CSV — conviene leerlos con el generador
[`file`](../generators/file.md#top) en lugar de pegarlos dentro de la configuración. Esta
guía recorre el flujo típico de CSV de principio a fin: una lista simple, una columna,
el delimitador correcto y cómo mantener un registro entero. Cada atributo está cubierto
con todo detalle en la página del [generador File](../generators/file.md#top); aquí el foco
está en la tarea.

> [!NOTE]
> Las salidas de ejemplo son ilustrativas — los valores exactos son aleatorios y pueden
> variar entre versiones del core. Lo que importa es la forma de cada paso y los conteos.

![](../../img/concepts/csv-row-link.svg)

*Un mismo CSV leído dos veces, seis filas cada vez.*

- **A** — el archivo fuente: cuatro líneas, tres columnas
- **B** — sin row= cada campo elige su propia línea, así que el registro se arma con pedazos que nunca estuvieron juntos (las celdas grises)
- **C** — con row= los tres campos leen una misma línea, así que cada registro es una línea real del archivo

## Preparación: la carpeta de datos

Todos los ejemplos de abajo leen de una carpeta `data/` que está junto a la
configuración y que se pasa al momento de ejecutar con `--data-path`. Ahí viven dos
archivos: una lista simple y un CSV.

`data/cities.txt` (un valor por línea):

```text
Guadalajara
Monterrey
Puebla
Mérida
Tijuana
```

`data/users.csv` (una fila de encabezado y luego los registros):

```text
first_name,last_name,email,city
Juan,García,juan.garcia@example.com,Guadalajara
María,Rodríguez,maria.rodriguez@example.com,Monterrey
Carlos,Fernández,carlos.fernandez@example.com,Puebla
Lucía,Martínez,lucia.martinez@example.com,Mérida
```

Cualquier configuración se ejecuta igual:

```bash
tdcv2 example.tdc --data-path ./data
```

## Una lista simple — una línea, un valor

**Conviene usarlo cuando** se tiene un conjunto plano de valores (ciudades, nombres de
productos, etiquetas) que resulta incómodo escribir a mano en `value="…"`. Apunte
[`src`](../generators/file.md#top) al archivo y deje [`column`](../generators/file.md#top)
sin poner — cada línea no vacía se vuelve un valor:

```xml
<sequence name="City">
  <gen type="file" src="@data/cities.txt"/>
</sequence>
...
<data>${{City}}</data>
```

`tdcv2 example.tdc --data-path ./data`

```
Puebla
Guadalajara
Mérida
Puebla
Monterrey
```

Cada línea recibe una parte igual: cinco líneas salen 2 veces cada una en cada 10 filas,
en orden barajado. Por eso incluso entre cinco filas una línea puede repetirse (`Puebla`
salió dos veces). Las líneas vacías se omiten. Para respetar el orden estricto del
archivo, agregue `order="sequential"` — emite las líneas exactamente en el orden en que
aparecen (vea [Máscaras y mayúsculas](masks-and-case.md#top)).

## Una columna de CSV — un campo de una tabla

**Conviene usarlo cuando** el archivo es una tabla y solo se quiere un campo — digamos
únicamente las direcciones de correo. Agregar [`column`](../generators/file.md#top) es lo
que cambia el generador de modo lista a modo CSV: la fila de encabezado se descarta y
los valores vienen solo de esa columna.

### Por nombre

Nombre la columna tal como aparece en la línea de encabezado:

```xml
<gen type="file" src="@data/users.csv" column="email"/>
```

`tdcv2 example.tdc --data-path ./data`

```
lucia.martinez@example.com
lucia.martinez@example.com
juan.garcia@example.com
carlos.fernandez@example.com
juan.garcia@example.com
```

El encabezado (`first_name,last_name,email,city`) nunca aparece en la salida — se
reconoce como encabezado y se usa solo para encontrar la columna.

### Por número (empezando en 1)

También se puede direccionar la columna por posición. `column="2"` es la **segunda**
columna (`last_name`) — la numeración empieza en uno, así que la primera columna es
`column="1"`, nunca `column="0"`. Direccionar por número no le da a TDC nombres de
encabezado que reconocer, así que agregue
[`header="true"`](../generators/file.md#top) para descartar la primera línea:

```xml
<gen type="file" src="@data/users.csv" column="2" header="true"/>
```

`tdcv2 example.tdc --data-path ./data`

```
Martínez
Martínez
García
Fernández
García
```

El mismo archivo con `column="3" header="true"` lee la tercera columna, `email` — datos
idénticos a `column="email"`, solo que direccionados por posición y no por nombre. Sin
`header="true"`, la propia palabra `email` es uno de los valores.

### Errores comunes

Una columna que no existe detiene la corrida, y el mensaje dice cuál:

`tdcv2 example.tdc --data-path ./data`

```
column="0"  ->  error[TDC062]: file generator: CSV column "0" was not found in the header row
column="9"  ->  error[TDC062]: file generator: CSV column "9" is past the last column — the file has 4
```

- `column="0"` no es un índice válido (la numeración empieza en 1) — se lee como el
  nombre literal `0`, que no está en el encabezado.
- Un número más allá de la última columna (`column="9"` en un archivo de cuatro
  columnas) no tiene celdas que leer.
- Si el separador del archivo no es una coma, ajuste el delimitador (abajo). Sin él, la línea
  entera cae en una sola celda. Un nombre de columna, o cualquier número mayor que 1, falla
  entonces; `column="1"` **no** falla: devuelve las líneas enteras.

## El delimitador — comas, punto y coma, tabuladores

**Conviene usarlo cuando** la exportación no está separada por comas. Las hojas de
cálculo suelen guardar con punto y coma o con tabulador. Si no se define nada, TDC busca
comas, no las encuentra y trata la línea entera como un solo campo. Ajuste [`delimiter`](../generators/file.md#top) para que
coincida con el archivo. Tome a los mismos usuarios guardados con punto y coma,
`data/users_semicolon.csv`:

```text
first_name;last_name;email;city
Juan;García;juan.garcia@example.com;Guadalajara
María;Rodríguez;maria.rodriguez@example.com;Monterrey
Carlos;Fernández;carlos.fernandez@example.com;Puebla
Lucía;Martínez;lucia.martinez@example.com;Mérida
```

Sin `delimiter` se asume la coma y no se puede encontrar la columna `email`:

`tdcv2 example.tdc --data-path ./data`

```
error[TDC062]: file generator: CSV column "email" was not found in the header row
note: For CSV files, use a header name like column="email" or a 1-based index like column="2".
```

Con `delimiter="semicolon"` (o `delimiter=";"`) las celdas se parten correctamente:

```xml
<gen type="file" src="@data/users_semicolon.csv" column="email" delimiter="semicolon"/>
```

`tdcv2 example.tdc --data-path ./data`

```
lucia.martinez@example.com
lucia.martinez@example.com
juan.garcia@example.com
carlos.fernandez@example.com
```

`delimiter` acepta un solo carácter o un alias con nombre — `comma` (el valor por
omisión), `semicolon`, `pipe`, `tab`. Para un archivo separado por tabuladores (TSV),
`delimiter="tab"` y `delimiter="\t"` son equivalentes. La tabla completa de alias está
en la página del [generador File](../generators/file.md#top).

## Mantener un registro unido — la clave `row`

**Conviene usarlo cuando** varios campos deben venir de la **misma** línea del CSV. Este
es el paso que más se pasa por alto. Los generadores [`file`](../generators/file.md#top)
independientes eligen cada uno su propia línea, así que el registro se desarma — el
nombre de una línea, el apellido de otra, la ciudad de una tercera.

**Sin `row`** — tres generadores independientes, así que los registros no cuadran (María
con el apellido de Juan, Lucía en la ciudad de otro):

```xml
<sequence name="User">
  <gen name="First" type="file" src="@data/users.csv" column="first_name"/>
  <gen name="Last"  type="file" src="@data/users.csv" column="last_name"/>
  <gen name="City"  type="file" src="@data/users.csv" column="city"/>
</sequence>
...
<data>${{User.First}} ${{User.Last}} — ${{User.City}}</data>
```

`tdcv2 example.tdc --data-path ./data`

```
Lucía Rodríguez — Puebla
Juan Martínez — Mérida
María Rodríguez — Puebla
María Fernández — Guadalajara
Lucía Martínez — Monterrey
```

**Con un `row="user"` compartido** — cada generador que lleva esa misma clave lee la
**misma** línea elegida, y columnas distintas leen celdas distintas de ella. Los
registros quedan coherentes:

```xml
<sequence name="User">
  <gen name="First" type="file" src="@data/users.csv" column="first_name" row="user"/>
  <gen name="Last"  type="file" src="@data/users.csv" column="last_name"  row="user"/>
  <gen name="City"  type="file" src="@data/users.csv" column="city"       row="user"/>
</sequence>
```

`tdcv2 example.tdc --data-path ./data --seed s`

```
Lucía Martínez — Mérida
María Rodríguez — Monterrey
Juan García — Guadalajara
Juan García — Guadalajara
Carlos Fernández — Puebla
```

Ahora `first_name`, `last_name` y `city` siempre vienen de una misma línea del CSV — los
campos ya no se pueden separar. La clave es cualquier cadena no vacía (`row="user"`);
los generadores quedan enlazados cuando comparten el mismo `row`, `src`, `delimiter` y
modo de encabezado. Esto funciona en **cualquier** motor (el predeterminado es el de
streaming, así que la memoria no crece con la cantidad de filas). Cada línea del archivo
recibe una parte igual, como en una lista común: las cuatro líneas de `users.csv` salen
5 veces cada una en cada 20 filas.

### Filas ponderadas — sacar una línea por frecuencia

**Conviene usarlo cuando** la línea enlazada debe salir con su frecuencia real y no tan
seguido como cualquier otra — un artículo según su tasa real de ventas, arrastrando
consigo su propio precio y categoría. Agregue
[`weight="column"`](../generators/file.md#top) a uno de los campos del grupo y la línea se
saca por una cuota ponderada de esa columna, mientras los demás campos siguen leyendo de
la misma línea elegida. Como en un reparto con [`percent`](../generators/text.md#top), la
cuota es exacta en una ventana de filas. Con frecuencias reales esa ventana suele ser
más larga que la ejecución, pero las proporciones también se mantienen dentro de ella:
cada conteo se aparta de su frecuencia en una o dos filas ([qué largo tiene la
ventana](../generators/file.md#filas-ponderadas--row--weight)). Sea `data/catalog.csv`:

```text
name,category,price,sales
Bolígrafo,Oficina,1.10,500
Café,Bebidas,4.50,1200
Mochila,Bolsos,45.00,80
```

```xml
<sequence name="Item">
  <gen name="Name"  type="file" src="@data/catalog.csv" column="name"     row="i" weight="sales"/>
  <gen name="Price" type="file" src="@data/catalog.csv" column="price"    row="i"/>
  <gen name="Cat"   type="file" src="@data/catalog.csv" column="category" row="i"/>
</sequence>
...
<data>${{Item.Name}} | ${{Item.Cat}} | ${{Item.Price}}</data>
```

`tdcv2 example.tdc --data-path ./data`

```
Café | Bebidas | 4.50
Bolígrafo | Oficina | 1.10
Café | Bebidas | 4.50
```

Café (sales 1200) sale más seguido, Mochila (sales 80) rara vez — y el precio y la
categoría de cada artículo siempre corresponden a su propia fila.

**Nota sobre motores.** Sin `weight`, un grupo enlazado corre en cualquier motor. **Con
`weight`**, la configuración siempre corre en el motor en memoria: un motor de streaming
no puede ponderar la elección de la línea sin conocer primero los totales del archivo.
Forzar `--engine 2` hace que TDC lo diga claramente en vez de emitir columnas
incoherentes en silencio. Vea
[Datos coherentes y relacionales](coherent-data.md#top) para el panorama completo.

### Limitaciones (v1)

- `row` funciona solo dentro de una [`<sequence>`](../core-concepts/sequences.md#top). El
  bloque de salida no tiene generadores, así que ahí la pregunta ni surge.
- `row` requiere [`column`](../generators/file.md#top) — es una función de CSV, no de una
  lista de texto plano.
- Una clave `row` enlaza columnas de **un** archivo. La misma clave sobre dos archivos se
  rechaza con [`TDC298`](../reference/errors.md#top). Para mantener juntas las columnas, póngalas
  en un solo archivo.
- Dé a todas las columnas de un enlace el mismo `delimiter` y el mismo `header`; si no, las
  celdas pueden venir de líneas distintas.

## Un archivo de mediciones — `read="quantile"`

Todo lo anterior trata un archivo como una **bolsa de valores**: se toma uno y se pone
en la celda. Eso es correcto para algo contable — una ciudad, un estado, un número de
pedidos — y `weight=` incluso respeta las proporciones reales.

Es incorrecto para una **medición**. Mil importes registrados, leídos como una bolsa,
dan mil importes distintos por muchas filas que pidas: un millón de filas siguen
conteniendo esos mil valores y nada entre ellos. El dinero real no tiene esa forma, y un
modelo entrenado con eso aprende una estructura que los datos nunca tuvieron.

`read="quantile"` lee el mismo archivo al revés — ordenado una vez y tratado como una
regla sobre la que una fila puede caer en cualquier punto:

```xml
<sequence name="Amount"><gen type="file" src="amounts.txt" read="quantile"/></sequence>
```

La forma de la muestra vuelve, los valores entre las observaciones aparecen solos, y la
respuesta se escribe con tantos decimales como usara el archivo. Añade `sample="exact"`
para barrer la distribución en vez de sortearla, y la ejecución reproduce la muestra sin
ruido de muestreo alguno. Ambos se explican por completo en la página del
[generador file](../generators/file.md#readquantile--una-muestra-medida-como-distribución).

## Escribir CSV de vuelta

Leer CSV es la mitad del trabajo — **escribirlo** con seguridad es la otra mitad. Un
valor con una coma o una comilla rompería la fila. El filtro [`csv`](masks-and-case.md#top)
envuelve un campo según el RFC 4180:

```xml
<data>${{Id}},${{Name | csv}},${{Category}}</data>
```

`tdcv2 example.tdc`

```
7,"Juego de cuchillos, 3 pzas",Cocina
2,"Café ""Arábica"" 250 g",Abarrotes
```

La coma dentro de `Juego de cuchillos, 3 pzas` ya no parte la fila, y las comillas
internas de `Café "Arábica" 250 g` quedan duplicadas. Los filtros de escape
[`csv`](masks-and-case.md#top) y [`sql`](masks-and-case.md#top), y cómo construir archivos
CSV/JSON/SQL completos, se cubren en [Máscaras y mayúsculas](masks-and-case.md#top) y en
[Formatos de salida](output-formats.md#top).

## Dónde se buscan los archivos

`src="@data/…"` se busca en las carpetas pasadas con `--data-path`; un `src="names.txt"`
a secas se busca junto a la configuración; las rutas absolutas también funcionan.
Los archivos se leen como UTF-8, y una ruta que no se
resuelve, o un archivo en otra codificación, detiene el renderizado con un error en vez de no producir nada en silencio. La
tabla completa de resolución está en la página del
[generador File](../generators/file.md#top).

## Vea también

- **[Generador File](../generators/file.md#top)** — cada atributo con todo detalle.
- **[Datos coherentes y relacionales](coherent-data.md#top)** — cómo enlazar campos
  relacionados y las filas ponderadas.
- **[Máscaras y mayúsculas](masks-and-case.md#top)** — los filtros de escape `csv` / `sql` y
  `order="sequential"`.
- **[Formatos de salida](output-formats.md#top)** — cómo construir el CSV/JSON/SQL alrededor
  de sus datos.

---

← Anterior: [Sin repeticiones dentro de una fila](./distinct.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Formatos de salida (CSV, JSON, SQL…)](./output-formats.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/files-and-csv)**
