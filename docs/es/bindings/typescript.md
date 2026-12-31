<a name="top"></a>

[English](../../bindings/typescript.md#top) · [Русский](../../ru/bindings/typescript.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/bindings/typescript)**

← Anterior: [Comparación y verdad](../reference/comparison.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Python](./python.md#top) →

---

# TypeScript

El paquete de TypeScript es la implementación de referencia de TDC. El CLI es
estupendo cuando lo que quiere es un archivo; la biblioteca es para obtener datos
**dentro de su código** —como una cadena o como objetos JS vivos— sin lanzar un proceso
ni leer un archivo.

```ts
import { TDC } from "tdcv2";
```

## Cómo crear un `TDC`

El constructor recibe o bien una ruta a un archivo DSL (`configFile`), o bien una
cadena DSL (`configString`). Desde el código se pueden anular los parámetros de
ejecución `seed`, `count`, `locale` y `now`: le ganan a los valores de `<env>`.

```ts
const tdc = new TDC({
  configString: `<tdc>
    <env count="4" seed="demo" local="en">
      <sequence name="Gender"><gen type="text" value="Male,Female"/></sequence>
      <sequence name="MaleName" parent="Gender.Male"><gen type="template" value="person.male.firstName"/></sequence>
      <sequence name="FemaleName" parent="Gender.Female"><gen type="template" value="person.female.firstName"/></sequence>
      <before><line><data>Gender,Name</data></line></before>
    </env>
    <block><line><data>\${{Gender}},\${{MaleName}}\${{FemaleName}}</data></line></block>
  </tdc>`,
});

console.log(tdc.toString());
```

El nombre queda atado al género mediante `parent`: dos secuencias, una por rama — si no,
el nombre se sortearía por su cuenta y a un hombre le tocaría un nombre de mujer. En cada
fila se rellena exactamente una, así que en la salida van simplemente una junto a otra.

`node example.js`

```
Gender,Name
Male,Theodore
Male,Albert
Male,James
Female,Heather
```

Anular desde el código — estos le ganan a `<env>`:

```ts
const tdc = new TDC({
  configFile: "./patients.tdc",
  seed: "test-seed",
  count: 100,
  locale: "ru",
});
```

Para fuentes en archivos externos, indique las carpetas de datos (y un directorio base
para `configString`):

```ts
const tdc = new TDC({
  configFile: "./configs/users.tdc",
  dataPaths: ["./data", "./private-data"],
});
```

Con `configFile`, las rutas `src` relativas dentro del `.tdc` se resuelven desde la
carpeta de ese archivo; con `configString`, fije `baseDir` usted mismo. Desde esa misma
carpeta se busca el `tdcv2.config.json` del proyecto, con sus paquetes y su idioma.

El resto de las opciones del constructor son menos comunes, pero no menos reales:

| Opción          | Qué hace                                                                            |
| :-------------- | :----------------------------------------------------------------------------------- |
| `locale`        | **Anula** `<env local=…>` — la configuración pierde                                   |
| `defaultLocale` | Solo se aplica cuando `<env>` no declara ningún locale. La clave `locale` de `tdcv2.config.json` va a **esta**, no a la anulación |
| `mode`          | `"memory"` o `"disk"` — la misma elección que [`--mode`](../reference/cli.md#top)         |
| `engine`        | `1`, `2` o `3` — pide un motor concreto. `2` falla con una configuración que no puede transmitir; `3` le pasa al motor 1 la que no puede construir |
| `stream`        | Alias heredado de `engine: 2`                                                          |

Esa división entre `locale` y `defaultLocale` merece una segunda mirada: un
`"locale": "ru"` en la configuración del proyecto **no** le gana a un `local="en"` del
archivo de configuración, y nada lo reporta. Solo anulan el `locale` del propio
constructor y el `--locale` de la CLI.

`preflight(opts?)` tiene una opción propia: `output`. `"materialized"` (por omisión) cuenta
todo el texto de salida como una sola cadena, tal como lo sostiene `toString()`; `"streaming"`
no lo cuenta, igual que `writeFile()` no lo sostiene. La opción importa en una configuración
que corre en memoria (motor 1). En un motor de streaming la estimación nunca incluye la salida,
así que `preflight()` no advierte de un `toString()` o un `toArray()` que no quepa en la
máquina.

## Métodos terminales

| Método             | Devuelve                                     | Para                                     |
| :----------------- | :------------------------------------------- | :--------------------------------------- |
| `toString()`       | toda la salida como una sola cadena          | resultados chicos o medianos             |
| `writeFile(path)`  | escribe la salida en un archivo (por trozos) | un archivo de cualquier tamaño           |
| `toIterator()`     | un generador de cadenas: una por registro, más el texto de `<before>` y `<after>` | texto grande, sin cadena entera          |
| `toStream()`       | un `Readable` de Node.js                     | `pipe` a archivo / HTTP / gzip           |
| `toColumns()`      | columnas; números como `Float64Array` (`double[]` en Java y C#, `Vec<f64>` en Rust, `array('d')` en Python) | flujos numéricos, muchas ejecuciones |
| `toArray()`        | un arreglo de objetos-fila                   | fixtures chicos de objetos               |
| `iterate()`        | un generador de objetos-fila                 | salida de objetos, sin arreglo           |
| `getAt(index)`     | un objeto-fila por índice                    | acceso puntual                           |
| `preflight(opts?)` | un diagnóstico de memoria, o `undefined`     | una revisión antes de una corrida grande |
| `seedInfo()`       | `{ seed, generated }`                        | leer o registrar la semilla              |
| `toStringAsync()`  | toda la salida, como promesa                 | código que espera una promesa            |
| `writeFileAsync(path)` | escribe la salida, como promesa          | código que espera una promesa            |
| `usesHttp()`       | `true` si la configuración llama a la red    | decidir si se reparte una corrida        |

`toColumns()` devuelve una columna como números cuando cada celda es un número: dígitos, un signo,
un punto, un exponente. La regla es la misma en los cinco lenguajes. Basta una celda como `1D`,
`0x1F` o `1_000`, o una fila sin valor, y toda la columna queda como texto.

`writeFile`, `toIterator` y `toStream` entregan el texto por partes. En un motor de streaming
su memoria es O(cantidad de campos), sea cual sea el número de filas. `toString` sostiene toda
la salida, y una configuración que corre en memoria (motor 1) sostiene sus columnas con
cualquier método. Vea **[Salidas grandes](../guides/large-outputs.md#top)** para las mediciones.

Una configuración con [`<gen type="http">`](../generators/http.md#top) funciona con todos
ellos: cada uno espera al servicio lote a lote. `toStringAsync()` / `writeFileAsync()` son
`toString()` / `writeFile()` envueltos en una promesa. Lo que un servicio sí cambia es la reproducibilidad: una corrida que llama a
uno es tan repetible como lo sea el servicio. `usesHttp()` responde si una configuración
llama a un servicio sin ejecutar nada — la CLI lo pregunta antes de repartir una corrida
entre procesos.

## Salida en objetos

En las pruebas suele ser más cómodo trabajar con objetos vivos que analizar CSV o JSON:
se puede revisar `row.Gender` directamente. `toArray()`, `iterate()` y `getAt(index)` le
dan eso. La salida en objetos **ignora** `<block>` y los envoltorios de texto: lee las
columnas de la corrida:

- una secuencia simple se vuelve una propiedad escalar;
- una secuencia compuesta se vuelve un objeto **anidado**, y un `<pool>` con `per=`
  también, con su `_length`;
- una parte con nombre de una secuencia que además tiene un valor propio es una propiedad bajo su
  nombre completo: `row.AgeGroup` y `row['AgeGroup.scheme']`;
- una columna nombrada por `anomaly_flag=` o por el `flag=` de un `<mix>` es una propiedad
  aparte;
- una secuencia filtrada por `parent` queda como `undefined` en las filas donde no
  aplica.

En una configuración de streaming (motor 2), `getAt(index)` es el trabajo de **una sola fila**
y el índice da igual: con 200 000 filas, `getAt(199999)` cuesta lo mismo que `getAt(0)`. En los
otros dos motores, adonde mandan una configuración un grupo `<uniq>` o un total acumulado, cada
llamada a `getAt()` construye la corrida entera, o vuelve a calcular cómo se acomodan todas las
filas, y cuesta más o menos lo mismo que `toArray()`. Para leer muchas filas de una
configuración así, llame una sola vez a `toArray()` o a `iterate()`. `tdcv2 check` dice qué motor
es.
`iterate()` cuesta lo mismo en total que `toArray()`, pero nunca sostiene el arreglo.

```ts
const tdc = new TDC({
  configString: `<tdc>
    <env count="4" seed="demo" local="en">
      <sequence name="Gender"><gen type="text" value="Male,Female"/></sequence>
      <sequence name="Person">
        <gen name="Code" type="regex" value="[0-9]{4}"/>
      </sequence>
      <sequence name="MaleName" parent="Gender.Male"><gen type="template" value="person.male.firstName"/></sequence>
      <sequence name="FemaleName" parent="Gender.Female"><gen type="template" value="person.female.firstName"/></sequence>
          </env>
    <block><line><data>ignored</data></line></block>
  </tdc>`,
});

console.log(tdc.getAt(0)); // una fila Male
console.log(tdc.getAt(3)); // una fila Female
```

`node objects.js`

```
{
  Gender: 'Male',
  Person: { Code: '7541' },
  MaleName: 'Theodore',
  FemaleName: undefined
}
{
  Gender: 'Female',
  Person: { Code: '0945' },
  MaleName: undefined,
  FemaleName: 'Heather'
}
```

`Person` es un objeto anidado. `MaleName` y `FemaleName` están las dos presentes, pero en
cada fila se rellena exactamente una: la otra vale `undefined`, porque su `parent` no
coincidió allí. Así se ve un filtro por padre en la salida de objetos.

> [!NOTE]
> **Los mismos valores, de a una fila**
>
> Los métodos de objetos leen del motor al que el enrutador manda la configuración — el
> mismo que usa `toString()` — así que los valores coinciden. En una configuración de
> streaming, `getAt(index)` cuesta una fila en vez de todo lo que va antes: pedir la fila nueve
> millones de una configuración de diez millones es el trabajo de una sola fila.

## Un valor sin configuración

El paquete exporta además `tdc`, que sortea un solo valor desde los mismos paquetes de
datos que lee una configuración: sin archivo, sin `<env>`, una llamada.

```ts
import { tdc } from "tdcv2";

tdc.person.lastName(); // Harris
tdc.country.usa.finance.aba_routing(); // 229939949, con su dígito de control real
tdc.person.lastName.many(5); // cinco de ellos
tdc.seed("demo").locale("ru").person.lastName(); // fijado y en ruso
```

La última línea lee el paquete ruso, que se instala primero: `tdcv2 pack add ru`. Cada
dirección incluida es una propiedad real del tipo, así que un error de escritura es
un error de compilación y el autocompletado funciona sin ningún plugin. Toda la
superficie está en [Un valor a la vez](../getting-started/quick-api.md#top).

## Los paquetes que ve una ejecución

El paquete de npm trae los paquetes de inicio en inglés; los que una persona instala con
`tdcv2 pack add` viven en un almacén que nombra `tdcv2.config.json`. `packRoots()`
devuelve todas las carpetas de las que una ejecución lee paquetes — las incluidas, los
`dataPaths` de la configuración global, los del proyecto, en ese orden — y `new TDC()`
construye su propia lista con la misma llamada, así que no pueden discrepar:

```ts
import { packRoots, scanPacks } from "tdcv2";

const { registry } = scanPacks(packRoots({ configFile: "users.tdc" }));
registry.has("fr.person.lastName"); // true once `tdcv2 pack add fr` has run
```

Con `configFile` el proyecto se busca desde la carpeta de ese archivo, como hace una
ejecución; `cwd` indica otra carpeta de partida y `dataPaths` las carpetas que añadiría
`--data-path`.

Para una herramienta que escribe configuraciones, el paquete exporta además lo que acepta
el validador: `EXPR_FUNCTIONS` (cada función de expresión con su aridad), `COMPUTE_TAGS` y
`COMPUTE_ATTRIBUTES` (cada etiqueta de `<compute>` y los atributos que lee).

## Los mismos nombres en todos los lenguajes

El objeto que devuelve una ejecución terminada responde a los mismos nombres en los
cinco paquetes, escritos según la costumbre de cada lenguaje. [La tabla está aquí](same-names.md#top),
y los conjuntos de pruebas la comprueban en vez de darla por buena.

## Vea también

- **[CLI](../reference/cli.md#top)** — el mismo motor desde la línea de comandos.
- **[Salidas grandes](../guides/large-outputs.md#top)** — métodos de streaming y memoria.

---

← Anterior: [Comparación y verdad](../reference/comparison.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Python](./python.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/bindings/typescript)**
