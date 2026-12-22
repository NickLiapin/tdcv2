<a name="top"></a>

[English](../../core-concepts/engines.md#top) · [Русский](../../ru/core-concepts/engines.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/core-concepts/engines)**

← Anterior: [Determinismo y proporciones](./determinism.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Descripción general](../generators/overview.md#top) →

---

# Tres motores

TDC puede construir los datos de tres maneras. Usted no tiene que elegir: TDC lee la
configuración y toma la adecuada. La misma configuración va al mismo motor en cualquier
máquina y en los cinco lenguajes.

| Motor | Qué hace | Memoria |
| :--- | :--- | :--- |
| **1 — en memoria** | Construye cada columna entera y después imprime las filas | Crece con `count` |
| **2 — streaming** | Calcula cada fila a partir de su número y la escribe enseguida | No crece con la cantidad de filas |
| **3 — exacto, en disco** | Calcula las filas como el de streaming, y busca y repara las repeticiones con archivos en disco | No crece mientras haya pocas repeticiones |

## Qué motor le toca a su configuración

Lo decide una sola pregunta: **¿se puede calcular una fila sin mirar las demás?**

- **Se puede** — el motor de streaming. Así funciona casi todo: listas con
  [`percent`](determinism.md#percent--proporciones-exactas), números, fechas, plantillas,
  contadores (también con `uniq="true"`), [`parent`](../guides/hierarchical-dependencies.md#top),
  [`<mix>`](../constructs/mix.md#top), [fórmulas](../generators/formula.md#top).
- **No se puede, pero la revisión cabe en disco** — el motor exacto. Es el caso de un grupo
  [`<uniq>`](../constructs/unique-values.md#top) a nivel de `<env>`, y de `uniq="true"` sobre una
  secuencia compuesta hecha de listas [`text`](../generators/text.md#top).
- **Hace falta la columna entera a la vez** — el motor en memoria. Es el caso de
  `uniq="true"` sobre una sola columna sorteada, de un [total acumulado](../generators/running.md#top),
  de un [estadístico](../generators/stat.md#top) y de unos pocos más. La lista completa está en
  [Salidas grandes](../guides/large-outputs.md#qué-motor-corre-su-configuración).

Para saber el motor y el motivo de antemano, sin generar nada, use
[`tdcv2 check`](../reference/cli.md#top):

`tdcv2 check users.tdc`

```
tdcv2: users.tdc is valid
tdcv2: runs on engine 2 (streaming): every column can be built one row at a time
```

La misma configuración con `uniq="true"` en la columna `K`:

`tdcv2 check users.tdc`

```
tdcv2: users.tdc is valid
tdcv2: runs on engine 1 (in memory): uniq="true" on "K"
```

## `mode="disk"` y `mode="memory"`

`mode` en `<env>` dice cuánta memoria puede usar la corrida:

- **`mode="disk"`** es el valor por defecto. TDC elige entre los tres motores y toma el
  motor en memoria solo cuando ningún otro sirve.
- **`mode="memory"`** significa el motor 1. Conviene para corridas pequeñas.

También existe `engine="1"`, `"2"` o `"3"` (`--engine` en la línea de comandos), que nombra
el motor directamente y se impone a `mode`. Si el motor 2 no puede construir la configuración,
la corrida se detiene con un error. Si el que no puede es el motor 3, la configuración corre en
el motor 1 y una nota en stderr lo dice. Por lo general solo hace falta para mediciones.

## Cuándo una corrida se reparte entre núcleos

Los motores 2 y 3 calculan una fila a partir de su número, así que las filas se pueden
repartir entre varios núcleos. Los bytes de salida no cambian.

| Lenguaje | Cuándo reparte por su cuenta | En qué reparte |
| :--- | :--- | :--- |
| TypeScript | desde 100.000 filas | hilos separados, cada uno con su memoria |
| Python | desde 100.000 filas | procesos separados |
| Java | desde 100.000 filas | hilos dentro de un proceso |
| C# | desde 100.000 filas | hilos dentro de un proceso |
| Rust | nunca | siempre un hilo |

Por su cuenta, TDC toma todos los núcleos menos uno. TypeScript y Python toman menos cuando
tantos trabajadores no cabrían en la memoria. Java toma menos en corridas cortas: un hilo por
cada 25.000 filas, es decir, cuatro para 100.000. `--jobs N` fija la cantidad a mano, y entonces
no hay umbral. No se reparten:

- una corrida en el motor en memoria;
- `uniq="true"` sobre una secuencia compuesta;
- una corrida que llama a un servicio web ([`type="http"`](../generators/http.md#top)), salvo que
  usted mismo pase `--jobs`;
- una corrida que llama a un servicio web y además elige filas por algo que no es una lista
  corriente: por la respuesta del servicio, por un número o por una condición `if=`.

Si usted pasa `--jobs` y la corrida no se puede repartir, TDC lo dice:

`tdcv2 users.tdc --jobs 4`

```
tdcv2: --jobs needs an engine that resolves each row on its own; this config uses the in-memory engine. Running single-threaded.
```

## Vea también

- [Salidas grandes y streaming](../guides/large-outputs.md#top) — cada motor y su memoria en detalle.
- [Rendimiento](../guides/performance.md#top) — mediciones de los cinco lenguajes.
- [Unicidad](../constructs/unique-values.md#top) — en qué se diferencian las formas de `uniq`.

---

← Anterior: [Determinismo y proporciones](./determinism.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Descripción general](../generators/overview.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/core-concepts/engines)**
