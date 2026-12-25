<h1 align="center">TDC — The Data Constructor</h1>

<p align="center">
  <b>Un generador de datos de prueba sintéticos. Los campos de una fila concuerdan entre sí, las proporciones son exactas y cada ejecución da el mismo archivo.</b><br>
  Describa las filas en una configuración breve y obtenga CSV, JSON, SQL, HL7, Parquet o cualquier formato de texto que usted defina.<br>
  TypeScript · Python · Java · C# · Rust
</p>

<p align="center"><a href="README.md">English</a> · <a href="README.ru.md">Русский</a> · <b>Español</b></p>

<p align="center">
  <a href="https://www.npmjs.com/package/tdcv2"><img alt="npm" src="https://img.shields.io/npm/v/tdcv2?label=npm"></a>
  <a href="https://www.npmjs.com/package/tdcv2"><img alt="npm downloads" src="https://img.shields.io/npm/dm/tdcv2"></a>
  <a href="https://pypi.org/project/tdcv2/"><img alt="PyPI" src="https://img.shields.io/pypi/v/tdcv2?label=pypi"></a>
  <a href="https://crates.io/crates/tdcv2"><img alt="crates.io" src="https://img.shields.io/crates/v/tdcv2"></a>
  <a href="https://www.nuget.org/packages/Tdcv2.Cli"><img alt="NuGet" src="https://img.shields.io/nuget/v/Tdcv2.Cli?label=nuget"></a>
  <a href="https://central.sonatype.com/artifact/io.github.nickliapin/tdcv2"><img alt="Maven Central" src="https://img.shields.io/maven-metadata/v?metadataUrl=https%3A%2F%2Frepo1.maven.org%2Fmaven2%2Fio%2Fgithub%2Fnickliapin%2Ftdcv2%2Fmaven-metadata.xml&label=maven-central"></a>
  <a href="https://github.com/NickLiapin/tdcv2/actions/workflows/five-ways.yml"><img alt="Las cinco implementaciones coinciden" src="https://github.com/NickLiapin/tdcv2/actions/workflows/five-ways.yml/badge.svg"></a>
  <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/license-MIT-blue"></a>
</p>

<p align="center">
  <a href="https://nickliapin.github.io/tdcv2/es/docs/intro"><b>Documentación</b></a> ·
  <a href="https://nickliapin.github.io/tdcv2/es/docs/getting-started/installation">Instalación</a> ·
  <a href="https://nickliapin.github.io/tdcv2/es/docs/getting-started/ways-to-use">Formas de usar</a> ·
  <a href="https://nickliapin.github.io/tdcv2/es/docs/generators/overview">Generadores</a>
</p>

TDC sirve para datos de prueba, bases de demostración, pruebas de carga y datos de
entrenamiento: en cualquier sitio donde una fila de valores aleatorios que se contradicen es
peor que no tener datos.

## Tres pasos: empiece como con Faker y avance cuando lo necesite

Es un solo motor y un solo conjunto de datos. Lo que cambia es cuánto describe usted antes de
obtener una respuesta. Puede quedarse en el primer paso.

### 1. Un valor, sin configuración, como Faker

Importe el paquete, llame a una dirección y obtenga una cadena:

```typescript
import { tdc } from "tdcv2";

tdc.person.lastName(); // un apellido distinto en cada ejecución

// …o fije una semilla, y los mismos valores vuelven siempre:
const demo = tdc.seed("demo");

demo.person.lastName(); // 'Harris'
demo.person.female.firstName(); // 'Crystal'
demo.country.usa.geo.city(); // 'Lincoln'
demo.commerce.department(); // 'Furniture'
demo.gen.number("18..80"); // '66'
demo.person.lastName.many(3); // [ 'Hall', 'Matthews', 'Mathews' ]
```

Lo mismo desde Python: `from tdcv2 import tdc`, y después las mismas llamadas con los mismos
resultados.

