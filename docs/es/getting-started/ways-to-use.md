<a name="top"></a>

[English](../../getting-started/ways-to-use.md#top) · [Русский](../../ru/getting-started/ways-to-use.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/getting-started/ways-to-use)**

← Anterior: [Instalación](./installation.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Quick API — un valor a la vez](./quick-api.md#top) →

---

# Formas de usar TDC

TDC es ante todo una biblioteca. Llamada desde el código, una ejecución le da filas como
objetos de su propio lenguaje, no un archivo. Escribir un archivo es solo una de las cosas
que puede hacer con esas filas.

Todos los ejemplos de esta página leen la misma configuración, `customers.tdc` de la
[introducción](../intro.md#top): 1000 clientes, cada uno con un género, un nombre que
corresponde a ese género, un apellido y un plan. Con la misma semilla, los cinco lenguajes
obtienen de ella las mismas filas.

<details>
<summary>customers.tdc</summary>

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

</details>

## Un valor, sin configuración

Cuando los campos no tienen que concordar entre sí, no necesita una configuración. Pida
un valor:

#### TypeScript

```typescript
import { tdc } from "tdcv2";

tdc.person.lastName(); // Harris
```

#### Python

```python
from tdcv2 import tdc

tdc.person.lastName()  # Harris
```

#### Java

```java
import io.github.nickliapin.tdc.quick.Quick;

Quick tdc = Quick.tdc();
tdc.get("person.lastName");  // Harris
```

#### C#

```csharp
using Tdcv2.Quick;

dynamic tdc = Quick.Tdc;
tdc.person.lastName();  // Harris
```

#### Rust

```rust
use tdcv2::quick::Quick;

let mut tdc = Quick::new();
tdc.get("person.lastName")?;  // Harris
```

[Quick API](quick-api.md#top) enumera todo lo que puede pedir.

## Desde la línea de comandos

El comando lee la configuración y escribe las filas como texto, dispuestas por el `<block>`:

```bash
npx tdcv2 customers.tdc                        # las 1000 filas, a la pantalla
npx tdcv2 customers.tdc -o customers.csv       # a un archivo
npx tdcv2 customers.tdc --count 5 --seed demo  # otro tamaño y otra semilla, solo para esta ejecución
npx tdcv2 customers.tdc | head -n 3            # a otro programa
```

`npx` es para el paquete de npm. Después de `pip install`, `cargo install` o
`dotnet tool install`, el comando es simplemente `tdcv2`, y el de Java es
`java -jar tdcv2-0.7.0-cli.jar`. Las opciones son las mismas en los cinco.
[Instalación](installation.md#top) y la [referencia de la CLI](../reference/cli.md#top) cubren
el resto.

## Desde el código: filas como objetos

Cargue la configuración, y cada fila llega como un objeto de su lenguaje, con el nombre
de cada columna como clave. Cada valor es texto. El `<block>` no interviene aquí: describe
la salida de texto, y una fila no tiene disposición.

#### TypeScript

```typescript
import { TDC } from "tdcv2";

const rows = new TDC({ configFile: "customers.tdc" }).toArray();

rows[0];       // { Id: '1', Gender: 'Male', First: 'Alexander', Last: 'Reed', Plan: 'pro' }
rows[0].First; // 'Alexander'
```

#### Python

```python
from tdcv2 import TDC

rows = list(TDC("customers.tdc"))

rows[0]           # {'Id': '1', 'Gender': 'Male', 'First': 'Alexander', 'Last': 'Reed', 'Plan': 'pro'}
rows[0]["First"]  # 'Alexander'
```

#### Java

```java
import io.github.nickliapin.tdc.TDC;
import java.util.List;

List<TDC.Row> rows = new TDC("customers.tdc").toArray();

rows.get(0);               // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
rows.get(0).get("First");  // "Alexander"
```

#### C#

```csharp
using Tdcv2;

var rows = new Tdc("customers.tdc").ToArray();

Console.WriteLine(rows[0]);           // {Id=1, Gender=Male, First=Alexander, Last=Reed, Plan=pro}
Console.WriteLine(rows[0]["First"]);  // Alexander
```

#### Rust

```rust
use tdcv2::Tdc;

let data = Tdc::from_file("customers.tdc")?;
let rows = data.to_array();

rows[0].get("First");  // Some("Alexander")
```

Una columna que no corresponde a una fila, como una declarada con `parent=`, no tiene
valor ahí: `undefined` en TypeScript, `None` en Python y Rust, y `null` en Java y C#.
Nunca es una cadena vacía.

## La configuración dentro del código

Una configuración no tiene que ser un archivo. Pase su texto en su lugar, y la
configuración queda junto al código que la lee. Una prueba escrita así no necesita ningún
archivo al lado.

#### TypeScript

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
JavaScript lee `${…}` como su propio marcador.

#### Python

```python
from tdcv2 import TDC

config = """
<tdc>
  <env count="4" seed="demo">
    <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <switch name="Name" on="Gender">
      <case is="Male"><gen type="template" value="person.male.firstName"/></case>
      <case is="Female"><gen type="template" value="person.female.firstName"/></case>
    </switch>
    <sequence name="Age"><gen type="number" value="18..65"/></sequence>
  </env>
  <block><line><data>${{Gender}},${{Name}},${{Age}}</data></line></block>
</tdc>
"""

TDC(config_string=config).to_array()
# [{'Gender': 'Male', 'Name': 'Adolfo', 'Age': '59'},
#  {'Gender': 'Male', 'Name': 'Timothy', 'Age': '18'},
#  {'Gender': 'Male', 'Name': 'William', 'Age': '53'},
#  {'Gender': 'Female', 'Name': 'Diana', 'Age': '24'}]
```

#### Java

```java
import io.github.nickliapin.tdc.TDC;

String config = """
    <tdc>
      <env count="4" seed="demo">
        <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
        <switch name="Name" on="Gender">
          <case is="Male"><gen type="template" value="person.male.firstName"/></case>
          <case is="Female"><gen type="template" value="person.female.firstName"/></case>
        </switch>
        <sequence name="Age"><gen type="number" value="18..65"/></sequence>
      </env>
      <block><line><data>${{Gender}},${{Name}},${{Age}}</data></line></block>
    </tdc>
    """;

TDC.options().configString(config).build().toArray();
// [{Gender=Male, Name=Adolfo, Age=59}, {Gender=Male, Name=Timothy, Age=18},
//  {Gender=Male, Name=William, Age=53}, {Gender=Female, Name=Diana, Age=24}]
```

#### C#

```csharp
using Tdcv2;

var config = """
    <tdc>
      <env count="4" seed="demo">
        <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
        <switch name="Name" on="Gender">
          <case is="Male"><gen type="template" value="person.male.firstName"/></case>
          <case is="Female"><gen type="template" value="person.female.firstName"/></case>
        </switch>
        <sequence name="Age"><gen type="number" value="18..65"/></sequence>
      </env>
      <block><line><data>${{Gender}},${{Name}},${{Age}}</data></line></block>
    </tdc>
    """;

new Tdc(new Tdc.Options { ConfigString = config }).ToArray();
// {Gender=Male, Name=Adolfo, Age=59}, {Gender=Male, Name=Timothy, Age=18},
// {Gender=Male, Name=William, Age=53}, {Gender=Female, Name=Diana, Age=24}
```

La cadena sin procesar `"""` requiere C# 11, el valor predeterminado a partir del SDK de .NET 7.

#### Rust

```rust
use tdcv2::Tdc;

let config = r#"
<tdc>
  <env count="4" seed="demo">
    <sequence name="Gender"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <switch name="Name" on="Gender">
      <case is="Male"><gen type="template" value="person.male.firstName"/></case>
      <case is="Female"><gen type="template" value="person.female.firstName"/></case>
    </switch>
    <sequence name="Age"><gen type="number" value="18..65"/></sequence>
  </env>
  <block><line><data>${{Gender}},${{Name}},${{Age}}</data></line></block>
</tdc>"#;

let users = Tdc::from_string(config)?;
users.get_at(0).unwrap().get("Name");  // Some("Adolfo")
```

Un `src=` relativo en un archivo de configuración se lee desde la carpeta de ese
archivo. Una configuración pasada como texto no tiene carpeta, así que, si la configuración
lee archivos, indique a la ejecución una carpeta base. La página de cada lenguaje nombra la
opción.

## El tamaño y la semilla desde el código

Lo que pasa al crear la ejecución tiene prioridad sobre `<env>`. El mismo archivo puede
dar 5 filas a una prueba unitaria y un millón a una prueba de carga.

#### TypeScript

```typescript
const data = new TDC({ configFile: "customers.tdc", count: 5, seed: "demo" });
```

#### Python

```python
data = TDC("customers.tdc", count=5, seed="demo")
```

#### Java

```java
TDC data = TDC.options().configFile("customers.tdc").count(5).seed("demo").build();
```

#### C#

```csharp
var data = new Tdc(new Tdc.Options { ConfigFile = "customers.tdc", Count = 5, SeedValue = "demo" });
```

#### Rust

```rust
use tdcv2::{Options, Tdc};

let data = Tdc::new(Options {
    config_file: Some("customers.tdc".into()),
    count: Some(5),
    seed: Some("demo".into()),
    ..Options::default()
})?;
```

Una configuración con fechas también acepta el momento que la ejecución trata como
«ahora». Fíjelo en una prueba: sin él, la ejecución lee el reloj, y la misma semilla da
otras fechas mañana. La opción es `now` en TypeScript y Python, `now(…)` en Java,
`NowMillis` en C# y `now_millis` en Rust.

## Qué puede hacer con una ejecución

#### TypeScript

```typescript
const data = new TDC({ configFile: "customers.tdc" });

for (const row of data.iterate()) {
  // una fila a la vez, sin guardar las 1000
}
data.getAt(41);                  // una fila por su posición: el cliente con Id 42
data.count();                    // 1000
data.toString();                 // toda la salida como texto, dispuesta por el <block>
data.writeFile("customers.csv"); // el mismo texto, escrito en un archivo
```

#### Python

```python
data = TDC("customers.tdc")

for row in data:
    ...                              # una fila a la vez, sin guardar las 1000
data[41]                             # una fila por su posición: el cliente con Id 42
len(data)                            # 1000
str(data)                            # toda la salida como texto, dispuesta por el <block>
data.write_file("customers.csv")     # el mismo texto, escrito en un archivo
```

#### Java

```java
TDC data = new TDC("customers.tdc");

for (TDC.Row row : data.iterate()) {
  // una fila a la vez, sin guardar las 1000
}
data.getAt(41);                           // una fila por su posición: el cliente con Id 42
data.count();                             // 1000
data.toString();                          // toda la salida como texto, dispuesta por el <block>
data.writeFile(Path.of("customers.csv")); // el mismo texto, escrito en un archivo
```

#### C#

```csharp
var data = new Tdc("customers.tdc");

foreach (Tdc.Row row in data.Rows())
{
    // una fila a la vez, sin guardar las 1000
}
var row = data[41];               // una fila por su posición: el cliente con Id 42
var count = data.Count;           // 1000
var text = data.ToString();       // toda la salida como texto, dispuesta por el <block>
data.WriteFile("customers.csv");  // el mismo texto, escrito en un archivo
```

#### Rust

```rust
let data = Tdc::from_file("customers.tdc")?;

for row in data.rows() {
    // recorre las filas: la corrida ya está en memoria
}
data.get_at(41);                     // una fila por su posición: el cliente con Id 42
data.count();                        // 1000
data.to_string();                    // toda la salida como texto, dispuesta por el <block>
data.write_file("customers.csv")?;   // el mismo texto, escrito en un archivo
```

Estas llamadas tienen los mismos nombres en los cinco lenguajes, cada uno escrito a la
manera de su lenguaje. [Los mismos nombres en todas partes](../bindings/same-names.md#top)
tiene la tabla completa, incluida la ejecución como columnas en lugar de filas.

## En una prueba

Una fila va directa al código que está probando. En cada pestaña de abajo, cada uno de
los 20 clientes se convierte en un caso de prueba propio. `signUp` representa su código.

#### TypeScript

```typescript
import { test } from "node:test";
import assert from "node:assert/strict";
import { TDC } from "tdcv2";

const customers = new TDC({ configFile: "customers.tdc", count: 20 }).toArray();

for (const customer of customers) {
  test(`signs up ${customer.First} ${customer.Last}`, () => {
    const account = signUp(customer);
    assert.equal(account.plan, customer.Plan);
  });
}
```

#### Python

```python
import pytest
from tdcv2 import TDC

@pytest.mark.parametrize("customer", TDC("customers.tdc", count=20).to_array())
def test_sign_up(customer):
    account = sign_up(customer)
    assert account.plan == customer["Plan"]
```

#### Java

```java
import static org.junit.jupiter.api.Assertions.assertEquals;

import io.github.nickliapin.tdc.TDC;
import java.util.List;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.MethodSource;

class SignUpTest {
  static List<TDC.Row> customers() {
    return TDC.options().configFile("customers.tdc").count(20).build().toArray();
  }

  @ParameterizedTest
  @MethodSource("customers")
  void signsUp(TDC.Row customer) {
    var account = signUp(customer);
    assertEquals(customer.get("Plan"), account.plan());
  }
}
```

#### C#

```csharp
using Tdcv2;
using Xunit;

public class SignUpTests
{
    public static IEnumerable<object[]> Customers() =>
        new Tdc(new Tdc.Options { ConfigFile = "customers.tdc", Count = 20 })
            .Rows()
            .Select(customer => new object[] { customer });

    [Theory]
    [MemberData(nameof(Customers))]
    public void SignsUp(Tdc.Row customer)
    {
        var account = SignUp(customer);
        Assert.Equal(customer["Plan"], account.Plan);
    }
}
```

.NET ejecuta las pruebas desde la carpeta de compilación, así que marque en el archivo
del proyecto que `customers.tdc` se copie allí:
`<None Include="customers.tdc" CopyToOutputDirectory="PreserveNewest" />`.

#### Rust

```rust
use tdcv2::{Options, Tdc};

#[test]
fn every_customer_signs_up() {
    let data = Tdc::new(Options {
        config_file: Some("customers.tdc".into()),
        count: Some(20),
        ..Options::default()
    })
    .unwrap();

    for customer in data.rows() {
        let account = sign_up(&customer);
        assert_eq!(customer.get("Plan"), Some(account.plan.as_str()));
    }
}
```

Rust no tiene pruebas parametrizadas propias, así que una sola prueba recorre las 20 filas.

## Qué sigue

- **[Su primer conjunto de datos](first-data.md#top)** explica paso a paso cómo escribir una configuración desde cero.
- **La página de su lenguaje** tiene todas las opciones:
  [TypeScript](../bindings/typescript.md#top), [Python](../bindings/python.md#top),
  [Java](../bindings/java.md#top), [C#](../bindings/csharp.md#top) y
  [Rust](../bindings/rust.md#top).

---

← Anterior: [Instalación](./installation.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Quick API — un valor a la vez](./quick-api.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/getting-started/ways-to-use)**
