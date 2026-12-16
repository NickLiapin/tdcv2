<a name="top"></a>

[English](../../core-concepts/configuration.md#top) · [Русский](../../ru/core-concepts/configuration.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/core-concepts/configuration)**

← Anterior: [Trabajar con el agente](../ai-agents/working-with-the-agent.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Secuencias](./sequences.md#top) →

---

# Estructura de la configuración

Toda configuración de TDC es un único elemento raíz [`<tdc>`](../reference/tags.md#top).
Dentro de él viven dos cosas: un [`<env>`](../reference/tags.md#top) opcional (parámetros de
generación, [secuencias](sequences.md#top) y fixtures) y un
[`<block>`](output-formatting.md#top) **obligatorio** (el diseño de cada registro de salida).

```xml
<tdc version="0.1.0" comment="configuración de demostración">
    <env count="5" seed="demo">
        <sequence name="Id">
            <gen type="increment" value="1"/>
        </sequence>
    </env>
    <block>
        <line><data>id=${{Id}}</data></line>
    </block>
</tdc>
```

`tdcv2 demo.tdc`

```
id=1
id=2
id=3
id=4
id=5
```

El `<block>` se ejecutó exactamente `count="5"` veces; en cada iteración `${{Id}}` tomó
el siguiente valor de la [secuencia](sequences.md#top) `Id`.

> [!NOTE]
> **Los resultados son ilustrativos**
>
> Las salidas de terminal de esta página son ejemplos: los valores exactos pueden variar
> según la versión del núcleo. Lo estable es la forma: un `seed` fijo reproduce los mismos
> registros byte por byte (vea [Determinismo](determinism.md#top)).

## `<tdc>` — la raíz

Hay exactamente un `<tdc>`, y solo como raíz. Un documento sin raíz `<tdc>` falla con
`error[TDC001]: document has no <tdc> root element`. Contiene un `<env>` opcional
(descrito más abajo) y un [`<block>`](output-formatting.md#top) obligatorio.

| Atributo           | Obligatorio | Qué hace                                                                 |
| :----------------- | :---------- | :----------------------------------------------------------------------- |
| `version` / `v`    | no          | Versión mínima del DSL que necesita el archivo                           |
| `regex_max_length` | no          | Límite global de longitud para [`type="regex"`](../generators/regex.md#top) |
| `comment`          | no          | Comentario libre, ignorado por el motor                                  |

### `version` (alias `v`)

Declara la versión mínima del DSL de la que depende el archivo. Si `version` —o su alias
corto `v`— es mayor que la versión del motor en ejecución, el archivo se rechaza de
inmediato: un DSL más nuevo puede usar [generadores](../generators/overview.md#top),
condiciones o sintaxis que el motor viejo no entiende, y producir datos incorrectos en
silencio sería peor que detenerse. Se usa cuando una configuración depende de una función
agregada en una versión específica y conviene obtener una falla clara en un motor
desactualizado en lugar de una confusa.

<!-- doc-check: skip the error's location line embeds a machine temp path -->

```xml
<tdc version="9.9.9">
    <block><line><data>hello</data></line></block>
</tdc>
```

`tdcv2 future.tdc`

```
error[TDC005]: TDC document version "9.9.9" is newer than this runtime (0.1.0)
note: Update TDC before processing this file; newer DSL features may not exist in this runtime.
```

Omitir la versión sigue permitido, por compatibilidad con configuraciones antiguas.

### `regex_max_length`

Un techo global (por omisión **32**) para la longitud que puede alcanzar cualquier
resultado de [`type="regex"`](../generators/regex.md#top). Un patrón que pudiera excederlo se
rechaza **antes** de generar, de modo que un cuantificador desbocado no pueda producir en
silencio un megabyte por fila. Conviene ponerlo en `<tdc>` cuando varios patrones largos
comparten una misma configuración y se quiere un único lugar donde subir el techo.

```xml
<tdc regex_max_length="64">
    <env count="3" seed="demo">
        <sequence name="Token"><gen type="regex" value="[A-Z0-9]{40}"/></sequence>
    </env>
    <block>
        <line><data>${{Token}}</data></line>
    </block>
</tdc>
```

`tdcv2 token.tdc`

```
MURI40FXS16A2ABROOBQFGMSDBLWP3TCDTA16VVK
NPJ3PVSU1NGARTRDQHT92IHGWJZVUST4531IOEAW
66WWVKTAA2XWUQJBJA8P0SNZ6W3Q75R3CP12JIXW
```

Sin el techo elevado, el mismo patrón falla antes de generar una sola fila — el techo
por defecto es 32:

`tdcv2 token.tdc   (sin regex_max_length)`

```
error[TDC097]: invalid regex generator pattern: regex can produce 40 characters, which exceeds regex_max_length=32
 --> token.tdc:3:57
  |
3 |         <sequence name="Token"><gen type="regex" value="[A-Z0-9]{40}"/></sequence>
  |                                                         ^^^^^^^^^^^^
  |
note: Use finite regex: bounded quantifiers such as {n} or {n,m}; unbounded *, +, and {n,} are rejected.

aborted: 1 error
```

La protección solo permite que un resultado ya finito sea más largo; nunca vuelve finito
un patrón infinito. El tratamiento completo está en la página del
[generador regex](../generators/regex.md#top).

### `comment`

Una nota libre para quien lea la configuración. El motor la ignora por completo: nunca
aparece en la salida. Se usa para registrar para qué sirve un archivo o quién lo mantiene.

```xml
<tdc comment="cuentas iniciales para la importación a staging">
    <env count="2" seed="demo">
        <sequence name="Id"><gen type="increment" value="100"/></sequence>
    </env>
    <block><line><data>acct-${{Id}}</data></line></block>
</tdc>
```

`tdcv2 accounts.tdc`

```
acct-100
acct-101
```

### El `<block>` es obligatorio

`<block>` describe el diseño de un registro y es el único hijo del que `<tdc>` no puede
prescindir. Una configuración con `<env>` pero sin `<block>` no tiene nada que renderizar:

`tdcv2 no-block.tdc`

```
error[TDC002]: <tdc> has no <block> child — nothing to render
```

## `<env>` — parámetros, secuencias, fixtures

`<env>` (abreviatura de _environment_, entorno) contiene los parámetros de generación, las
declaraciones de [secuencias](sequences.md#top) y las fixtures: texto que se imprime antes,
después o entre registros. Es opcional: si solo se necesita repetir una línea fija `count`
veces, se puede omitir. Pero en cuanto hacen falta secuencias, parámetros o fixtures,
todos viven aquí.

| Atributo  | Por omisión | Qué define                                                               |
| :-------- | :---------- | :----------------------------------------------------------------------- |
| `count`   | `10`        | Cuántos registros generar                                                |
| `seed`    | aleatorio   | Semilla del generador de números aleatorios — una corrida sin ella imprime la que eligió, en **stderr** |
| `local`   | `en`        | Locale para los datos de [`type="template"`](../generators/template.md#top) |
| `inject`  | `${{%}}`    | El patrón de interpolación de valores                                    |
| `comment` | —           | Comentario libre, ignorado por el motor                                  |

> [!TIP]
> **Una corrida sin semilla igual le dice cómo repetirla**
>
> Omita `seed` y TDC elige una, y la escribe en **stderr** antes de los datos:
>
> ```
> tdcv2: no seed specified — using random seed "0.5936281006498847". Re-run with --seed "0.5936281006498847" to reproduce this exact output.
> ```
>
> Los datos van a stdout, así que `tdcv2 people.tdc > people.csv` deja la nota en pantalla y
> `2>/dev/null` tira el único registro de cómo volver a hacer ese archivo.

> [!NOTE]
> **Lo que se pasa por CLI manda**
>
> `--count`, `--seed` y `--locale` en la línea de comandos tienen prioridad sobre los
> valores de `<env>`, así que un mismo archivo puede producir volúmenes de datos distintos.
> Vea la [referencia de CLI](../reference/cli.md#top).

### `count`

Cuántas veces se renderiza el [`<block>`](output-formatting.md#top): un registro por
iteración. Por omisión vale **10**. Se ajusta para definir el tamaño de un conjunto de
datos, y se puede sobrescribir por ejecución con `--count` cuando se quiere una prueba
rápida de 3 filas a partir de una configuración que normalmente produce miles.

```xml
<env count="3" seed="demo">
    <sequence name="Id"><gen type="increment" value="1"/></sequence>
</env>
```

`tdcv2 ids.tdc`

```
id=1
id=2
id=3
```

Una ejecución corta es el comienzo de una larga: las tres primeras filas de `count="3"`
coinciden con las tres primeras de `count="1000"`, partes de `percent` incluidas. Solo
`uniq` y los nombres integrados que describen toda la ejecución, como `_total`, cambian
con `count`; el porqué está en
[Determinismo y proporciones](determinism.md#una-ejecución-larga-empieza-por-la-corta).

### `seed`

Fija el generador de números aleatorios para que la configuración sea **reproducible**: la
misma semilla y la misma configuración siempre producen exactamente los mismos registros. Se
usa siempre que un conjunto de datos deba ser estable: una prueba de snapshot, una fixture
compartida, la reproducción de un bug. Si se omite, cada ejecución es nueva: el run imprime
la semilla que sacó, y solo `--seed` con ese valor devuelve el mismo archivo. `check` lo
señala en un `<env>` sin `seed=` con la advertencia `TDC309`, porque una configuración sin
semilla que se entrega a otra persona no le dará los datos que usted vio.

```xml
<env count="3" seed="demo" local="en">
    <sequence name="Name"><gen type="template" value="person.male.firstName"/></sequence>
</env>
```

Ejecútelo dos veces: idéntico byte por byte.

`tdcv2 names.tdc   (run 1  |  run 2)`

```
Michael    Michael
Marcus     Marcus
Phillip    Phillip
```

Cambie la semilla para obtener un conjunto distinto pero igual de estable. La historia
completa, incluida la garantía entre lenguajes, está en
[Determinismo y proporciones](determinism.md#top).

### `local` — el locale de los datos

Define el locale que usa el generador [`template`](../generators/template.md#top) al resolver
nombres, ciudades y otros datos localizados. Por omisión es **en**, así que los ejemplos
anteriores producen nombres en inglés sin configuración adicional.

```xml
<env count="3" seed="demo" local="en">
    <sequence name="Name"><gen type="template" value="person.male.firstName"/></sequence>
</env>
```

`tdcv2 names.tdc  (local=en)`

```
Michael
Marcus
Phillip
```

Cambiar el locale es lo que hace que el mismo diseño produzca datos en otro idioma: una
demostración de localización. Con `local="es"` la configuración idéntica toma los datos
del paquete de nombres en español:

`tdcv2 names.tdc  (local=es)`

```
Telmo
Ambrosio
Humberto
```

Solo cambian los _datos_: la estructura, el comportamiento de la semilla y todo lo demás siguen
igual. Qué locales están disponibles depende de los
[paquetes de datos](../data-packs/overview.md#top) instalados.

### `inject` — el marcador de interpolación

Define el token que marca una sustitución de valor dentro de
[`<data>`](output-formatting.md#top). Por omisión es `${{%}}`, donde `%` representa el nombre
de la secuencia. Conviene cambiarlo cuando la salida debe contener un `${{...}}` literal
—al generar una configuración de CI, una plantilla de Handlebars u otro archivo TDC— para
que sus marcadores no choquen con los del destino.

Un `%` es el hueco sólo donde tiene **texto a ambos lados**, y un marcador tiene exactamente un
hueco. Por eso `inject="%{%}%"` es válido: sólo su `%` central cumple, el nombre va entre `%{` y
`}%` y los dos exteriores son literales. Y por eso `inject="[%]-[%]"` se rechaza
([`TDC021`](../reference/errors.md#top)): allí cumplen dos, el motor leería el de la derecha y el
otro quedaría como un `%` literal que su texto no contiene — no se sustituiría nada y nadie lo
diría. Repita el nombre dentro del propio `<data>`.

```xml
<env count="2" seed="demo" inject="[%]">
    <sequence name="Id"><gen type="increment" value="1"/></sequence>
</env>
<block>
    <line><data>id=[Id]</data></line>
</block>
```

`tdcv2 bracket.tdc`

```
id=1
id=2
```

Solo cambia la sintaxis de sustitución, no los datos. Hay más sobre interpolación en
[Salida y formato](output-formatting.md#top).

### `comment`

Igual que en `<tdc>`: una nota libre que el motor ignora. Es cómoda para anotar por qué se
eligió cierto `seed` o cierto `count`, justo donde viven los parámetros.

### Secuencias

`<env>` es donde van las declaraciones de [`<sequence>`](sequences.md#top): cada una es una
columna nombrada de valores que alimenta al bloque de salida. Tienen su propia página:
**[Secuencias](sequences.md#top)**.

### Fixtures — texto alrededor de los registros

Las fixtures son espacios de texto que se imprimen alrededor de los registros generados:
encabezados, separadores y envolturas por línea. Permiten que una sola configuración emita
un archivo completo —un arreglo JSON con sus `[` y `]`, un CSV con su fila de
encabezado— y no solo los registros pelados.

| Fixture             | Imprime                                 |
| :------------------ | :-------------------------------------- |
| `<before>`          | Una vez, antes de toda la ejecución     |
| `<after>`           | Una vez, después de toda la ejecución   |
| `<before_block>`    | Antes de cada registro                  |
| `<after_block>`     | Después de cada registro                |
| `<delimiter_block>` | Entre registros (no después del último) |
| `<before_line>`     | Antes de cada línea de un registro      |
| `<after_line>`      | Después de cada línea de un registro    |
| `<delimiter_line>`  | Entre las líneas de un registro         |

```xml
<tdc>
    <env count="3" seed="demo">
        <before><line><data>[</data></line></before>
        <after><line><data>]</data></line></after>
        <delimiter_block><line><data>,</data></line></delimiter_block>
        <sequence name="Id"><gen type="increment" value="1"/></sequence>
    </env>
    <block>
        <line><data>  {"id": ${{Id}}}</data></line>
    </block>
</tdc>
```

`tdcv2 array.tdc`

```
[
  {"id": 1}
,
  {"id": 2}
,
  {"id": 3}
]
```

El `[` y el `]` se imprimieron una sola vez cada uno, y la coma quedó **entre** registros
pero no después del último: JSON válido. La interpolación **sí** se ejecuta dentro de una
fixture: un `${{...}}` allí lee el registro junto al que está la fixture — `<before>` el
primero, `<after>` el último, un delimitador el anterior a él. Los detalles del lado del
registro están en
[Salida y formato](output-formatting.md#fixtures--texto-alrededor-de-los-registros).

### El orden de declaración importa

Una [secuencia](sequences.md#top) hija —una que tiene `parent="…"`— debe declararse
**después** de su padre en `<env>`. El motor resuelve las dependencias de arriba hacia
abajo, así que una hija que aparece primero no tiene padre contra el cual filtrar. El
modelo completo está en
**[Dependencias jerárquicas](../guides/hierarchical-dependencies.md#top)**.

### `<env>` no puede autocerrarse

Escribir `<env … />` es el error `TDC014`:

`tdcv2 selfclose.tdc`

```
error[TDC014]: <env/> cannot be self-closing — its attributes and children would be ignored
```

Es una protección contra un bug de datos silencioso: un `<env>` autocerrado descartaba
tanto `count` como `seed`, de modo que una configuración que pedía tres registros con semilla
producía calladamente diez con una semilla aleatoria. Use siempre la forma completa
`<env> … </env>`.

## Siguiente

- **[Secuencias](sequences.md#top)** — declarar las columnas de sus datos.
- **[Salida y formato](output-formatting.md#top)** — `<block>`, `<line>`, `<data>` y `${{…}}`.
- **[Determinismo y proporciones](determinism.md#top)** — `seed`, `count` y `percent`.

---

← Anterior: [Trabajar con el agente](../ai-agents/working-with-the-agent.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Secuencias](./sequences.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/core-concepts/configuration)**
