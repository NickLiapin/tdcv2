<a name="top"></a>

[English](../../bindings/same-names.md#top) · [Русский](../../ru/bindings/same-names.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/bindings/same-names)**

← Anterior: [Rust](./rust.md#top) · **[Contenido](../README.md#top)**

---

# Los mismos nombres en todas partes

Los cinco paquetes son una sola biblioteca con cinco fachadas, y el objeto que devuelve
una ejecución terminada responde a los **mismos nombres en todos ellos** — escritos según
la costumbre de cada lenguaje y con exactamente el mismo significado.

Aquí eso importa más que la costumbre local. Nadie lee esta biblioteca por su cuenta: se
lee junto al generador, y el ejemplo que está copiando tenía tantas probabilidades de
haberse escrito en otro lenguaje como en el suyo. Quien pasa de uno a otro no debería
tener que traducir los nombres de los métodos por el camino.

| Qué devuelve                            | TypeScript    | Python         | Java          | C#            | Rust           |
| --------------------------------------- | ------------- | -------------- | ------------- | ------------- | -------------- |
| La ejecución entera como texto          | `toString()`  | `to_string()`  | `toString()`  | `ToString()`  | `to_string()`  |
| Todos los registros, materializados     | `toArray()`   | `to_array()`   | `toArray()`   | `ToArray()`   | `to_array()`   |
| Los registros de uno en uno             | `iterate()`   | `iterate()`    | `iterate()`   | `Iterate()`   | `iterate()`    |
| Un registro por posición                | `getAt(i)`    | `get_at(i)`    | `getAt(i)`    | `GetAt(i)`    | `get_at(i)`    |
| La ejecución por columnas, no por filas | `toColumns()` | `to_columns()` | `toColumns()` | `ToColumns()` | `to_columns()` |
| Escrita en un archivo                   | `writeFile()` | `write_file()` | `writeFile()` | `WriteFile()` | `write_file()` |
| La semilla realmente usada              | `seedInfo()`  | `seed_info()`  | `seedInfo()`  | `SeedInfo`    | `seed_info()`  |
| Lo que costará la ejecución             | `preflight()` | `preflight()`  | `preflight()` | `Preflight()` | `preflight(…)` |
| Cuántos registros produce               | `count()`     | `count`        | `count()`     | `Count`       | `count()`      |

En tres celdas los paréntesis no se mantienen. `count` lee un número que la configuración ya
fijó en lugar de calcular algo, así que Python y C# lo exponen como esos lenguajes exponen una
lectura: como una propiedad, escrita sin `()`; C# expone `SeedInfo` de la misma forma. Todo lo
demás son métodos. Escrito `data.count()` en Python, lanza
`TypeError: 'int' object is not callable`; escrito `data.count`, responde.

En Rust `preflight` necesita un argumento: si toda la salida se va a sostener como una sola
cadena. Además, un `Tdc` de Rust es la corrida ya terminada, así que para conocer el coste antes
de pagarlo pregunte al plan; vea [Rust](rust.md#una-corrida-más-grande-que-la-memoria).

Las columnas salen en el orden en que la configuración las declara, sea cual sea el motor.

## Qué aceptan las opciones

Las opciones de una corrida también se llaman igual, y una opción sin sentido se rechaza al
crear el objeto, con las mismas palabras en todas partes:

```text
invalid count "-1" — expected a non-negative integer
invalid engine "5" — expected "1" (in-memory), "2" (streaming), or "3" (exact-on-disk)
invalid mode "foo" — expected "memory" or "disk"
```

Una configuración dada como texto no tiene carpeta propia, así que la nombra la carpeta base:
`baseDir` en TypeScript y Java, `base_dir` en Python y Rust, `BaseDir` en C#. Desde ella se lee
un `src=` relativo y desde ella se busca el `tdcv2.config.json` del proyecto, con sus paquetes y
su idioma.

## Los campos de una secuencia, como un solo objeto

En Python, Java, C# y Rust un registro es plano: el campo de una secuencia compuesta se lee por
su nombre completo, `Address.city`. Si quiere la dirección entera, pida al registro su forma
anidada. TypeScript entrega anidados todos los registros.

| Lenguaje   | Registro anidado                     |
| ---------- | ------------------------------------ |
| Python     | `row.nested()`                       |
| Java       | `row.nested()`                       |
| C#         | `row.Nested()`                       |
| Rust       | `row.nested()`                       |
| TypeScript | `toArray()`, `iterate()`, `getAt(i)` |

Una secuencia también puede imprimir un valor propio y tener al lado una parte con nombre, como
`AgeGroup`, que imprime `Minor` y lleva `<data name="scheme">`. El valor se queda con el nombre
y la parte sigue bajo el suyo completo: `AgeGroup` y `AgeGroup.scheme`.

## La grafía propia de su lenguaje sigue valiendo

Cada paquete tiene además nombres propios, y todos ellos funcionan. Ninguno está marcado como
obsoleto.

| También válido   | Dónde      |
| ---------------- | ---------- |
| `str(tdc)`       | Python     |
| `len(tdc)`       | Python     |
| `tdc[3]`         | Python     |
| `for row in tdc` | Python     |
| `to_list`        | Python     |
| `toList`         | Java       |
| `Rows`           | C#         |
| `this[int]`      | C#         |
| `rows`           | Rust       |
| `row`            | Rust       |
| `seed`           | Rust       |
| `Display`        | Rust       |
| `effectiveCount` | TypeScript |

Así que `data.to_list()` y `data.to_array()` son la misma llamada en Python, y conviene
escribir la que se lea mejor donde esté. La tabla de arriba es con la que puede contar
en **los cinco**.

> [!NOTE]
> **Esto se comprueba, no se promete**
>
> `fixtures/cross-language/api.json` guarda la tabla, y los cinco conjuntos de pruebas la
> leen. TypeScript, Python, Java y C# preguntan por reflexión si el miembro existe; Rust no
> tiene reflexión, así que su prueba nombra cada uno en código — las llamadas no compilan si
> un nombre desaparece — y compara su lista con ese mismo archivo.

---

← Anterior: [Rust](./rust.md#top) · **[Contenido](../README.md#top)**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/bindings/same-names)**
