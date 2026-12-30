<a name="top"></a>

[English](../whats-new.md#top) · [Русский](../ru/whats-new.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/whats-new)**

**[Contenido](./README.md#top)** · Siguiente: [Novedades: versiones anteriores](./whats-new-archive.md#top) →

---

# Novedades

Lo que cambió en TDC y usted puede ver — un comando o una bandera nueva, una comprobación
nueva, algo que ahora funciona distinto —, lo más reciente primero, y cada punto con un enlace a
donde la documentación lo explica ahora. Los cambios dentro del motor que no alteran nada de lo
que usted escribe o lee quedan fuera; todos los cambios están en el
[registro de cambios](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md).

Las versiones 0.3.7 y anteriores están en [una página aparte](./whats-new-archive.md#top).

## 29 de diciembre de 2026 — versión 0.8.0

Las proporciones son ahora exactas también en un archivo de diez filas, los números y las expresiones
se leen igual en los cinco lenguajes, y Python funciona ahora en Windows. **Algunos valores cambian
una vez, y la comprobación detiene ahora algunas configuraciones que antes se ejecutaban.** Las dos
primeras secciones enumeran ambas cosas, con el motivo de cada una. Si comparas la salida con un
archivo guardado, vuelve a generar ese archivo.

**Valores que cambian**

- **Columnas con proporciones.** Una proporción era exacta en cada cien filas y aleatoria dentro de
  ellas, así que `percent="50,50"` en 20 filas podía dar 13 y 7. Ahora las proporciones en decenas
  enteras son exactas en cada 10 filas, los múltiplos de cinco en cada 20, tres partes iguales en cada
  30 y cualquier porcentaje entero en cada 100. Lo mismo vale para las listas, `<mix>`, los archivos,
  los paquetes y las proporciones dentro de un grupo. ([#78](https://github.com/NickLiapin/tdcv2/issues/78))
  → [Proporciones exactas](./core-concepts/determinism.md#percent--proporciones-exactas)
- **Campos CSV que comparten `row=`.** La línea del archivo se elegía al azar: con cuatro líneas y 1000
  registros salían 234, 267, 266 y 233. Ahora cada línea sale las mismas veces, 250. ([#79](https://github.com/NickLiapin/tdcv2/issues/79))
  → [Mantener el registro unido](./guides/files-and-csv.md#mantener-un-registro-unido--la-clave-row)
- **Grupos `<uniq>` con celdas vacías.** Un registro con una celda vacía quedaba fuera de la comparación
  y podía repetirse. Ahora una celda vacía cuenta como un valor. Si no hay bastantes combinaciones
  distintas, la ejecución se detiene y dice cuántas hay. ([#86](https://github.com/NickLiapin/tdcv2/issues/86))
  → [`<uniq>`](./constructs/unique-values.md#uniq--entre-secuencias-separadas)
- **Fechas dentro de un pool `per="Day"`.** Un campo con `of="Day"` se medía desde la hora oculta de la
  fila que construía la tabla, y con `--jobs` salía distinto. Ahora se mide desde lo que `Day` imprime.
  Una fecha sin año (`DD.MM`) no nombra un solo día, y es el error `TDC240`. ([#83](https://github.com/NickLiapin/tdcv2/issues/83))
  → [Un pool por grupo](./pools/per-group.md#top)
- **Números en el límite de la precisión.** Una anomalía en un número de más de 15 cifras imprimía mal
  las últimas cifras. Una suma de 1.005 con dos decimales se redondeaba a 1.00 y no a 1.01. Una
  distribución con `max="0.125"` y dos decimales llegaba a 0.13. La media de una `gamma` con un `shape`
  de varios miles era demasiado baja. Ahora todo esto es exacto. ([#102](https://github.com/NickLiapin/tdcv2/issues/102))
  → [Distribuciones](./guides/statistical-distributions.md#top)
- **Fechas largas, y chino.** Las fechas con palabras en gallego, lituano, euskera y mongol salían con un
  error: `7 de de abril de 2024`. ([#104](https://github.com/NickLiapin/tdcv2/issues/104)) `local="zh-CN"` imprimía caracteres tradicionales, y ahora
  imprime los simplificados. ([#96](https://github.com/NickLiapin/tdcv2/issues/96))
  → [Formatos `L` y `LL`](./generators/date.md#formatos-dependientes-del-locale-l-y-ll)

**Lo que ahora detiene la comprobación**

- **`percent=` en un generador que no tiene nada que repartir.** El atributo funciona en `text` y
  `number`. En los demás no tenía ningún efecto y nada lo decía; ahora es `TDC015`. **Qué hacer:** para
  elegir entre generadores por proporción, usa `<mix>`. ([#105](https://github.com/NickLiapin/tdcv2/issues/105)) → [`<mix>`](./constructs/mix.md#top)
- **Un número escrito a su manera.** Unos lenguajes leían `0x1F`, `1_000` y `1d` y otros los rechazaban,
  así que una misma configuración no funcionaba en todos. Ahora un número son las cifras del 0 al 9, un
  signo, un punto y un exponente. ([#109](https://github.com/NickLiapin/tdcv2/issues/109)) → [Valores](./reference/expressions.md#valores)
- **Una coma que falta en una expresión.** TypeScript leía `['US' 'CA']` como si la coma estuviera. Ahora
  es `TDC100` en todos los lenguajes. En cambio, se admiten `.5` y `+2`. ([#109](https://github.com/NickLiapin/tdcv2/issues/109))
  → [Valores](./reference/expressions.md#valores)
- **Una condición dentro de un pool sobre una columna declarada más abajo.** Su nombre se leía como una
  palabra corriente, y `if="Kind == a"` no se cumplía nunca. Ahora es `TDC308`. **Qué hacer:** sube la
  columna. ([#97](https://github.com/NickLiapin/tdcv2/issues/97)) → [La regla del orden](./pools/linking.md#la-regla-del-orden)
- **Una dirección de paquete con otras mayúsculas.** Java, C# y Rust aceptaban `person.lastname`;
  TypeScript y Python la rechazaban. Ahora es `TDC071` en todos. En cambio, `local=` se lee con
  cualquier combinación de mayúsculas. ([#96](https://github.com/NickLiapin/tdcv2/issues/96)) → [Plantillas](./generators/template.md#top)
- **`of=` sobre una fecha de un pool que se construye para una fila o un grupo.** La celda de ese campo
  contiene una lista, así que no hay una fecha única desde la que medir: la ejecución se detenía o
  tomaba la fecha del primer elemento. Ahora `TDC240` lo dice antes de ejecutar. ([#98](https://github.com/NickLiapin/tdcv2/issues/98))
  → [Lo que `of` descarta](./generators/date.md#qué-descarta-of)
- **Un archivo que no está en UTF-8.** Sus letras se imprimían como `�`. Ahora la ejecución se detiene y
  nombra el archivo. **Qué hacer:** guarda el archivo en UTF-8. ([#100](https://github.com/NickLiapin/tdcv2/issues/100))
  → [Dónde está el archivo](./generators/file.md#src--dónde-está-el-archivo)
- **Casos raros.** `<case is="">` (`TDC137`), un `count=` mayor que 2147483647 (`TDC020`), `type="map"` en
  una columna Parquet (`TDC194`), un `decimals=` fuera de 0 a 10 en un archivo de mediciones (`TDC316`)
  ([#105](https://github.com/NickLiapin/tdcv2/issues/105)); una longitud `3-1` (`TDC083`) ([#109](https://github.com/NickLiapin/tdcv2/issues/109)); los límites de una distribución entre los que no cabe
  ningún número con esa precisión (`TDC089`). ([#102](https://github.com/NickLiapin/tdcv2/issues/102)) → [Errores](./reference/errors.md#top)

**Windows e instalación**

- **Python en Windows rechazaba cualquier configuración** con `TDC201`: allí no se podía leer el tamaño
  de la memoria y se tomaba por cero. Ahora se lee bien.
  → [Instalación](./getting-started/installation.md#top)
- **Windows da los mismos bytes que los demás sistemas.** Python terminaba las líneas con `\r\n`, y
  Python, Java y C# perdían letras cuando la salida iba a un archivo con `>`. Una configuración guardada
  con un editor de Windows también da el mismo resultado.
  → [Salida reproducible](./core-concepts/determinism.md#top)
- **Python instalado desde el código fuente queda listo para usar.** `pip install -e .` terminaba sin
  errores, pero después los comandos no encontraban el parser. Ahora la instalación lo genera, y para
  ello necesita Node.js. ([#81](https://github.com/NickLiapin/tdcv2/issues/81)) → [Instalación](./getting-started/installation.md#top)

**Corregido**

- **Los pools y las ramas son iguales en todos los lenguajes.** `<switch>` lee `_count`, `_first`, `_last`,
  `_total` y los campos de un pool construido para la fila ([#92](https://github.com/NickLiapin/tdcv2/issues/92), [#93](https://github.com/NickLiapin/tdcv2/issues/93)); `filter=` en un pool así compara con
  una columna de la fila ([#94](https://github.com/NickLiapin/tdcv2/issues/94)); las condiciones dentro de un pool ven las columnas de marca. ([#95](https://github.com/NickLiapin/tdcv2/issues/95))
  → [Lo que se puede leer](./pools/linking.md#top)
- **Expresiones.** `N > 0 && 10 % N == 0` ya no detiene la ejecución cuando `N` es 0 ([#99](https://github.com/NickLiapin/tdcv2/issues/99)); `'\t'` es un
  tabulador en todos los lenguajes ([#85](https://github.com/NickLiapin/tdcv2/issues/85)); `stat` y `running` aceptan un número con exponente. ([#84](https://github.com/NickLiapin/tdcv2/issues/84))
  → [Operadores](./reference/expressions.md#operadores)
- **`http`.** Ya no se pierde un último valor vacío en la respuesta ([#90](https://github.com/NickLiapin/tdcv2/issues/90)), y un lote nunca es mayor que la
  ejecución. ([#106](https://github.com/NickLiapin/tdcv2/issues/106)) → [Lotes](./generators/http.md#lotes-una-petición-cada-diez-mil-filas)
- **`tdcv2 format` cuida tu archivo.** Un comentario se queda en su etiqueta ([#91](https://github.com/NickLiapin/tdcv2/issues/91)); con `-w` un enlace
  sigue siendo un enlace, se conservan los permisos, una fila de `<map>` que no entiende no desaparece, y
  el texto nuevo se coloca solo cuando está escrito entero. ([#101](https://github.com/NickLiapin/tdcv2/issues/101))
  → [`tdcv2 format`](./reference/cli.md#tdcv2-format)
- **La biblioteca de TypeScript** devuelve todas las columnas, incluidas las marcas y los pools ([#88](https://github.com/NickLiapin/tdcv2/issues/88), [#89](https://github.com/NickLiapin/tdcv2/issues/89)).
  En TypeScript, Python y Java una excepción nombra el primer error, no una advertencia anterior. ([#108](https://github.com/NickLiapin/tdcv2/issues/108))
  → [TypeScript](./bindings/typescript.md#top)
- **Casos límite.** `count="0"` ya no hace fallar a Python y Java ([#87](https://github.com/NickLiapin/tdcv2/issues/87)); los últimos milisegundos del año
  9999 son correctos en C# ([#103](https://github.com/NickLiapin/tdcv2/issues/103)); un archivo vacío y un número de columna más allá de la última se
  rechazan igual en todos. ([#107](https://github.com/NickLiapin/tdcv2/issues/107)) → [Errores](./reference/errors.md#top)

## 23 de diciembre de 2026 — versión 0.7.0

Las proporciones dentro de un grupo son ahora exactas en cada cien filas, las funciones de listas ven
una lista venga de donde venga, y menos ejecuciones grandes guardan todo en memoria. **Algunos valores
cambian una vez**: donde una proporción o un contador está dentro de un grupo (`parent=`, una rama
`if=`, `<mix>` o `<switch>`), en listas con proporciones bajo `repeat=`, en grupos `<uniq>` con
columnas que dependen de otras, en columnas con `noise_correlation`, en rangos de fechas con hora de
más de 49 días, en rangos de números de más de 4 mil millones, en plantillas cuya dirección lee una
columna y en los packs nombrados abajo.

**Datos**

- **Las proporciones dentro de un grupo son exactas en cada cien de sus filas.** Antes, una proporción
  bajo `parent=` o en una rama solo cuadraba en un tramo largo: con `33,33,34`, cien filas del grupo
  podían salir 29/39/32, y una rama `if=` podía fallar en todo el archivo. Ahora las filas de un grupo
  se cuentan de arriba abajo en el archivo, y cada cien es exacta. Un contador dentro de un grupo va
  1, 2, 3 en orden. Lo mismo vale para las ramas sobre un campo de una secuencia compuesta
  (`on="P.g"`). ([#70](https://github.com/NickLiapin/tdcv2/issues/70), [#74](https://github.com/NickLiapin/tdcv2/issues/74))
  → [Dentro de un subconjunto](./core-concepts/determinism.md#dentro-de-un-subconjunto--percent-con-un-padre)
- **Un pack nombrado por una columna mantiene sus proporciones.** Con
  `value="common.vehicle.model.${{Brand}}"`, las proporciones del pack solo cuadraban en una ejecución
  larga. Ahora son exactas en cada cien filas que nombran un mismo pack.
  → [Datos coherentes](./guides/coherent-data.md#cosas-que-conviene-recordar)
- **`count`, `sum`, `at` y las demás funciones de listas ven la lista en todas partes.** Antes, `count(A)`
  respondía 1 para `a;b;c` cuando la lista venía de un campo con nombre, una rama `if=`, un `<mix>`, un
  `<switch>` o un pool, o cuando la pregunta estaba en `filter=`, `missing_when=`, `<assert>`, un
  parámetro de distribución o un `<pool per="row">`. Ahora responde 3.
  → [Listas dentro de una fila](./reference/expressions.md#listas-dentro-de-una-fila)
- **`uniq` ya no separa columnas enlazadas.** Para que las filas sean distintas, `uniq` intercambia
  valores entre ellas. Antes, un nombre elegido para España podía caer en una fila que dice Francia, y el
  nombre y el apellido de una misma línea de CSV podían separarse. Ahora un valor solo cambia de lugar
  donde coincide aquello de lo que salió. Si no hay bastantes combinaciones distintas, la ejecución se
  detiene y dice cuántas hay.
  → [Un `<switch>` en el grupo](./constructs/unique-values.md#un-switch-en-el-grupo-lo-corta-en-bloques)
- **`uniq` y `<distinct>` ya no dejan pasar repeticiones en silencio.** Una columna con texto junto a su
  `<gen>` (`<data>x</data>`), o con `if=` en el `<gen>`, quedaba fuera de la comprobación. Ahora participa.
  Un `<distinct>` alrededor de `<gen>` sin `name=` no comparaba nada; ahora es el error `TDC343`.
  **Qué hacer:** dar nombre a esos campos; una configuración sin bastantes valores distintos ahora lo dice.
  → [Valores únicos](./constructs/unique-values.md#top)
- **`<distinct>` repara una repetición igual en todos los motores.** Antes, el motor en memoria elegía el
  reemplazo de otra manera que el de streaming. Los valores cambian en las filas que tenían una repetición.
  → [Distintos dentro de una fila](./constructs/unique-values.md#distinct--distintos-dentro-de-una-fila)
- **Una celda vacía en `<distinct>` no es un valor.** Antes, dos celdas vacías en una fila contaban como
  repetición, y la proporción de vacíos se desviaba: 28 % en vez de 60 %. Ahora se mantiene.
  → [Cómo funciona](./constructs/unique-values.md#cómo-funciona-y-los-detalles)
- **Una fecha se puede medir desde cualquier origen.** Antes, `of=` sobre una fecha de un registro, un pool,
  una rama o un pack leía el texto impreso: `format="DD.MM.YYYY"` detenía la ejecución, y la hora se perdía.
  Ahora la distancia se cuenta desde la fecha misma, en cualquier formato.
  → [Un intervalo](./generators/date.md#un-intervalo-una-fecha-medida-desde-otra-fecha)
- **Los contadores y los números grandes son exactos hasta el último dígito.** `9.99` con un paso de `0.50`
  llegaba a `1.4900000000000002`; ahora siempre lleva dos decimales. Los contadores y los rangos son exactos
  hasta 64 bits. → [Pasos fraccionarios](./generators/counters.md#pasos-fraccionarios)
- **Las matemáticas de las fórmulas son precisas en todo el rango.** `sin(1000000000)` fallaba en el octavo
  dígito, y `zeta` y `lgamma` perdían casi todos cerca de puntos especiales. Ahora cada función queda a no más
  de 4 unidades del último dígito, con una excepción que la página nombra.
  → [Expresiones](./reference/expressions.md#por-qué-tdc-calcula-sus-propias-funciones-trascendentes)
- **`noise_correlation` mantiene el vínculo que promete.** Con `0.999`, las filas separadas por 32 estaban
  vinculadas a 0,50 en vez de 0,97.
  → [Ruido con memoria](./generators/timeseries.md#ruido-con-memoria--noise_correlation)
- **25 números fiscales y personales llevan ahora el dígito de control correcto** (el IVA de Irlanda,
  Dinamarca y los Países Bajos, el número de empresa de Canadá y otros), y los teléfonos de Francia, Alemania
  e Irlanda salen solo de los rangos reservados para películas.
  → [Números nacionales](./reference/identifiers.md#números-fiscales-y-de-documentos-por-país)
- **`anomaly_flag` es `true` solo donde el valor cambió.** Antes podía estar junto a un `0` que el pico no
  mueve. `anomaly_factor="1"` recibe ahora una advertencia, `TDC329`. ([#68](https://github.com/NickLiapin/tdcv2/issues/68))
  → [La columna de referencia](./guides/anomalies.md#la-columna-de-verdad-de-referencia--anomaly_flag)

**Ejecuciones grandes**

- **Más configuraciones van en streaming, con memoria constante.** Una proporción en cualquier rama,
  `parent=` sobre cualquier columna, una referencia a un pool con `parent=`, `uniq="true"` en un contador y
  `<distinct>` con un `<mix>` o un `<switch>` dentro. Un contador con `uniq="true"` de 4 millones de filas
  pedía 1 GB; ahora bastan 64 MB.
  → [Qué motor corre su configuración](./guides/large-outputs.md#qué-motor-corre-su-configuración)
- **npm arranca más rápido con muchos packs instalados.** Antes, cada hilo leía todos los archivos de todos
  los packs; ahora lee los que necesita. Con 33.000 archivos, una fila tarda 0,6 s en vez de 2,3, y 200.000
  filas en once hilos tardan 1,1 s en vez de 5,2. ([#59](https://github.com/NickLiapin/tdcv2/issues/59)) Java usa menos hilos en ejecuciones cortas y termina
  antes. ([#66](https://github.com/NickLiapin/tdcv2/issues/66))
  → [Paralelismo — automático](./guides/large-outputs.md#paralelismo--automático)

**Comprobaciones**

- **`check` nombra el motor que de verdad ejecuta la configuración.** Antes nombraba otro para algunas formas
  de `uniq` y para una elección ponderada en `advanced_regex`, y Python, Java y C# se detenían con un error al
  dividir esa ejecución. Ahora termina bien. ([#67](https://github.com/NickLiapin/tdcv2/issues/67))
  → [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **`check` encuentra lo que antes detenía la ejecución.** Un grupo `<uniq>` sin bastantes valores (`TDC341`),
  una lista más corta que la ejecución con `cycle="false"` (`TDC340`), un motor que no puede construir la
  configuración (`TDC342`), `prev()` donde no hay fila anterior (`TDC331`) y un pack roto, señalado en el lugar
  que lo pide. → [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **Una errata en el nombre de una columna ya no pasa en silencio.** `Pirce` junto a una columna `Price` se
  imprimía como palabra; ahora es la advertencia `TDC330`. → [Valores](./reference/expressions.md#valores)
- **Un nombre que lee una columna se declara encima de ella.** Vale para `filter=`, para una dirección de pack
  con una columna dentro y para el `<data>` de un `<case>`. **Qué hacer:** suba la columna que se lee.
  → [La regla del orden](./pools/linking.md#la-regla-del-orden)
- **`parent=` compara el valor sorteado, no el impreso.** `Kind.ALPHA` con `case="upper"` funcionaba en un motor
  y daba una columna vacía en otro. Escriba `Kind.alpha`; `check` avisa de la forma antigua (`TDC216`).
  → [Secuencias dependientes](./core-concepts/sequences.md#secuencias-dependientes-parent)
- **Los tokens de fecha de otras herramientas son un error, no letras en el archivo.** `DD.MM.yyyy` imprimía
  `28.11.yyyy` en cada fila. Ahora `TDC152` sugiere `YYYY`. Lo mismo vale para `Do`, `Q`, `w` y otros tokens de
  Moment, Java y .NET, y para `DDD`, que imprimía el día dos veces (`055`). ([#69](https://github.com/NickLiapin/tdcv2/issues/69))
  → [Formato de la salida](./generators/date.md#formato-de-la-salida)
- **`true`, `false` y nada más.** `uniq="yes"` imprimía repeticiones en silencio; ahora es el error `TDC289`.
  → [Errores](./reference/errors.md#top)
- **Se rechazan los parámetros de un pack cuyo nombre ya usa el motor** (`count`, `parent`, `flag`, `repeat` y
  otros): un parámetro así nunca llegaba al pack. **Qué hacer:** cámbiele el nombre.
  → [Parámetros](./compute/overview.md#parámetros)
- **Mensajes más claros.** Ante `and` y `or` en una condición, el error sugiere `&&` y `||`. ([#71](https://github.com/NickLiapin/tdcv2/issues/71)) Los cinco
  lenguajes dicen cuándo `--jobs` no puede ayudar, y Java comprueba las fechas como los demás. ([#72](https://github.com/NickLiapin/tdcv2/issues/72)) `--help`
  explica que la memoria con `--jobs` depende de la configuración. ([#73](https://github.com/NickLiapin/tdcv2/issues/73))
  → [Errores](./reference/errors.md#top)

**Parquet, el editor y la Quick API**

- **Los ceros a la izquierda se conservan en Parquet.** `0007` se escribía como el número `7`; ahora la columna
  es texto. **Qué hacer:** si quiere el número, escriba `type="int64"`.
  → [Cuándo se omite la inferencia](./guides/typed-output-parquet.md#cuatro-casos-donde-la-inferencia-se-omite-a-propósito)
- **Una columna que puede quedar vacía se vuelve nullable por sí sola**, también bajo un `<switch>` sin
  `<default>`, en una fórmula y en una lista. Antes, la ejecución se detenía en la primera celda vacía.
  → [Puede omitir `type=`](./guides/typed-output-parquet.md#puede-omitir-type--tdc-lo-infiere)
- **Renombrar en el editor cambia el nombre en todas partes**: en condiciones, fórmulas, filtros y pools, no
  solo en `${{Name}}`. → [Qué obtiene](./getting-started/editor-support.md#qué-obtiene)
- **La Quick API en Java y Rust acepta la dirección larga** `country.usa.geo.city`, como los otros tres
  lenguajes. ([#58](https://github.com/NickLiapin/tdcv2/issues/58)) → [Quick API](./getting-started/quick-api.md#top)
- **En la documentación** hay una página nueva, [Tres motores](./core-concepts/engines.md#top), ([#60](https://github.com/NickLiapin/tdcv2/issues/60)) y la tabla de
  formas que se calculan en memoria es ahora una sola y completa. ([#61](https://github.com/NickLiapin/tdcv2/issues/61))
- **Corregido:** `check` no veía un error en la condición `renew=`; un parámetro de distribución no podía leer un
  pool por fila; `uniq="true"` en un contador con `step="0"` imprimía un mismo número en todas las filas (ahora
  `TDC218`); un pico redondeado a cero imprimía `-0` en Java, C# y Rust; `parent=` dentro de un pool por fila
  comparaba el texto impreso; la prueba del servidor de lenguaje ya no depende de `npx`. ([#62](https://github.com/NickLiapin/tdcv2/issues/62))

## 16 de diciembre de 2026 — versión 0.6.0

Una ejecución corta es ahora el principio de una larga, y `--jobs` va en flujo, sin archivos
temporales. **Los valores de casi todas las configuraciones cambian una vez en esta versión**:
la misma configuración con la misma semilla imprime filas distintas que en 0.5.3.

- **Una fila ya no depende de `count`.** Antes, un reparto exacto — `percent=`, una lista
  simple, un paquete ponderado, `<mix>` — se distribuía sobre toda la ejecución, y al cambiar
  `count` cambiaba cada fila. Ahora, con la misma semilla, 1 000 filas son exactamente las
  primeras 1 000 de un millón. Los repartos son exactos en cada 100 filas para porcentajes
  enteros; una ejecución más corta es una muestra de ellas. `uniq` sigue dependiendo de
  `count`, porque se distribuye sobre toda la ejecución.
  → [Una ejecución larga empieza por la corta](./core-concepts/determinism.md#una-ejecución-larga-empieza-por-la-corta)
- **`--jobs` no escribe archivos temporales.** Antes cada hilo escribía su parte en disco y
  las partes se unían al final. Ahora las filas salen en orden en cuanto están listas, con los
  mismos bytes, y Python, Java y C# también dividen una ejecución que imprime en stdout.
  → [Paralelismo — automático](./guides/large-outputs.md#paralelismo--automático)
- **Una anomalía solo altera un decimal simple.** Antes una celda vacía podía volverse un `0`
  marcado y `0x10` salía como `0160`. Ahora solo se altera un número como `12` o `-3.50`; lo
  demás queda igual, con `anomaly_flag` en false.
  → [Cómo activarlo](./guides/anomalies.md#cómo-activarlo)
- **`anomaly_flag` en una columna que se repite marca cada elemento** (`true,false,false`),
  para listas de texto, paquetes y archivos, como ya hacía con los números.
  → [Los valores faltantes, las anomalías y el formato actúan por elemento](./constructs/multiple-values.md#los-valores-faltantes-las-anomalías-y-el-formato-actúan-por-elemento)
- **Un enlace `row=` bajo `parent=` o en un caso de `<mix>` lee la línea del archivo según la
  fila de salida**, así que todos los campos de un enlace vienen de la misma línea en
  cualquier motor.
  → [Mantener un registro unido — la clave `row`](./guides/files-and-csv.md#mantener-un-registro-unido--la-clave-row)
- **`repeat=` junto a `read="quantile" sample="exact"`, o junto a `row=`, se rechaza
  (`TDC328`).** Antes la ejecución se detenía a mitad o ignoraba `repeat=`, según el motor.
  → [Errores](./reference/errors.md#top)
- **Corregido:** un paquete cuyo cuerpo entero es un `<gen>` con repartos imprimía
  `${{value}}`; un `repeat=` fijo con `order="sequential"` ignoraba `missing=`, `anomaly=` y
  `case=`; en Java, C# y Python un paquete leído con una segunda configuración regional daba
  los valores de la primera.

## 6 de diciembre de 2026 — versión 0.5.3

Las configuraciones que se comprueban a sí mismas y las ejecuciones grandes en npm corren más
rápido, y los archivos Parquet ya no se saltan la comprobación. Las configuraciones funcionan igual, salvo el caso del segundo
punto.

- **Una configuración con `<assert each>` usa todos los hilos.** Antes, una aserción por fila
  dejaba `--jobs` en un solo hilo, y una ejecución grande tardaba de tres a cinco veces más.
  Ahora la ejecución se divide, y un fallo nombra la misma fila que con un hilo. → [Cada fila — `each=`](./constructs/self-checking.md#cada-fila--each)
- **Un archivo Parquet comprueba `<assert each>`.** Antes, `-o out.parquet` escribía filas que
  rompían la afirmación y terminaba con 0. Ahora la ejecución se detiene en la primera fila
  fallida, como la salida de texto. **Qué hacer:** nada, salvo que una ejecución así escribiera
  filas que rompían su afirmación; ahora falla y nombra la fila. → [Cada fila — `each=`](./constructs/self-checking.md#cada-fila--each)
- **npm divide una ejecución grande en hilos desde 100 000 filas, no desde 3 000 000.** Java, C#
  y Python ya lo hacían. Antes, una ejecución de un millón de filas se quedaba en un hilo en
  npm; con doce núcleos ahora tarda alrededor de una cuarta parte, con los mismos bytes. → [Paralelismo — automático](./guides/large-outputs.md#paralelismo--automático)

## 5 de diciembre de 2026 — versión 0.5.2

Nuevo: un pool compartido por un grupo de filas. `check` detecta ahora varios errores que antes
dejaba pasar en silencio, y los cinco paquetes informan de los errores con las mismas palabras.
Las configuraciones funcionan igual, salvo un caso del tercer punto.

- **Un pool para un grupo de filas: `per="Day"` y `renew=`.** Antes un pool era de toda la
  ejecución o de una fila, así que los médicos de guardia de un día no tenían forma. Ahora
  `per="Day"` da a todas las filas de un día la misma tabla, y `renew="Event == 'restock'"`
  empieza una nueva cuando pasa algo. → [Un pool para un grupo de filas](./pools/per-group.md#top)
- **Todos los paquetes escriben en stdout en flujo.** Antes los paquetes de Rust, Java, C# y
  Python construían toda la salida en memoria sin `-o`, y `tdcv2 big.tdc | gzip` podía quedarse
  sin memoria. Ahora escriben fila a fila, como en un archivo. → [Reglas prácticas](./guides/large-outputs.md#reglas-prácticas)
- **`parent=` funciona en una secuencia con ramas `if=`.** Antes se ignoraba, y una rama sin
  condición llenaba también las filas fuera del padre. Ahora esas filas quedan vacías. **Qué
  hacer:** nada, salvo que una rama pudiera cumplirse fuera de las filas del padre; entonces
  esas filas quedan ahora vacías. → [Una secuencia con ramas `if=` bajo un padre](./guides/hierarchical-dependencies.md#una-secuencia-con-ramas-if-bajo-un-padre)
- **Un `<data name="…">` junto a ramas `if=` es un campo constante.** Antes se perdía. Ahora
  `${{T.source}}` lo lee en cada fila. Un `<data>` sin nombre ahí se rechaza (`TDC327`), igual
  que un `name=` en una rama (`TDC015`). → [Una secuencia condicional](./core-concepts/sequences.md#una-secuencia-condicional)
- **`check` avisa de `${{…}}` en el `<data>` de una secuencia (`TDC326`).** Ahí se imprime tal
  cual, con las llaves. → [Una secuencia compuesta por valor](./core-concepts/sequences.md#una-secuencia-compuesta-por-valor)
- **Campos con nombre junto a texto: el texto es el valor.** Antes `check` rechazaba esa
  secuencia como padre aunque el motor le daba un valor. Ahora puede serlo. Un `<data/>` vacío no
  añade nada. → [Una secuencia compuesta por valor](./core-concepts/sequences.md#una-secuencia-compuesta-por-valor)
- **Una ejecución avisa cuando un grupo `<uniq>` es demasiado estrecho para el motor 3.** Antes
  pasaba al motor en memoria sin decir nada. Ahora imprime una línea `note:`. → [Qué motor corre su configuración](./guides/large-outputs.md#qué-motor-corre-su-configuración)
- **Una fórmula o un desplazamiento de fecha bajo un padre `<switch>` o `<mix>` va en flujo.**
  Antes mandaba la configuración al motor 3. → [Dependencias parent en el stream](./guides/large-outputs.md#dependencias-parent-en-el-stream)
- **Los cinco paquetes informan de los errores igual: mismas palabras y mismo orden.** Antes a un
  paquete le podía faltar una sugerencia o tener una lista ordenada de otra forma. → [Códigos de error](./reference/errors.md#top)
- **`if="Lines._length > 0"` en una línea se acepta.** Antes era `TDC215`. →
  [Cómo lee la fila su pool](./pools/per-row.md#cómo-lee-la-fila-su-pool)

## 3 de diciembre de 2026 — versión 0.5.1

Novedades: un pool que se construye de nuevo para cada fila, y fechas medidas desde otras que
van en flujo. Un cambio merece una revisión de su parte: con la misma semilla, cuatro
construcciones sortean ahora otros valores (vea el segundo punto). Las configuraciones
funcionan sin cambios.

- **Un pool para cada fila: `<pool per="row">`.** Antes, un pool se construía una vez para toda
  la ejecución, así que un registro no podía tener una lista de registros: las líneas de un
  pedido, las visitas de un paciente. Dos columnas con `repeat=` una junto a otra además se
  desacompasaban. Ahora `per="row"` construye el pool de nuevo para cada fila, con el número de
  miembros de esa fila: `count="3"`, `count="1..4"` o una columna. La fila imprime sus miembros
  con `<line each>`, lee un campo como lista (`${{Lines.qty}}`) y los cuenta con
  `${{Lines._length}}`. Un miembro puede leer las columnas de su propia fila. →
  [Un pool para cada fila](./pools/per-row.md#top)
- **Con la misma semilla, cuatro construcciones sortean valores nuevos, una vez.** Estas cuatro:
  - una fecha medida desde otra con un `plus=` de rango;
  - una plantilla cuya dirección lee otra columna (`person.${{G}}.firstName`);
  - `uniq="true"` en una columna simple;
  - un enlace de filas de fichero `row=`.

  Antes compartían un solo flujo de números aleatorios, en orden de declaración. Un
  desplazamiento con rango añadido encima de cualquiera de ellas movía sus valores, y el motor
  en memoria imprimía un `row=` simple distinto de los otros dos. Ahora cada una sortea de un
  flujo propio. Rangos, proporciones y unicidad no cambian. **Qué hacer:** si guarda ficheros
  esperados de estas columnas, regenérelos una vez. →
  [Qué motor corre su configuración](./guides/large-outputs.md#qué-motor-corre-su-configuración)
- **Una fecha medida desde otra y una plantilla que lee otra columna van en flujo.** Antes,
  cualquiera de ellas mandaba toda la configuración al motor en memoria, cuya memoria crece con
  el número de filas, y una cadena de fechas se detenía en unos pocos millones de filas. Ahora
  cada una lee solo su propia fila, corre en el motor de flujo con memoria acotada, y `--jobs`
  la reparte. →
  [El desplazamiento lee el valor, no el texto impreso](./generators/date.md#el-desplazamiento-lee-el-valor-no-el-texto-impreso)
- **Las funciones de listas leen una columna de lista directamente.** Antes, una columna con
  `repeat=` llegaba a la expresión como su texto unido: `sum(Prices)` sumaba una cadena,
  `count(Prices)` era 1 y `at(Prices, 0)` era `TDC260`. Ahora `sum`, `count`, `at`, `min`, `max`
  y las demás funciones de listas leen sus elementos, sin `split()`. `len(Prices)` sigue
  contando caracteres. → [Listas dentro de una fila](./reference/expressions.md#listas-dentro-de-una-fila)
- **`uniq="true"` en una referencia a un pool dentro de un pool.** Antes se rechazaba. Ahora
  las referencias toman registros distintos: ningún pedido tiene dos veces el mismo producto. →
  [Sin repetir](./pools/per-row.md#sin-repetir-uniq-en-una-referencia)
- **Una fecha medida desde un eje recorrido conserva su hora.** Antes, los paquetes de Rust,
  Java y C# medían desde el texto impreso del eje, así que una fuente impresa como `YYYY-MM-DD`
  ponía todos los desplazamientos a medianoche. Ahora los cinco miden desde la fecha misma.
  `local=` en un desplazamiento elige ahora su idioma; antes se ignoraba. →
  [El desplazamiento lee el valor, no el texto impreso](./generators/date.md#el-desplazamiento-lee-el-valor-no-el-texto-impreso)
- **Una fecha fuera de los años 1 a 9999 detiene la ejecución.** Antes, un desplazamiento más
  allá de cualquiera de los bordes imprimía `0000-12-02` o `10002-06-10`, y el paquete de C# se
  detenía con un mensaje de .NET. Ahora un desplazamiento que sale de esos años se rechaza con su
  columna y su fila. Un recorrido sin final se rechaza con su `from=` y su `step=`, y un límite
  en el año 0 es `TDC151`. → [`plus` — la distancia](./generators/date.md#plus--la-distancia)
- **Un error de ejecución dentro de `<compute>` nombra su columna y su fila**, como en
  `compute ("Total") on row 2: <at>: index 1 is out of range`. Antes solo se imprimía la
  segunda mitad. → [Compute](./compute/overview.md#top)
- **`repeat=` en una referencia a un pool o en una columna derivada se explica (`TDC015`).**
  Antes la nota hablaba de máscaras. `mask=`, `repeat=` y los demás envoltorios en una `formula`
  se rechazan ahora en los cinco; antes tres paquetes los ignoraban. →
  [Errores](./reference/errors.md#top)

## 25 de noviembre de 2026 — versión 0.5.0

Un cambio requiere trabajo de su parte: un servicio que comprueba la firma de `secret=` tiene
que firmar dos valores más. Por eso la versión es la 0.5.0. Las configuraciones funcionan sin
cambios, salvo que un `src=` contenga `..` (vea abajo).

- **La firma de `secret=` incluye ahora el método y la ruta de la petición.** Antes cubría la
  hora, la semilla, los números de fila y el cuerpo, pero no la dirección a la que iba la
  petición. Si varias rutas de un mismo servicio compartían un secreto, una petición firmada
  para `/a` también pasaba la comprobación en `/b`. Ahora el método y la ruta van al principio
  del texto firmado, así que una firma solo vale en la ruta para la que se hizo. **Qué cambiar:**
  en su servicio, firme `method \n path \n timestamp \n seed \n count \n offset \n total \n body`.
  El método es siempre `POST`. La ruta es la ruta y la consulta exactamente como llegaron
  (`req.url` en Node). Hasta que lo cambie, el servicio responde 401 a cada petición de TDC 0.5.
  → [Probar que la petición viene de TDC](./generators/http.md#probar-que-la-petición-viene-de-tdc)
- **La ruta llega al servicio en la misma forma desde cualquier paquete.** Antes, la biblioteca
  HTTP de cada paquete reescribía la ruta a su manera. El paquete de C# convertía `%7e` en `~`,
  y el de npm convertía `'` en `%27` y quitaba un `?` vacío. Así, un mismo `src=` podía llegar
  de formas distintas. Ahora TDC escribe la ruta en una sola forma antes de enviarla: un espacio
  pasa a `%20`, `%7e` pasa a `~`, `'` pasa a `%27` y un `?` vacío se quita. →
  [Probar que la petición viene de TDC](./generators/http.md#probar-que-la-petición-viene-de-tdc)
- **Un `src=` con un segmento `.` o `..`, o con una barra invertida antes de la ruta, es un
  error, `TDC066`.** Antes, `src="https://svc.example.com/a/../b"` llegaba al servicio como
  `/a/../b` desde unos paquetes y como `/b` desde otros, y algunas bibliotecas leen `\` como
  `/`. Ahora la ruta va firmada, así que tiene que llegar exactamente como TDC la firmó, y TDC
  rechaza esas formas en lugar de adivinar. Escriba la ruta que atiende el servicio:
  `https://svc.example.com/b`. →
  [Probar que la petición viene de TDC](./generators/http.md#probar-que-la-petición-viene-de-tdc)
- **El paquete de npm necesita Node.js 22.22.2 o posterior, o 24.15 o posterior.** Antes
  también se admitía Node 20. Node 20 dejó de recibir correcciones de seguridad el 30 de abril
  de 2026, y una biblioteca que usa `tdcv2 init` ya exige las versiones nuevas. Actualice Node
  antes de actualizar TDC. Los paquetes de Python, Java, C# y Rust no cambian. →
  [Instalación](./getting-started/installation.md#top)
- **La columna que `http` envía al servicio con `in=` se genera una vez por fila.** Antes, cada
  uno de sus valores se generaba dos veces: una para la petición y otra para la fila que lo
  imprime. Las dos veces salía el mismo valor, así que el resultado no cambia. Cambia la
  velocidad: 200 000 filas con hash tardan 7,5 s en lugar de 12,2 s en Python. →
  [El generador `http`](./generators/http.md#top)

## 19 de noviembre de 2026 — versión 0.4.1

Correcciones de errores y un motor de streaming más rápido. Una configuración que funcionaba no
necesita cambios. Algunas configuraciones que antes daban datos incorrectos sin decir nada ahora
se detienen con un error que dice qué corregir.

- **`parent=` funciona en un `formula` y en una fecha medida desde otra fecha.** Antes se
  ignoraba en los dos. Una fórmula bajo `parent="Status.paid"` llenaba todas las filas, no solo
  las pagadas, y un `stat` count sobre ella contaba todas las filas. Ahora las filas que el padre
  omite quedan vacías, como en cualquier otra columna. En un total `running`, un `stat` o una
  fórmula que lee `prev()`, `parent=` es ahora un error, `TDC315`. Estos leen las filas vecinas,
  así que no está claro qué filas debería quitar el filtro. Ponga `parent=` en la columna que
  leen. →
  [Una fuente vacía da una respuesta vacía](./generators/formula.md#una-fuente-vacía-da-una-respuesta-vacía)
- **`stat` con `sum`, `min` o `max` omite las celdas vacías.** Antes, si la última celda de la
  columna estaba vacía, por ejemplo vaciada por `missing=`, el resultado salía vacío en todas las
  filas. Ahora las celdas vacías se omiten y el resultado se calcula con las demás. →
  [`stat`](./generators/stat.md#top)
- **Un escape desconocido en `regex` es un error.** Antes TDC quitaba la barra invertida e
  imprimía la letra: `\bINV-\d{6}\b`, copiado de un validador, imprimía `bINV-123456b`. Ahora
  `\b`, `\B`, `\A`, `\Z`, `\z`, `\G` y cualquier otra letra desconocida tras la barra invertida
  son `TDC097` (`TDC130` en `advanced_regex`). Los seis primeros comprueban lo que rodea una
  coincidencia, y alrededor de un valor generado no hay nada. `\xHH` y `\uHHHH` dan ahora el
  carácter con ese código; antes, `\x41` imprimía `x41`. → [Escapado](./generators/regex.md#escapado)
- **`parent=`, `of=` y una fórmula pueden leer la columna `flag=` de un `<mix>`.** Antes el
  paquete de npm lo permitía y los otros cuatro lo rechazaban con `TDC035` o `TDC240`, así que
  una misma configuración pasaba `check` en un lenguaje y fallaba en los demás. Ahora los cinco
  lo permiten. →
  [Marcar valores atípicos con `flag`](./constructs/mix.md#marcar-valores-atípicos-con-flag)
- **Las distribuciones y `timeseries` imprimen los mismos dígitos en todos los paquetes.** Antes,
  con muchos decimales, como `lognormal` con `decimals="10"`, los paquetes podían diferir en los
  últimos dígitos, porque cada uno usaba las funciones matemáticas de su plataforma. Ahora los
  cinco calculan igual. Con los 2–4 decimales habituales no cambió nada. →
  [Distribuciones estadísticas](./guides/statistical-distributions.md#top)
- **Un valor que se redondea a cero se imprime `0.00`, no `-0.00`.** Antes, `-0.001` con
  `decimals="2"` se imprimía `-0.00` en cuatro paquetes y `0.00` en Java. →
  [`decimals`](./generators/number.md#decimals--una-columna-fraccionaria)
- **`decimals=` en un rango `number` o un `timeseries` debe ser un entero de 0 a 10, `TDC316`.**
  Antes, un valor mayor como `decimals="17"` detenía la ejecución en tres paquetes e imprimía
  dígitos finales sin sentido en los otros dos. →
  [`decimals`](./generators/number.md#decimals--una-columna-fraccionaria)
- **El `MMM` ruso después de un día usa la forma para fechas:** `15 мая`, `15 июн.`. Antes,
  cuatro meses usaban la forma independiente, y `15 май` aparecía junto a `15 янв.`. →
  [Formato de la salida](./generators/date.md#formato-de-la-salida)
- **`<pad>` cuenta caracteres, y los cambios de mayúsculas coinciden en todos los paquetes.**
  Antes, en el paquete de npm `<pad>` contaba un emoji como dos caracteres, así que `😀ab`
  rellenado hasta 8 recibía un carácter de relleno menos. El paquete de C# cambiaba algunas
  letras de forma distinta que los otros cuatro: una `Σ` final pasaba a `σ` en lugar de `ς`. →
  [`<pad>`](./compute/strings.md#pad--rellenar-a-la-izquierda-hasta-un-ancho-fijo)
- **El motor de streaming es dos o tres veces más rápido** en columnas `regex`,
  `advanced_regex` y `number`. Antes volvía a analizar el patrón o el rango en cada fila, y una
  columna que la fila lee dos veces se generaba dos veces. El resultado es el mismo, byte a
  byte. → [Rendimiento](./guides/performance.md#top)
- **La línea de comandos de Python usa todos los núcleos del procesador en una ejecución
  grande, sin `--jobs`.** Antes, sin `--jobs`, usaba un solo núcleo, mientras los otros cuatro
  paquetes repartían una ejecución grande por sí mismos. Una configuración que llama a un
  servicio sigue en un solo proceso. El paquete de npm ahora arranca menos procesos en una
  máquina con poca memoria: antes contaba unos 120 MB por proceso, pero en una ejecución larga
  un proceso ocupa unos 600 MB, y una ejecución grande podía agotar la memoria. El paquete de
  Rust siempre usa un solo hilo e ignora `--jobs`; antes la documentación decía otra cosa. →
  [Paralelismo — automático](./guides/large-outputs.md#paralelismo--automático)

## 9 de noviembre de 2026 — versión 0.4.0

El generador `http` ahora funciona a cualquier escala. Si usted escribió un servicio para él, el
segundo y el tercer punto de abajo piden un cambio en el servicio; por eso la versión es 0.4.0.

- **`http` envía una columna por lotes.** Una petición lleva `batch=` filas, 10 000 por defecto,
  y las filas se escriben a medida que llegan las respuestas. Antes la columna entera iba en una
  sola petición, y una ejecución se detenía hacia el millón de filas. Un gigabyte de filas con
  hashes ya funciona en todos los paquetes. `parallel=` pone varios lotes en la red a la vez. Un
  valor de cualquiera de los dos que no sea un entero mayor que cero es `TDC313`. →
  [Lotes](./generators/http.md#lotes-una-petición-cada-diez-mil-filas)
- **Un servicio al que se llama sin `in=` debe devolver `X-TDC-Offset`.** Antes una ejecución
  enviaba una sola petición, así que no había nada que numerar. Ahora cada petición dice qué
  filas cubre: `X-TDC-Offset` es la primera fila del lote y `X-TDC-Total`, el número de filas de
  la ejecución. Un servicio sin `in=` crea cada valor a partir del número de fila, así que tiene
  que devolver el desplazamiento recibido en una cabecera de respuesta del mismo nombre. Sin ella,
  una ejecución de más de un lote se detiene, porque el servicio respondería a cada lote con las
  filas 0, 1, 2… otra vez. Un servicio que recibe una columna con `in=` no necesita cambios. →
  [El contrato](./generators/http.md#el-contrato-que-implementa-su-servicio)
- **La firma de `secret=` incluye el desplazamiento y el total.** Antes cubría la hora, la
  semilla, el número de filas y el cuerpo. Ahora cubre también para qué filas es la petición,
  así que nadie puede cambiar los números de fila de una petición firmada. **Qué cambiar:** un
  servicio que comprueba firmas firma `timestamp \n seed \n count \n offset \n total \n body`. →
  [Probar que la petición viene de TDC](./generators/http.md#probar-que-la-petición-viene-de-tdc)
- **Una columna que lee una respuesta de `http` recibe esa respuesta.** `if="Hash == ''"`, un
  `<switch>` sobre la respuesta o una línea que la imprime veían una cadena vacía. Una llamada
  dentro de un caso de `<mix>` o `<switch>`, una rama `if=` o un campo de una secuencia compuesta
  imprimía una celda vacía; ahora imprime su respuesta. `parent=` en una secuencia `http` se
  ignoraba; ahora deja vacías las filas que el padre deja vacías. → [El generador `http`](./generators/http.md#top)
- **Una columna `http` no puede ser miembro de `<uniq>` ni de `<distinct>`, `TDC314`.** Un grupo
  `<uniq>` movía respuestas entre filas, y un hash podía acabar junto a la contraseña de otra
  fila. Ponga el grupo alrededor de las columnas que lee el servicio; la columna `http` las sigue.
  → [Lo que no promete](./generators/http.md#lo-que-no-promete)
- **`uniq="true"` en una secuencia `http` comprueba las respuestas.** Antes se rechazaba con
  `TDC218`. La ejecución lee todas las respuestas antes de escribir la primera fila y se detiene
  en la primera repetición, nombrando las dos filas. →
  [Lo que no promete](./generators/http.md#lo-que-no-promete)
- **En TypeScript, `toString()` y `writeFile()` funcionan con `http`.** Antes lanzaban un error y
  remitían a `toStringAsync()`, que se queda para el código antiguo. `usesHttp()` en TypeScript,
  Python y Java encuentra ahora un servicio llamado desde un caso o una rama. →
  [Métodos terminales](./bindings/typescript.md#métodos-terminales)
- **El plugin para agentes de IA también es 0.4.0 y usa este motor.** Desde esta versión sus
  dos primeros números siguen al motor: el plugin 0.4.x funciona con TDC 0.4.y. →
  [Versiones](./ai-agents/overview.md#versiones)

---

**[Contenido](./README.md#top)** · Siguiente: [Novedades: versiones anteriores](./whats-new-archive.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/whats-new)**
