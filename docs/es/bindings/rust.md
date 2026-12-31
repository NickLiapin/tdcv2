<a name="top"></a>

[English](../../bindings/rust.md#top) · [Русский](../../ru/bindings/rust.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/bindings/rust)**

← Anterior: [C#](./csharp.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Los mismos nombres en todas partes](./same-names.md#top) →

---

# Rust

El crate lee la **misma configuración `.tdc`** y, con la misma semilla, produce **la misma
salida** que las implementaciones de TypeScript, Python, Java y C#: byte a byte, en los
tres motores y en Parquet.

Un solo crate: biblioteca y línea de comandos a la vez.

## Cómo obtenerlo

> [!TIP]
> **En crates.io — versión 0.8.0**
>
>
> ```bash
> cargo add tdcv2      # como dependencia
> cargo install tdcv2  # como comando
> ```
>
> El crate **no tiene dependencias**, y los paquetes de datos iniciales van compilados
> dentro del binario, así que un crate instalado no necesita nada más en disco. Vea
> [Instalación](../getting-started/installation.md#top).

## Cómo usarlo

```rust
use tdcv2::Tdc;

let data = Tdc::from_file("users.tdc")?;
println!("{data}");

for row in data.rows() {
    println!("{:?}", row.get("Gender"));
}

data.write_file("users.csv")?;
```

## Registros, no cadenas

El registro es la razón para usar la biblioteca en lugar de la línea de comandos. Una
prueba que verifica `row.get("Gender")` dice lo que quiere decir; la misma prueba
analizando el CSV de vuelta desde una cadena gasta la mayoría de sus líneas en el análisis.

La salida de texto y la salida por registros leen los mismos valores generados, así que
nunca pueden discrepar. La vista por registros ignora `<block>` y las envolturas por
completo: describen un formato de archivo, y un registro no tiene formato.

```rust
use tdcv2::{Options, Tdc};

let data = Tdc::new(Options {
    config_file: Some("users.tdc".into()),
    count: Some(100),                 // sustituye lo declarado en <env>
    seed: Some("test".into()),        // fija la corrida
    ..Options::default()
})?;

let first = data.row(0).unwrap();
println!("{:?}", first.get("Address.city"));   // un campo de una secuencia compuesta
println!("{:?}", first.nested()["Address"]);   // o la dirección entera de una vez
```

Una secuencia que no aplica a un registro devuelve `None`, nunca `Some("")`. Una columna
declarada `parent="Gender.Male"` no tiene valor en un registro femenino, y un vacío
afirmaría que sí lo tiene y que resulta estar en blanco.

## Opciones

|                                 |                                                                                |
| ------------------------------- | ------------------------------------------------------------------------------ |
| `config_file` / `config_string` | Exactamente uno de los dos                                                     |
| `count`, `seed`, `locale`       | Sustituyen lo declarado en `<env>`                                             |
| `engine`                        | Fuerza el motor 1, 2 o 3 en vez de dejar que la configuración decida           |
| `now_millis`                    | Fija el reloj, para que una prueba sobre fechas no caduque de un día para otro |
| `packs_dir`, `data_paths`       | Dónde se buscan los packs y las fuentes `@data/…`                              |
| `base_dir`                      | La carpeta a la que pertenece la configuración: desde ella se lee un `src=` relativo y desde ella se busca el `tdcv2.config.json` del proyecto. Si no se indica, la carpeta del archivo de configuración o la de trabajo |

## Una corrida más grande que la memoria

Un `Tdc` es la corrida terminada: `Tdc::new` y `Tdc::from_file` construyen todos los registros
y los mantienen en memoria, y `rows()` recorre lo que ya está ahí. Para escribir un archivo sin
sostener la corrida entera, parta de un plan:

```rust
use std::path::Path;
use tdcv2::{Options, Tdc};

let plan = Tdc::plan(Options {
    config_file: Some("users.tdc".into()),
    ..Options::default()
})?;

if let Some(warning) = plan.preflight(false) {
    eprintln!("{}", warning.message);
}
if !plan.write_streaming(Path::new("users.csv"))? {
    plan.build()?.write_file("users.csv")?;
}
```

`write_streaming` mantiene un registro a la vez. Devuelve `false` cuando la corrida no se puede
transmitir — un archivo Parquet o una configuración que corre en memoria — y entonces la última
línea la construye. `preflight` recibe un argumento: si toda la salida se va a sostener como una
sola cadena. Preguntado al plan, responde antes de construir nada; preguntado a un `Tdc`,
después. El comando `tdcv2` transmite por su cuenta.

## Configuraciones rechazadas y advertencias

Una configuración rechazada vuelve como `TdcError::Refused`, que lleva los diagnósticos **y**
el fuente al que apuntan, de modo que quien llama puede mostrar la línea con el error en
lugar de solo citar el mensaje. `diagnostics()` en una corrida exitosa lleva aquello de lo
que se advirtió sin llegar a rechazar. `seed()` informa si la semilla fue inventada: una
corrida sin semilla no es reproducible, que casi nunca es lo que se quería.

## Un valor sin configuración

`Quick` sortea un solo valor desde los mismos paquetes de datos que lee una
configuración: sin archivo, sin `<env>`, una llamada.

```rust
use tdcv2::quick::Quick;

let mut tdc = Quick::new();

tdc.get("person.lastName")?;          // Harris
tdc.get("usa.finance.aba_routing")?;  // 229939949, con su dígito de control real
tdc.many("person.lastName", 5)?;      // cinco de ellos
Quick::seeded("demo").locale("ru").get("person.lastName")?;  // fijado y en ruso
```

La última línea lee el paquete ruso, que se instala primero: `tdcv2 pack add ru`.

Aquí la dirección es una cadena, mientras que TypeScript, Python y C# la recorren como
miembros. La forma con miembros necesita una función generada por dirección, y una
superficie generada solo cubriría los paquetes compilados dentro del binario, cuando la
mayoría llega en tiempo de ejecución y `get("ru.person.lastName")` funciona en cuanto
termina la descarga. Toda la superficie está en [Un valor a la
vez](../getting-started/quick-api.md#top).

## Sin dependencias

El crate no depende de nada. Su lexer y su parser están escritos a mano contra la gramática
compartida; también lo están el PRNG, el descompresor DEFLATE, SHA-256, los codificadores
Thrift y Snappy detrás del escritor de Parquet, y el decodificador PNG que lee un
[dibujo](../generators/pattern.md#top) y lo convierte en una curva.

No es minimalismo por gusto. Cada una de esas piezas tiene que producir los mismos bytes
que las otras cuatro implementaciones, y un crate que cambiara una regla de redondeo o un
hash en una versión menor rompería la garantía sobre la que se levanta este proyecto sin
tocar una línea de TDC.

La única excepción es HTTPS, que necesita una pila TLS que nadie debería escribir a mano.
`tdcv2 pack` y [`<gen type="http">`](../generators/http.md#top) ejecutan **curl** como proceso
hijo. Si no está, `tdcv2 pack` lo dice y enumera cómo instalarlo en cada plataforma; una
configuración con un generador `http` se detiene y avisa de que no hay curl en el PATH. Todo lo
demás — generar datos, leer packs locales, cualquier formato de
salida — funciona sin él.

## Los mismos nombres en todos los lenguajes

El objeto que devuelve una ejecución terminada responde a los mismos nombres en los
cinco paquetes, escritos según la costumbre de cada lenguaje. [La tabla está aquí](same-names.md#top),
y los conjuntos de pruebas la comprueban en vez de darla por buena.

## Requisitos

Rust **1.82** o superior.

---

← Anterior: [C#](./csharp.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Los mismos nombres en todas partes](./same-names.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/bindings/rust)**
