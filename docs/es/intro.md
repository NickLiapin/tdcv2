<a name="top"></a>

[English](../intro.md#top) · [Русский](../ru/intro.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/intro)**

**[Contenido](./README.md#top)** · Siguiente: [Instalación](./getting-started/installation.md#top) →

---

# TDC — The Data Constructor

**Un generador de datos de prueba sintéticos. Los campos de una fila concuerdan entre sí,
las proporciones son exactas y cada ejecución da el mismo archivo.** Describa las filas en una
configuración breve y obtenga CSV, JSON, SQL, HL7, Parquet o cualquier formato de texto que
usted defina. Una misma configuración da el mismo resultado en TypeScript, Python, Java, C# y
Rust.

TDC sirve para datos de prueba, bases de demostración, pruebas de carga y datos de
entrenamiento: en cualquier sitio donde una fila de valores aleatorios que se contradicen es
peor que no tener datos.

> [!IMPORTANT]
> **Sobre esta documentación**
>
> Cubre TDC **0.7.0**, última actualización **24 de diciembre de 2026** — la fecha del
> cambio más reciente en cualquier página, no la fecha en que se compiló este sitio.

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
vuelve a fallar igual cuando usted la repite. [Quick API](getting-started/quick-api.md#top) cubre
el resto de este paso.

### 2. Una configuración, cuando los campos deben concordar

En cuanto dos campos tienen que coincidir, como un nombre y un sexo o una ciudad y su país,
las llamadas sueltas no bastan. Entonces se describe la fila entera:

```xml title="customers.tdc"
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
`<before>` escribe la cabecera una vez, y `<block>` dispone cada fila: `${{First}}` inserta
una columna y `${{First|lower}}` la inserta en minúsculas.

`tdcv2 customers.tdc (las primeras 5 de 1000 filas)`

```
id,name,email,gender,plan
1,Alexander Reed,alexander.reed@example.com,Male,pro
2,Kimberly Moss,kimberly.moss@example.com,Female,free
3,Albert Schmidt,albert.schmidt@example.com,Male,free
4,Max Ortega,max.ortega@example.com,Male,free
5,Emily Anderson,emily.anderson@example.com,Female,free
```

Cada nombre coincide con el sexo de su fila, y cada correo se forma con el nombre de esa
fila. Las proporciones son exactas, no aproximadas. Escriba la ejecución en un archivo con
`npx tdcv2 customers.tdc -o customers.csv` y cuente:

```bash
cut -d, -f4 customers.csv | tail -n +2 | sort | uniq -c
```

```
 600 Female
 400 Male
```

`percent="60,40"` sobre 1000 filas da 600 y 400 en cada ejecución: TDC reparte exactamente
6 y 4 en cada 10 filas, en lugar de depender de sorteos aleatorios independientes. Cambie el
`<block>`, y las mismas filas salen como [CSV, JSON, SQL u otro formato](guides/output-formats.md#top).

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
JavaScript lee `${…}` como su propio marcador. [Formas de usar TDC](getting-started/ways-to-use.md#top) muestra esta y
todas las demás formas en los cinco lenguajes: la línea de comandos, filas como objetos,
el tamaño y la semilla desde el código, y pruebas.

## Las dependencias se pueden anidar

Supongamos que la mitad de los hombres tiene coche, y tres cuartas partes de las mujeres.
Añada dos secuencias a `customers.tdc`; el resto de la configuración no cambia:

```xml
<sequence name="MaleCar" parent="Gender.Male"><gen type="text" value="yes,no" percent="50,50"/></sequence>
<sequence name="FemaleCar" parent="Gender.Female"><gen type="text" value="yes,no" percent="75,25"/></sequence>
```

Una secuencia hija produce un valor solo en las filas de la rama de su padre, así que las dos
juntas, `${{MaleCar}}${{FemaleCar}}`, dan una respuesta por fila. Con esa respuesta como
sexta columna, cuente por sexo y coche:

```bash
cut -d, -f4,6 customers.csv | tail -n +2 | sort | uniq -c
```

```
 150 Female,no
 450 Female,yes
 200 Male,no
 200 Male,yes
```

Cada porcentaje se aplica dentro de su grupo padre: exactamente 200 de los 400 hombres y 450 de
las 600 mujeres. Las demás columnas no cambian ni un byte. Las dependencias se pueden [anidar
hasta la profundidad](guides/hierarchical-dependencies.md#top) que requiera su modelo de datos.

## Las salidas de ejemplo son ilustrativas

TDC produce una salida determinista para una semilla y una versión del núcleo dadas. Como
el motor sigue evolucionando, los nombres y números que produce la versión actual pueden
diferir de los mostrados aquí.

Lo importante es el comportamiento —en este ejemplo, el reparto exacto de 60/40— y no una
coincidencia byte por byte con la salida de arriba.

## El problema de los campos independientes

Cuando los campos se generan de forma independiente, cada valor puede ser válido por
separado mientras el registro que forman es inválido en conjunto. En la práctica, esto
produce varios tipos de problemas:

- Una paciente generada es mujer de 34 años, pero se le asigna «hiperplasia prostática
  benigna»: un diagnóstico que contradice los datos demográficos del mismo registro. El
  fallo parece un error de la aplicación hasta que alguien revisa el fixture.
- Un generador con semilla fija crea un millón de pedidos emparejando ciudades y países al
  azar. El validador de direcciones rechaza un tercio, así que la prueba de carga mide la
  ruta de error en lugar de la funcionalidad.
- Una prueba falla en CI. Al reintentarla, el generador produce datos distintos y la prueba
  pasa. No hay forma de saber si el error se corrigió de verdad.

Los campos generados de forma independiente no tienen contexto compartido.

![](../img/intro/flat-vs-linked.svg)

*Las mismas tres fuentes, conectadas de dos maneras distintas.*

- **A** — tres fuentes, cada una con valores de todos los grupos
- **B** — los registros que resultan: cada campo se sorteó por su cuenta, así que nada concuerda dentro de una fila
- **C** — una fuente inicia el registro
- **D** — cada campo posterior se sortea de lo que eligió el anterior, así que la fila concuerda consigo misma

## Cómo lo resuelve TDC

Una secuencia puede referirse a una rama del padre. A partir de ahí sortea únicamente
entre los datos disponibles en la rama elegida para la fila actual.

Una vez que a una fila le toca `Female`, TDC no sortea de las listas masculinas para
filtrar el resultado después. Esas listas son inalcanzables desde la rama elegida.

![](../img/intro/dependency-tree.svg)

*Los números son los tamaños de las listas médicas en inglés.*

- **A** — un registro en construcción
- **B** — la rama en la que cae
- **C** — la lista que solo esa rama alcanza: 36 cuadros específicos de mujeres, 30 de hombres
- **D** — la lista que comparten ambas ramas: 180 cuadros que puede tener cualquiera
- **E** — la arista que no puede existir, porque un registro nunca sale de su rama

Todo lo demás en esta documentación se apoya en este mecanismo.

## Esto no es XML

Si lee el siguiente ejemplo antes que esta frase, supondrá que está viendo XML. No lo es.
**TDC es su propio formato.** Toma la forma de las etiquetas entre ángulos porque esa
forma se lee bien para cosas anidadas con nombre, y ahí termina el parecido. Ningún
analizador XML lee un archivo `.tdc`, y ninguna regla de XML se le aplica.

Lo que se espera de XML y **no** hay aquí:

| XML tiene                             | TDC                                                                                       |
| :------------------------------------ | :---------------------------------------------------------------------------------------- |
| entidades — `&lt;` pasa a ser `<`     | **nada se expande.** `&lt;` son cuatro caracteres. Escriba `<`                            |
| espacios de nombres, `xmlns:`         | no existe tal concepto                                                                    |
| un DTD o un XSD contra el que validar | valida el propio motor, con sus reglas                                                    |
| `<![CDATA[…]]>`                       | no hace falta: `<data>` ya guarda texto crudo                                             |
| `<?xml …?>`                           | se tolera y se ignora                                                                     |
| `<!DOCTYPE …>`                        | un error de análisis                                                                      |
| el valor de un atributo es solo texto | el valor de un atributo es una **expresión TDC**: `if="Age >= 18"` se analiza y se evalúa |

Los `<` y `>` que escriba dentro de `<data>` son caracteres corrientes y así se quedan,
que es justo lo que permite a una configuración emitir JSON, SQL o HTML sin pelear con
una capa de escapado.

> [!NOTE]
> **Por qué los ejemplos dicen `xml`**
>
>
> Los bloques de código de este sitio llevan la etiqueta `xml` para que el navegador
> coloree etiquetas y atributos: es la conjetura de un resaltador de sintaxis, no una
> afirmación sobre el formato.
>
> En su propio editor tiene lo de verdad: una gramática de TDC y un servidor de lenguaje con
> revisión de errores en vivo, autocompletado y navegación. Vea
> [Soporte del editor](getting-started/editor-support.md#top).
>

## Qué hace TDC

- **Reparto determinista.** [`percent="60,40"`](reference/attributes.md#top) reparte
  exactamente 6 y 4 en cada 10 filas, en lugar de depender de sorteos independientes,
  y una ejecución corta es el comienzo de una larga.

- **[Dependencias jerárquicas](guides/hierarchical-dependencies.md#top).** Un campo puede
  depender del valor de su padre, con dependencias anidadas a la profundidad que haga
  falta.

- **[Campos relacionados coherentes](guides/coherent-data.md#top).** Valores relacionados
  —como el nombre de un producto, su precio y su categoría— pueden salir de la misma fila
  de origen.

- **[Un reparto que existe antes que las filas](pools/overview.md#top).** Un `<pool>` construye
  un mundo pequeño una sola vez — clínicas, y luego médicos que trabajan en una de ellas — y
  cada fila toma un miembro entero. Así, este médico está en esa clínica en todas las filas
  que lo mencionan. Y `filter=` mantiene unida una fila: la enfermera de este paciente
  trabaja donde trabaja su médico.

- **[Valores únicos](constructs/unique-values.md#top).** Los valores se pueden generar sin
  duplicados dentro de una columna.

- **[Fuentes de datos externas](guides/files-and-csv.md#top).** Valores sueltos o filas
  enlazadas completas se pueden leer de sus propias fuentes.

- **[Una columna que sigue a otra](generators/formula.md#top).** Un peso que sigue a una
  estatura, un total que sigue a un precio y una cantidad, una intensidad guiada por el
  tráfico de al lado. `<gen type="formula" expr="…">` calcula una columna a partir de las
  demás de su fila, y un [parámetro de
  distribución](guides/statistical-distributions.md#un-parámetro-puede-seguir-a-otra-columna)
  también puede ser una expresión. De columnas independientes un modelo no puede aprender
  nada; estas se mueven juntas.

- **[La forma de una muestra real](generators/file.md#readquantile--una-muestra-medida-como-distribución).**
  `read="quantile"` trata su archivo de mediciones como una distribución y no como una
  bolsa de valores, así que mil importes registrados se estiran a un millón de filas sin
  convertirse en un peine de mil repeticiones. `sample="exact"` reproduce la muestra sin
  ruido de muestreo alguno.

- **[Formatos de salida flexibles](guides/output-formats.md#top).** Genere CSV, JSON, SQL,
  YAML o un formato propio.

- **[Conjuntos grandes](guides/large-outputs.md#top).** Transmita millones de filas sin
  mantener todo el conjunto en memoria.

- **[Paquetes de locale y de país](data-packs/overview.md#top).** Nombres, direcciones,
  registros médicos y documentos en 95 idiomas, y teléfonos y festivos de
  198 países. En 117 de ellos, los documentos de
  identidad, los números fiscales o los IBAN llevan dígitos de control calculados con el
  algoritmo oficial.

## Dónde se usa TDC

- **Automatización de pruebas.** Generar fixtures coherentes dentro del registro e incluir
  la semilla en un informe de error para reproducir exactamente el conjunto de datos en el
  que falló una prueba. TDC está disponible como [librería](bindings/typescript.md#top) y
  como [herramienta de línea de comandos](reference/cli.md#top), así que las pruebas pueden
  consumir las filas generadas directamente en lugar de depender de archivos de fixtures
  que hay que mantener sincronizados:

```typescript
import { test, expect } from "@playwright/test";
import { TDC } from "tdcv2";

const users = new TDC({ configFile: "users.tdc" }).toArray();

for (const user of users) {
  test(`sign up ${String(user.Name)}`, async ({ page }) => {
    await page.goto("/signup");
    await page.fill("#name", String(user.Name));
    await page.fill("#age", String(user.Age));
    await page.click("#submit");
    await expect(page.getByText("Welcome")).toBeVisible();
  });
}
```

- **Pruebas de carga y rendimiento.** La salida se transmite en lugar de mantenerse
  entera en memoria, así que los conjuntos grandes no necesitan caber en la RAM.

- **Desarrollo.** Cree entornos de demostración, entornos de pruebas y scripts de carga
  inicial con datos coherentes que se reproducen exactamente.

- **Investigación y trabajo con datos.** Construya conjuntos sintéticos con proporciones
  controladas sin recurrir a datos de producción.

## Cuándo no usar TDC

- **Necesita una copia sintética de una base de producción.** TDC inventa datos
  plausibles; no aprende la distribución conjunta de sus tablas de producción. Ese es otro
  problema.

- **Necesita anonimizar datos de producción.** TDC genera registros nuevos; no enmascara
  ni transforma los existentes.

- **Necesita un fixture fijo de cinco filas.** Para un conjunto de unos pocos registros
  estáticos, escribir los datos directamente en JSON suele ser más simple.

- **Necesita generar carga.** TDC produce los datos de prueba; herramientas como k6,
  JMeter y Locust generan y envían las peticiones.

## Disponibilidad

Las cinco están publicadas. Un mismo número de versión significa el mismo
motor: las cinco están sujetas a un único contrato por un conjunto compartido de
fixtures, así que una misma versión desde cualquier registro produce los mismos bytes para la
misma configuración y la misma semilla.

| Implementación                            | Registro      | Instalación                  | Versión              |
| :---------------------------------------- | :------------ | :--------------------------- | :------------------- |
| **[TypeScript](bindings/typescript.md#top)** | npm           | `npm i tdcv2`                | 0.7.0      |
| **[Python](bindings/python.md#top)**         | PyPI          | `pip install tdcv2`          | 0.7.0      |
| **[Rust](bindings/rust.md#top)**             | crates.io     | `cargo add tdcv2`            | 0.7.0      |
| **[C#](bindings/csharp.md#top)**             | NuGet         | `dotnet add package Tdcv2`   | 0.7.0      |
| **[Java](bindings/java.md#top)**             | Maven Central | `io.github.nickliapin:tdcv2` | 0.7.0 |

Cada paquete publicado lleva un juego inicial de paquetes de datos, así que funciona sin
instalar nada más; los otros 95 idiomas y 198 paquetes de país están
[a una descarga](data-packs/installing-packs.md#top).

## TDC y `tdcv2` — dos nombres

**TDC** es el lenguaje: lo que contiene un archivo `.tdc`, a lo que se refieren los
códigos del tipo `TDC001` en los mensajes de error, y lo que enseña esta
documentación.

**`tdcv2`** es el paquete y el comando que lo ejecutan — `npm install tdcv2`,
`pip install tdcv2`, `npx tdcv2 …`. El `v2` está ahí por una razón aburrida:
`tdc` ya estaba ocupado en npm y PyPI por paquetes ajenos. No es la versión del
lenguaje y no cambia cuando cambia la versión: en 1.0 el paquete se seguirá
llamando `tdcv2`.

## Por dónde empezar

- **[Instalación](getting-started/installation.md#top)** — requisitos y cómo ejecutar una configuración.
- **[Su primer conjunto de datos](getting-started/first-data.md#top)** — un recorrido breve.
- **[Formas de usar TDC](getting-started/ways-to-use.md#top)** — desde la línea de comandos o
  desde el código en cualquiera de los cinco lenguajes, con la configuración en un archivo
  o en un texto.

> [!NOTE]
> Esta documentación describe lo que está implementado en la versión actual. Lo que sigue en
> desarrollo se señala allí donde aparece.

---

**[Contenido](./README.md#top)** · Siguiente: [Instalación](./getting-started/installation.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/intro)**