No hay configuración ni archivos que escribir: los datos vienen con el paquete. La semilla da
los mismos valores en los cinco lenguajes, así que una prueba que falla con datos generados
vuelve a fallar igual cuando usted la repite. [Quick API](https://nickliapin.github.io/tdcv2/es/docs/getting-started/quick-api) cubre
el resto de este paso.

### 2. Una configuración, cuando los campos deben concordar

En cuanto dos campos tienen que coincidir, como un nombre y un sexo o una ciudad y su país,
las llamadas sueltas no bastan. Entonces se describe la fila entera. `customers.tdc` parece
XML, pero es el formato propio de TDC:

```xml
<tdc>
  <env count="1000" seed="acme">
    <before><line><data>id,name,email,gender,plan</data></line></before>

    <sequence name="Id"><gen type="increment" value="1"/></sequence>
    <sequence name="Gender"><gen type="text" value="Female,Male" percent="60,40"/></sequence>
    <switch name="First" on="Gender">
      <case is="Female"><gen type="template" value="person.female.firstName"/></case>
      <case is="Male"><gen type="template" value="person.male.firstName"/></case>
    </switch>
    <sequence name="Last"><gen type="template" value="person.lastName"/></sequence>
    <sequence name="Plan"><gen type="text" value="free,pro" percent="80,20"/></sequence>
  </env>
  <block>
    <line>
      <data>${{Id}},${{First}} ${{Last}},</data>
      <data>${{First|lower}}.${{Last|lower}}@example.com,${{Gender}},${{Plan}}</data>
    </line>
  </block>
</tdc>
```

Cada `<sequence>` es una columna. `<switch>` elige el generador de una columna según el valor
de otra, así que una fila femenina toma el nombre de la lista de nombres femeninos.
`person.female.firstName` es una dirección en los datos en inglés que vienen con el paquete.
`<before>` escribe la cabecera una vez, y `<block>` dispone cada fila: `${{First}}` inserta una
columna y `${{First|lower}}` la inserta en minúsculas.

```bash
npx tdcv2 customers.tdc -o customers.csv
```

```
id,name,email,gender,plan
1,Alexander Reed,alexander.reed@example.com,Male,pro
2,Kimberly Moss,kimberly.moss@example.com,Female,free
3,Albert Schmidt,albert.schmidt@example.com,Male,free
4,Max Ortega,max.ortega@example.com,Male,free
5,Emily Anderson,emily.anderson@example.com,Female,free
…
```

Cada nombre coincide con el sexo de su fila, y cada correo se forma con el nombre de esa
fila. Las proporciones son exactas, no aproximadas:

```bash
cut -d, -f4 customers.csv | tail -n +2 | sort | uniq -c
```

```
 600 Female
 400 Male
```

Ejecútelo mañana, en otra máquina o con `pip install tdcv2` en lugar de npm. Con la misma
semilla y la misma versión de TDC, el archivo es el mismo, byte a byte. Cambie el `<block>`
por uno que escriba `INSERT INTO customers …`, y las mismas filas salen como SQL.
[Formatos de salida](https://nickliapin.github.io/tdcv2/es/docs/guides/output-formats) muestra JSON, SQL y otros.

### 3. La misma configuración desde el código

Una fila llega como sus columnas. La línea CSV de arriba es solo cómo las dispone `<block>`, y
cada valor es texto. Desde Python:

```python
from tdcv2 import TDC

rows = list(TDC("customers.tdc"))
rows[0]  # {'Id': '1', 'Gender': 'Male', 'First': 'Alexander', 'Last': 'Reed', 'Plan': 'pro'}
```

Desde TypeScript:

```typescript
import { TDC } from "tdcv2";

const rows = new TDC({ configFile: "customers.tdc" }).toArray();
rows[0]; // { Id: '1', Gender: 'Male', First: 'Alexander', Last: 'Reed', Plan: 'pro' }
```

<details>
<summary>Lo mismo en Java, C# y Rust</summary>

```java
List<TDC.Row> rows = new TDC("customers.tdc").toArray();
rows.get(0); // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
```

```csharp
var rows = new Tdc("customers.tdc").ToArray();
Console.WriteLine(rows[0]); // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
```

```rust
let data = tdcv2::Tdc::from_file("customers.tdc")?;
data.get_at(0).unwrap().get("First"); // Some("Alexander")
```

</details>

La configuración también puede ir dentro del código como texto, sin ningún archivo al
lado:

```typescript
import { TDC } from "tdcv2";

const users = new TDC({
  configString: `
<tdc>
  <env count="4" seed="demo">
    <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <switch name="Name" on="Gender">
      <case is="Male"><gen type="template" value="person.male.firstName"/></case>
      <case is="Female"><gen type="template" value="person.female.firstName"/></case>
    </switch>
    <sequence name="Age"><gen type="number" value="18..65"/></sequence>
  </env>
  <block><line><data>\${{Gender}},\${{Name}},\${{Age}}</data></line></block>
</tdc>`,
});

users.toArray();
// [ { Gender: 'Male',   Name: 'Adolfo',   Age: '59' },
//   { Gender: 'Male',   Name: 'Timothy',  Age: '18' },
//   { Gender: 'Male',   Name: 'William',  Age: '53' },
//   { Gender: 'Female', Name: 'Diana',    Age: '24' } ]
```

Dentro de una plantilla literal de JavaScript, escriba `\${{` en lugar de `${{`. Si no,
JavaScript lee `${…}` como su propio marcador. [Formas de usar TDC](https://nickliapin.github.io/tdcv2/es/docs/getting-started/ways-to-use) muestra esta y
todas las demás formas en los cinco lenguajes: la línea de comandos, filas como objetos,
el tamaño y la semilla desde el código, y pruebas.

## Por qué TDC

- **Campos que concuerdan.** Una columna puede depender de otra: un nombre del sexo, una
  ciudad del país, un diagnóstico de la edad. Faker produce cada campo por separado, así que
  mantener una fila coherente es código que usted escribe.
- **Proporciones exactas.** `percent="60,40"` sobre 1000 filas da 600 y 400 en cada
  ejecución, y sobre 20 filas da 12 y 8: cada 10 filas llevan exactamente 6 y 4. Proporciones
  como `37,63` son exactas en cada 100 filas y se desvían una o dos filas dentro de ellas. Las
  proporciones se anidan: un 30 % dentro de las filas masculinas es exacto en cada 10 filas
  masculinas.
- **El mismo archivo, siempre.** La semilla fija cada valor. Las cinco implementaciones
  producen bytes idénticos, y un conjunto de pruebas compartido en
  [`fixtures/cross-language/`](fixtures/cross-language/) lo comprueba en cada cambio. Un
  archivo hecho en Python coincide con uno hecho en Java.
- **Datos de referencia de países reales.** Nombres, direcciones y más en 95 idiomas.
  Teléfonos y festivos de 198 países. En 112 de ellos, los documentos de identidad, los
  números fiscales o los IBAN llevan dígitos de control calculados con el algoritmo oficial,
  así que pasan la validación.
- **Cualquier formato de salida.** Usted dispone la salida: una cabecera, las filas y un pie.
  Las mismas filas pueden ser CSV, JSON, inserciones SQL, mensajes HL7 o cualquier formato de
  texto que usted defina. Parquet viene incluido.
- **Millones de filas con memoria constante.** En la mayoría de las configuraciones, el motor
  escribe las filas en disco a medida que las genera, y la memoria no crece con el número de
  filas. El trabajo se reparte entre los núcleos de la CPU: con el paquete de npm, un millón
  de filas de seis columnas tarda unos 2,4 segundos en una máquina de 12 núcleos.
  [Salidas grandes](https://nickliapin.github.io/tdcv2/es/docs/guides/large-outputs) tiene las mediciones.

## Dibuje la forma de sus datos

La dispersión suele ser un número: más o menos tanto. En TDC se puede dibujar. Dibuje dos
bordes, y los datos caen entre ellos:

```xml
<gen type="pattern"
     upper="0,85 25,75 50,64 75,77 100,87"
     lower="0,35 25,45 50,46 75,33 100,13"
     y_range="0..100"/>
```

<p align="center"><img src=".github/assets/corridor.svg" alt="Trescientas filas dentro de un corredor dibujado: donde se estrecha, los puntos se apiñan; donde se ensancha, se dispersan" width="100%"></p>

Trescientas filas dentro de un corredor dibujado, con el número de fila en horizontal. Donde
el corredor se estrecha, los puntos se apiñan; donde se ensancha, también lo hace la
dispersión. La dispersión no es un número: está dibujada y cambia a lo largo de la ejecución.
Un sensor cuya media se mantiene mientras sus lecturas se dispersan más a medida que una pieza
se desgasta es simplemente un corredor que se ensancha hacia el final.

En lugar de puntos, puede dar una imagen: un PNG o un SVG con una curva o una banda.
[Cómo lee un dibujo el generador de patrones](https://nickliapin.github.io/tdcv2/es/docs/generators/pattern).

## Otras cosas que de otro modo haría a mano

- [**Filas que se comprueban solas.**](https://nickliapin.github.io/tdcv2/es/docs/constructs/self-checking)
  `<assert each="Amount > 0" says="every amount is positive"/>` detiene la ejecución en la
  primera fila que incumple la regla y nombra esa fila.
- [**Valores ausentes a propósito.**](https://nickliapin.github.io/tdcv2/es/docs/guides/missing-data) Deje en blanco una parte de una
  columna al azar, o solo donde otra columna lo indique.
- [**Series temporales.**](https://nickliapin.github.io/tdcv2/es/docs/generators/timeseries) Una tendencia, varias estaciones
  superpuestas y un ruido en el que cada valor se apoya en los anteriores.
- [**Una muestra real como distribución.**](https://nickliapin.github.io/tdcv2/es/docs/generators/file) Mil importes registrados se
  convierten en un millón de filas con la misma distribución, en lugar de los mismos mil
  valores repetidos.
- [**Valores de su propio servicio.**](https://nickliapin.github.io/tdcv2/es/docs/generators/http) Una columna puede llamar a un
  endpoint HTTP, por lotes.

## Instalación

| Registro      | Comando                                                                              |
| :------------ | :----------------------------------------------------------------------------------- |
| npm           | `npm install -D tdcv2`, después `npx tdcv2 …`                                        |
| PyPI          | `pip install tdcv2`                                                                  |
| crates.io     | `cargo install tdcv2`                                                                |
| NuGet         | `dotnet tool install -g Tdcv2.Cli`                                                   |
| Maven Central | biblioteca `io.github.nickliapin:tdcv2`, línea de comandos `tdcv2-<version>-cli.jar` |

Entornos: Node 22.22.2+ en la línea 22, 24.15+ en la línea 24, o 26+, Python 3.10+, Rust 1.82+, .NET 6+, Java 17+.

`tdcv2 init` escribe la configuración del proyecto, `tdcv2.config.json`, y tres ejemplos completos en
`tdcv2-examples/`. Los datos en inglés vienen con cada paquete. `tdcv2 pack add <idioma o
país>`, por ejemplo `tdcv2 pack add germany`, descarga el resto del registro público de
paquetes del proyecto. [Instalación](https://nickliapin.github.io/tdcv2/es/docs/getting-started/installation) tiene los pasos exactos
para cada lenguaje de programación, y la [referencia de la línea de comandos](https://nickliapin.github.io/tdcv2/es/docs/reference/cli)
lista todas las opciones.

El paquete se llama `tdcv2` porque el nombre `tdc` ya estaba ocupado en npm y PyPI. El
lenguaje se llama TDC, y el paquete conservará el nombre `tdcv2` después de la 1.0.

TDC está en la versión 0.x. Una versión nueva puede cambiar los valores que da una semilla, y
el [CHANGELOG](CHANGELOG.md) indica cuándo ocurre y qué hacer.

## Para leer más

- [Documentación](https://nickliapin.github.io/tdcv2/es/docs/intro) en español, [inglés](https://nickliapin.github.io/tdcv2/docs/intro)
  y [ruso](https://nickliapin.github.io/tdcv2/ru/docs/intro). Las mismas páginas están en
  [`docs/`](docs/) para leerlas en GitHub o sin conexión.
- [Looking for lateral movement with a neural network trained on synthetic data](https://habr.com/en/articles/1081090/),
  en inglés: un modelo de seguridad de redes entrenado con datos de TDC, con las mediciones y
  las ejecuciones que fallaron.
- Una serie de artículos en Habr, por ahora solo en ruso:
  [campos que concuerdan](https://habr.com/ru/articles/1069220/) ·
  [cualquier formato de salida](https://habr.com/ru/articles/1072808/) ·
  [datos de referencia](https://habr.com/ru/articles/1075068/) ·
  [la forma de los datos dibujada](https://habr.com/ru/articles/1076248/) ·
  [generar con una expresión regular](https://habr.com/ru/articles/1101688/) ·
  [datos sintéticos con respuesta conocida](https://habr.com/ru/articles/1103580/) ·
  [valores de su propio servicio](https://habr.com/ru/articles/1112966/).

## Contribuir

[CONTRIBUTING.md](CONTRIBUTING.md) describe la estructura del repositorio, cómo se mantienen
de acuerdo las cinco implementaciones y las reglas que sigue cada cambio.

## Licencia

[MIT](LICENSE). Copyright (c) 2026 Nikolai Liapin.
