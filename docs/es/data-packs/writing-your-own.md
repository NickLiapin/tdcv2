<a name="top"></a>

[English](../../data-packs/writing-your-own.md#top) · [Русский](../../ru/data-packs/writing-your-own.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/data-packs/writing-your-own)**

← Anterior: [Catálogo](./catalogue.md#top) · **[Contenido](../README.md#top)** · Siguiente: [CLI](../reference/cli.md#top) →

---

# Cómo crear su propio paquete

El paquete más simple es un archivo plano, un valor por línea, direccionado por su ruta
(vea [Descripción general](overview.md#cómo-se-forma-la-dirección)). A partir de ahí, un
**encabezado** desbloquea listas ponderadas, archivos externos y pequeños generadores,
todo sin tocar el código del motor y todo seguro de compartir, porque un paquete no es
más que datos o un DSL analizado y aislado.

Las salidas de ejemplo de abajo son **ilustrativas**: los valores exactos dependen de la
semilla y pueden cambiar entre versiones del núcleo. Lo que sí está garantizado —el
determinismo por semilla y las proporciones exactas— se señala donde importa.

## El encabezado

Ponga los campos entre dos líneas `---` al principio del archivo. Todos son opcionales:

| Campo         | Significado                                                                           |
| :------------ | :------------------------------------------------------------------------------------ |
| `description` | Una descripción para humanos: «qué es esto»                                           |
| `address`     | Una dirección explícita, en lugar de la calculada a partir de la ruta                 |
| `locale`      | El idioma (`en`, `es`, `ru`…) — y el segmento de locale que le falta a una ruta plana |
| `file`        | Apuntar a un archivo de datos externo en vez de un cuerpo integrado                   |
| `column`      | Con `file`: tomar una columna con nombre o número de un CSV ajeno                     |
| `header`      | Con `file`: `true` — la primera fila es un encabezado y no un valor                   |
| `delimiter`   | Con un CSV en `file`, o con un cuerpo ponderado: el separador (por omisión `,`)       |
| `weight`      | Con `file`: la columna de frecuencia que vuelve ponderado el paquete                  |
| `weighted`    | `true` — el cuerpo son líneas `valor,peso`                                            |
| `generator`   | `tdc` — el cuerpo construye valores con [generadores](../generators/overview.md#top), no una lista |
| `inject`      | Un marcador de interpolación propio para el generador                                 |

Cada uno de estos se explica abajo, con una configuración y su salida.

Una clave que no está en esta tabla es un error (`TDC170`), y también lo es una clave que no
tiene sobre qué actuar, como `weight` sin `file`. Para dejar una nota al lector, empiece la
línea con `#`. Para seguir un valor largo en la línea siguiente, ponga sangría en esa línea.

## Paquetes ponderados — la frecuencia sale de los datos

Un paquete plano se elige de manera **uniforme**: `Smith` tan seguido como `Zabrowski`.
La vida real no es así: más de 2,4 millones de estadounidenses se apellidan `Smith`. Un
paquete ponderado arregla esto: cada valor sale en proporción a su peso, repartido por
ventanas de filas igual que
[`percent`](../generators/text.md#proporciones-exactas-con-percent). Pesos pequeños
como `60` y `40` son exactos en cada 10 filas. Con los conteos de un censo la ventana es tan
larga como la suma de los pesos, pero las proporciones también se mantienen dentro de ella:
cada conteo se aparta de su frecuencia en una o dos filas. Hay dos maneras de suministrar los pesos.

### Cuerpo integrado — `weighted: true`

Ponga `weighted: true` y escriba cada línea como `valor,peso`:

```text
---
description: Apellidos de EE. UU., ponderados (Censo de 2010)
weighted: true
---
Smith,2442977
Johnson,1932812
Williams,1625252
…
```

(El pack `en` real trae las 1000 primeras del censo; tres líneas bastan para mostrar la
forma.)

Se llama igual que cualquier paquete: nada cambia en la configuración.

```xml
<sequence name="Last">
    <gen type="template" value="person.lastName"/>
</sequence>
```

A lo largo de 100 000 filas, cada apellido aparece en proporción a su conteo: `Smith`
unas 2000 veces, el 2,02 % que su peso representa entre esas mil:

`tdcv2 surnames.tdc --seed beta (100 000 filas)`

```
Smith      2020
Johnson    1601
Williams   1345
```

Use esta forma cuando la lista sea corta y quiera los pesos justo al lado de los valores.

### CSV externo — `file:` + `weight:`

Cuando la lista es grande y vive por su cuenta, apúntele con `file:` y nombre la columna
de frecuencia con `weight:` (y la columna de valores con `column:`):

```text
---
description: Apellidos de EE. UU., ponderados (Censo de 2010)
file: ../../../sources/us/person/lastName.csv
column: name
weight: count
---
```

La llamada desde la configuración es idéntica: el cambio en el encabezado es invisible
para la configuración.

```xml
<gen type="template" value="person.lastName"/>
```

Use esta forma para referirse a un CSV grande de censo o de catálogo sin copiarlo dentro
del paquete.

Una columna también se puede nombrar por su número. TDC no puede entonces distinguir un
encabezado de los datos, así que añada `header: true` cuando el archivo tenga uno:

```text
---
file: ../../../sources/us/person/lastName.csv
column: 1
weight: 2
header: true
---
```

Los tres motores reparten las mismas filas. Un peso es un **número, cero o
más**: un conteo crudo o una fracción como `0.5`. Lo que cuenta es su parte de la suma, así que
los pesos no tienen que sumar 100. Una celda de peso vacía (`Smith,`), un conteo negativo o una
palabra es un error (`TDC170`) que nombra el valor, no un cero silencioso. Un `0` deliberado
excluye el valor.

### Valores que contienen comas — `delimiter:`

Si sus valores son frases que a su vez llevan comas (notificaciones, oraciones), un
separador de coma las despedazaría. Ponga `delimiter:` en un solo carácter cualquiera o en un
alias (`tab`, `semicolon`, `pipe`):

```text
---
weighted: true
delimiter: @
---
Su pedido, listo para recoger, ya fue enviado@100
Mensaje nuevo, marcado como urgente@50
```

El corte se hace en el **último** delimitador de la línea, así que las comas dentro de un
valor sobreviven:

`tdcv2 notices.tdc (30 filas)`

```
Su pedido, listo para recoger, ya fue enviado
Su pedido, listo para recoger, ya fue enviado
Su pedido, listo para recoger, ya fue enviado
Mensaje nuevo, marcado como urgente
```

Ese mismo `delimiter:` también fija el separador de columnas de un CSV externo en `file:`.

## Generadores dentro de un paquete — `generator: tdc`

Un paquete puede devolver un **generador** en vez de una lista; entonces la dirección
entrega un valor _calculado_. Está escrito en el DSL propio de TDC, así que no hay nada
nuevo que aprender. Ponga `generator: tdc` en el encabezado; el cuerpo es un
[`<gen>`](../generators/overview.md#top). Aquí, la placa de vehículo mexicana — el formato
nacional de auto particular `LLL-NN-NN`, más el formato antiguo `NNN-LLL` que sigue
circulando:

```text
---
address: mexico.vehicle.plate
description: Placa de vehículo de México
generator: tdc
locale: es
---
<gen type="regex" value="([A-Z]{3}-[0-9]{2}-[0-9]{2}|[0-9]{3}-[A-Z]{3})"/>
```

Se llama exactamente igual que una plantilla respaldada por una lista:

```xml
<gen type="template" value="mexico.vehicle.plate"/>
```

`tdcv2 plates.tdc`

```
993-ZLK
294-EVY
625-RBW
```

Corre sobre el mismo motor que su configuración, así que se mantienen todas las garantías:
la misma semilla da las mismas filas en cualquier implementación. Y es **seguro** incluso descargado: un DSL analizado y limitado, sin acceso al sistema. Nombre los
archivos de generador con `.tdc` (los de datos se quedan en `.txt`) para distinguirlos de
un vistazo; el nombre del archivo es el último segmento de la dirección
(`plate.tdc` → `…plate`).

### Armar a partir de los datos

Un generador puede traer listas de datos vecinas por su dirección y construir un valor a
partir de ellas. El cuerpo es una **secuencia compuesta** (las traídas de datos,
nombradas a través del punto) más un
[`<data>`](../core-concepts/output-formatting.md#top) que dice qué devolver.

Un cuerpo contiene etiquetas `<sequence>`, `<mix>` y `<switch>`, un `<data>` y como mucho un
[`<valid>`](../compute/conditionals.md#top). Cualquier otra cosa en su nivel superior es un error
(`TDC170`), y también lo son un segundo `<data>` y dos secuencias con el mismo nombre.

Dentro de las etiquetas rigen las reglas de una configuración. Un atributo que no existe, un rango
que no es un rango o un filtro con una errata también es un `TDC170`, al ejecutar y en
`tdcv2 check`, y el mensaje nombra el paquete y su archivo:

```text
error[TDC170]: generator "user.order.code" (packs/code.txt): <gen> has no "decimls" attribute: did you mean "decimals"?
```

Los nombres se resuelven en inglés bajo el locale `en` por omisión. Este ejemplo pone
`locale: es` a propósito para mostrar una convención de nombres que el inglés no tiene:
un nombre completo español de dos nombres de pila y dos apellidos. Necesita
el paquete español: `tdcv2 pack add es`.

```text
---
description: Nombre completo masculino en español
generator: tdc
locale: es
---
<sequence name="p">
  <distinct>
    <gen name="f1" type="template" value="es.person.male.firstName"/>
    <gen name="f2" type="template" value="es.person.male.firstName"/>
  </distinct>
  <distinct>
    <gen name="l1" type="template" value="es.person.lastName"/>
    <gen name="l2" type="template" value="es.person.lastName"/>
  </distinct>
</sequence>
<data>${{p.f1}} ${{p.f2}} ${{p.l1}} ${{p.l2}}</data>
```

`tdcv2 es-fullname.tdc`

```
Amancio Venancio Buendía Prado
Genaro Sergio Otero Medina
Germán Liborio Villalba Roa
```

Los datos (`firstName`, `lastName`) viven en sus propios archivos; el generador solo los
compone. La etiqueta [`<distinct>`](../constructs/unique-values.md#top) dice que las dos
extracciones de una misma lista deben **diferir** dentro de una fila; de lo contrario,
dos extracciones independientes podrían coincidir en `Juan Juan`.

Este no es un ejemplo inventado: es el paquete que trae TDC en
`data/packs/es/person/male/fullName.tdc`, y puede llamarlo hoy mismo con
`<gen type="template" value="es.person.male.fullName"/>`.

### Porcentajes exactos dentro de un generador — `<mix>` + `percent`

Un [`<mix>`](../reference/tags.md#distribuciones-y-selección) con `percent` funciona
dentro de un generador, y el reparto es **exacto**. Por ejemplo, el
60 % de las personas recibe **dos** apellidos y el 40 % recibe **uno**:

```text
---
description: Apellido español — 60 % doble, 40 % simple
address: es.person.surname
generator: tdc
---
<mix name="s" percent="60,40">
  <case>
    <gen type="template" value="es.person.lastName"/>
    <data> </data>
    <gen type="template" value="es.person.lastName"/>
  </case>
  <case>
    <gen type="template" value="es.person.lastName"/>
  </case>
</mix>
<data>${{s}}</data>
```

`tdcv2 es-surname.tdc (100 filas)`

```
García Fernández
López
Martín Romero
Ruiz
```

A lo largo de 100 filas, exactamente 60 llevan dos apellidos y 40 llevan uno: la
proporción se reparte por ventanas, como cualquier `percent`, no al azar. Cuando la
dirección de un paquete lleva `${{…}}`, las ventanas se cuentan sobre las filas que nombran ese
paquete.

**Nota sobre el motor.** El motor de streaming reparte esa proporción fila a fila como
cualquier otra, así que una configuración que use este paquete corre en streaming. La
excepción es un paquete que tiene proporciones **y** un `<valid>` propio: esa configuración
corre en el motor en memoria, y su memoria crece con `count`. Una lista ponderada de la que
toma el paquete cuenta como proporciones. Un paquete con `<valid>` y sin proporciones corre en
streaming. Vea [Qué motor corre su
configuración](../guides/large-outputs.md#qué-motor-corre-su-configuración).

Dentro de un [`<case>`](../reference/tags.md#distribuciones-y-selección), arme el valor
con las etiquetas mismas: [`<gen>`](../generators/overview.md#top), y
[`<data>`](../core-concepts/output-formatting.md#top) para el texto literal entre ellas.

Un `<data>` ahí también puede **leer la fila en la que está**: `${{Name}}` dentro de un
case se resuelve igual que en una línea de salida, filtros incluidos.

```text
<sequence name="City"><gen type="text" value="Alpha,Beta,Gamma"/></sequence>
<mix name="s" percent="60">
  <case><data>${{City}} North</data></case>
  <case><data>${{City|upper}} South</data></case>
</mix>
<data>${{s}}</data>
```

Eso no es lo mismo que un `<gen type="template">` a su lado: el generador saca un valor
NUEVO, mientras que una referencia mantiene el registro coherente con lo que la fila ya
tiene. Un nombre que nadie declaró se rechaza (`TDC170`) en vez de imprimirse tal cual.

### Un marcador de interpolación propio — `inject:`

Si la **salida** de un generador tiene que contener un `${{ }}` literal (porque está
generando GitHub Actions, Handlebars o plantillas de Go), fije su propio marcador con
`inject:` (exactamente un `%` marca dónde va el nombre), para que la sustitución de TDC
no choque con su texto:

```text
---
address: common.ci.deploy_step
generator: tdc
inject: <<%>>
---
<sequence name="s"><gen name="env" type="text" value="prod,staging"/></sequence>
<data>  - run: deploy.sh --token ${{ secrets.TOKEN }} --env <<s.env>></data>
```

Aquí `<<s.env>>` es la sustitución de TDC, mientras que `${{ secrets.TOKEN }}` pasa
intacto. La línea producida (mostrada como bloque de código, ya que contiene
literalmente el marcador `${{ }}`):

```text
  - run: deploy.sh --token ${{ secrets.TOKEN }} --env prod
  - run: deploy.sh --token ${{ secrets.TOKEN }} --env staging
```

El marcador está **aislado**: no depende del `inject` de la configuración principal, así
que el mismo generador se comporta igual dondequiera que se conecte. Sin `inject:`, el
valor por omisión sigue siendo `${{%}}`.

### Un generador que llama a otro generador

Un generador puede referirse a **otro generador**, no solo a una lista: un «nombre
completo» puede apoyarse en un generador de «apellido» que a su vez decide si es simple o
doble. TDC verifica antes de generar que **no haya ciclos** (A → B → A, o una
autorreferencia), y `tdcv2 check` también: `TDC170`, `generator reference cycle: …`, en el
`value=` que pidió el pack. Una dirección que no existe se informa en el mismo lugar.

> [!NOTE]
> **Qué se permite dentro de un generador**
>
> Seis tipos de generador producen un valor por sí solos y se permiten en cualquier parte
> del cuerpo de un paquete: [`text`](../generators/text.md#top),
> [`number`](../generators/number.md#top), [`regex`](../generators/regex.md#top),
> [`advanced_regex`](../generators/advanced-regex.md#top),
> [`symbol`](../generators/symbol.md#top) y [`date`](../generators/date.md#top).
> Dentro de un `<sequence>` también puede usar [`template`](../generators/template.md#top) para
> traer una lista de datos u otro generador por dirección, junto con la distribución
> [`<mix>`](../reference/tags.md#distribuciones-y-selección) / `percent`.
>
> Cualquier otra cosa se **rechaza por su nombre**: `file` resolvería una ruta relativa a
> nada en particular, y `http` pondría una llamada de red detrás de una dirección que parece
> una lista de palabras:
>
> ```text
> generator uses <gen type="http"> which is not allowed inside a pack generator
> ```
>
> `uniq=` y `order=` también se rechazan, aparezcan donde aparezcan en un paquete. Ambos
> describen **toda la columna** —qué valores pueden repetirse entre filas y en qué orden
> salen— y a un paquete se le pide un valor por fila, así que no tiene ni el recuento de
> filas ni las demás filas para responder. Declárelos en la secuencia de la configuración
> que sortea del paquete. Los contadores
> [`increment` y `decrement`](../generators/counters.md#top) se rechazan por la misma razón:
> numeran las filas, así que también van en la configuración. También se rechazan las
> [integradas](../reference/builtins.md#top) `_count`, `_first` y `_last`, que dicen qué fila es.
> `_total` es igual en todas las filas, así que un paquete puede leerla.
> [`<distinct>`](#distinct--sin-repeticiones-dentro-de-una-fila) es
> otra cosa y sigue permitido: restringe campos entre sí *dentro* de una fila, algo que un
> paquete sí puede decidir por su cuenta.
>
> Las correlaciones complejas entre campos van en la configuración, no en el generador de un
> paquete.

## `<distinct>` — sin repeticiones dentro de una fila

Dos extracciones independientes de una misma lista a veces coinciden (`Saúl Saúl`).
Envuelva los campos (o las secuencias enteras) que deben **diferir dentro de una fila** en
[`<distinct>`](../constructs/unique-values.md#top):

```xml
<sequence name="pair">
    <distinct>
        <gen name="a" type="template" value="person.male.firstName"/>
        <gen name="b" type="template" value="person.male.firstName"/>
    </distinct>
</sequence>
```

`tdcv2 pair.tdc (local=es)`

```
Saúl y Esteban
Jonás y Eloy
Josué y Ladislao
```

`Saúl y Esteban` está bien; `Saúl y Saúl` nunca aparece. Ante una coincidencia, el
motor cambia uno de los valores, y el determinismo por semilla se conserva.
Funciona tanto dentro de una [`<sequence>`](../core-concepts/sequences.md#top) (envolviendo
`<gen>`) como dentro de `<env>` (envolviendo secuencias enteras).

No lo confunda con [`uniq`](../constructs/unique-values.md#top): `uniq` impide que una fila
entera se repita a lo largo de **todo** el conjunto de datos (vertical); `<distinct>`
impide que los campos **de una misma fila** coincidan (horizontal). Ambos están
implementados y son independientes.

## Dónde van los paquetes propios

- El **conjunto integrado** —`common`, `en` y `usa`— está dentro del programa instalado y se
  escanea automáticamente al arrancar.
- **Sus propias carpetas** se agregan con la bandera de CLI `--data-path <carpeta>`
  (repetible) o con `dataPaths` de la biblioteca; vea
  [Instalar paquetes de datos](installing-packs.md#top).

## Errores y archivos ignorados

- **Dos archivos que reclaman una misma dirección** → `TDC170`, nombrando ambos
  archivos, cuando una configuración pide esa dirección. Renombre o mueva uno.
- **Un archivo que no está en UTF-8** → `TDC170`, nombrando el archivo, cuando una
  configuración pide su dirección. Guárdelo en UTF-8. Un archivo que nadie pide no detiene
  nada.
- **Un archivo que no llega a ninguna dirección** — está suelto en la raíz de una carpeta de
  datos, con cabecera pero sin `address:` ni `locale:` → `TDC171`, una advertencia que nombra
  el archivo. Se omite, así que un `value=` posterior que lo nombre falla con `TDC071`.
  Cualquier carpeta le da una dirección: `mypack/codes.txt` es `mypack.codes`.
- **Un error de tecleo en una dirección** dentro de la configuración
  (`value="person.lastNam"`) → `TDC071` «unknown template path», lanzado antes de
  generar.
- Los archivos ocultos (los que empiezan con `.`), y `README` / `LICENSE` / `CHANGELOG`,
  son **ignorados** por el escáner.

El autocompletado de direcciones en el editor se basa en esas mismas cabeceras
`description:`, y ya está disponible — véase [Compatibilidad con el
editor](../getting-started/editor-support.md#top). Escriba una descripción que valga la pena
leer: es lo que verá junto a la dirección quien la complete.

## Describir una carpeta — `_pack.json`

Una carpeta de paquetes es todo contenido y ninguna procedencia: las listas y los
generadores dicen qué producen y nada sobre de dónde salieron. Eso está bien
mientras los únicos paquetes son los incluidos, y deja de estarlo en el momento en
que alguien le pasa una carpeta y pregunta si los datos que usted construyó con
ella se pueden distribuir.

Ponga un `_pack.json` en la raíz de la carpeta — junto a `_locale.json`, si lo hay:

```json
{
  "name": "Acme internal packs",
  "version": "1.2.0",
  "license": "MIT",
  "author": "Acme Data Team",
  "homepage": "https://acme.example/packs",
  "description": "Product codes and internal identifiers."
}
```

Todos los campos son opcionales, y **nada de esto llega a los datos generados**. Un
manifiesto no puede cambiar un solo valor: la misma semilla da los mismos bytes esté
o no esté.

Léalo de vuelta con `tdcv2 pack info`:

`tdcv2 pack info`

```
Packs that describe themselves:

  mypacks
    name:        Acme internal packs
    version:     1.2.0
    license:     MIT
    author:      Acme Data Team
    homepage:    https://acme.example/packs
    description: Product codes and internal identifiers.

  mypacks/en
    license:     CC-BY-4.0
    description: English lists, from the 2019 open census extract.
```

### Dónde se busca

En cada ruta de datos configurada, y **en cada carpeta un nivel adentro**. Eso cubre
las dos formas que toma un manifiesto: «toda esta carpeta es mi paquete» y «esta
configuración regional de adentro vino de otro lado».

Ahí se detiene, a propósito. Bajar más invitaría a un manifiesto por cada `.txt`, y
la pregunta que esto responde — quién escribió estos datos y bajo qué licencia — no
es una que una sola lista de nombres de ciudades tenga por su cuenta.

### Qué pasa cuando está mal

`tdcv2 pack info` **rechaza** un manifiesto que no se puede leer, o uno cuyo `name`,
`version`, `license`, `author`, `homepage` o `description` no sea texto. Leer ese
archivo es todo el trabajo de ese comando, y una licencia que su autor escribió y
nadie puede leer es peor que una que nadie escribió.

Una corrida **nunca lo menciona**. El manifiesto no alcanza ningún valor, así que
detener una generación por él sería bloquear el trabajo por un campo que el trabajo
nunca lee.

Las claves que TDC no conoce se conservan en silencio, así que una carpeta escrita
para una versión más nueva — o que lleve los campos de su propia herramienta junto a
estos — sigue funcionando aquí.

## Vea también

- **[Descripción general](overview.md#top)** — direcciones y uso de los paquetes.
- **[Instalar paquetes de datos](installing-packs.md#top)** — `tdcv2 init` y `tdcv2 pack`.
- **[Datos coherentes y relacionales](../guides/coherent-data.md#top)** — padre → hijo por
  nombre.
- **[Valores únicos](../constructs/unique-values.md#top)** — `<distinct>` y `uniq` a fondo.

---

← Anterior: [Catálogo](./catalogue.md#top) · **[Contenido](../README.md#top)** · Siguiente: [CLI](../reference/cli.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/data-packs/writing-your-own)**
