<a name="top"></a>

[English](../whats-new.md#top) · [Русский](../ru/whats-new.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/whats-new)**

← Anterior: [Introducción](./intro.md#top) · **[Contenido](./README.md#top)** · Siguiente: [Instalación](./getting-started/installation.md#top) →

---

# Novedades

Lo que cambió en TDC y usted puede ver — un comando o una bandera nueva, una comprobación
nueva, algo que ahora funciona distinto —, lo más reciente primero, y cada punto con un enlace a
donde la documentación lo explica ahora. Los cambios dentro del motor que no alteran nada de lo
que usted escribe o lee quedan fuera; todos los cambios están en el
[registro de cambios](https://github.com/NickLiapin/tdcv2/blob/main/CHANGELOG.md).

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
  **Qué hacer:** nada, pero una configuración sin bastantes valores distintos ahora lo dice.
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
  Moment, Java y .NET. ([#69](https://github.com/NickLiapin/tdcv2/issues/69))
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

## 4 de noviembre de 2026 — versión 0.3.7

- **Un valor puede ir entre comillas simples.** `value='say "hi"'` guarda un `"` tal como se
  escribe. Dentro de un valor no se escapa nada, así que una comilla se escribe envolviendo el
  valor en las del otro tipo. Funciona en cualquier etiqueta, y `tdcv2 format` conserva las
  comillas que usted eligió. → [Cómo escribir un valor](./reference/attributes.md#cómo-escribir-un-valor)
- **Parquet tipa un campo por el campo que lee.** `${{Dept.id}}`, leído a través de un pool, sale
  como el `int64` que produce su `increment`, no como texto. Lo mismo un campo de una secuencia
  compuesta, como `${{Address.zip}}`. →
  [Puede omitir `type=`](./guides/typed-output-parquet.md#puede-omitir-type--tdc-lo-infiere)
- **Una columna Parquet que la configuración puede dejar vacía admite `null`.** Un `parent=`, o
  un `<gen if>` sin rama de reserva, detenía la ejecución en la primera fila vacía. Ahora esas
  filas son `null`. →
  [Puede omitir `type=`](./guides/typed-output-parquet.md#puede-omitir-type--tdc-lo-infiere)
- **`missing_as` deja una columna Parquet como texto**, porque la palabra que imprime es lo que
  guarda la celda. →
  [Tres casos donde la inferencia se omite](./guides/typed-output-parquet.md#cuatro-casos-donde-la-inferencia-se-omite-a-propósito)
- **Un `timeseries` o un `pattern` dentro de un caso de `<mix>` o bajo `parent=` conserva el eje
  temporal de la ejecución.** Antes la serie se leía en una posición barajada, así que una onda
  suave dentro de `<mix percent="99,1">` salía desordenada, incluso en las filas donde tocaba el
  primer caso. Ahora la fila 7 lee la serie en la posición 7, sea cual sea el caso que la
  produjo. Un segundo caso poco frecuente solo deja huecos en la onda. →
  [Detalles de `timeseries`](./generators/timeseries.md#detalles)
- **El aviso de memoria para `uniq` dentro de un `<pool>` cuenta los registros del pool.** Antes
  `TDC299` usaba el `count` de la ejecución. Un pool de 1000 registros con un campo `uniq`
  avisaba de 48 MB en una ejecución de 200 000 filas, aunque el pool solo guarda sus 1000
  registros. Ahora decide el `count` del propio pool. →
  [`TDC299`](./reference/errors.md#formato-y-modificadores)
- **`if=` o `default=` en un `<case>` es un error en todos los paquetes**, `TDC128`. Ninguno se
  leía nunca —un `<mix>` reparte las ramas por cuotas y un `<switch>` por la clave `is=`—, y los
  paquetes de Python, Rust, Java y C# los aceptaban en silencio. →
  [`TDC128`](./reference/errors.md#generadores)
- **`tdcv2 big.tdc | head` termina en silencio** en los paquetes de TypeScript y Python. Antes,
  cuando `head` cerraba la tubería, imprimían un error EPIPE y salían con 1; ahora salen con 0,
  como ya hacían los otros tres. → [Códigos de salida](./reference/cli.md#códigos-de-salida)

## 25 de octubre de 2026 — versión 0.3.6

- **`<line each="Pool">` imprime un pool registro por registro.** Una línea por registro, cada
  campo leído como `${{Pool.field}}`, así que una tabla de consulta sale de la misma
  configuración que las filas que apuntan a ella. Las posiciones `Pool._first`, `Pool._last` y
  `Pool._item` cuentan las líneas impresas de verdad, que es lo que pone una coma entre objetos
  JSON y no después del último. →
  [Un pool entero, registro por registro](./constructs/relational-tables.md#un-pool-entero-registro-a-registro)
- **`<group>` mantiene juntas varias líneas.** `<group each="Depts">` imprime sus líneas una vez
  por departamento, y un grupo dentro de él imprime los médicos de ese departamento: un documento
  JSON anidado desde una sola configuración. Sin `each`, su `if=` conserva o quita todas sus
  líneas a la vez. →
  [Varias líneas por elemento](./constructs/relational-tables.md#varias-líneas-por-elemento-group)
- **El filtro `json`.** `${{Name | json}}` escribe una cadena JSON con el escape hecho, o `null`
  si el valor está vacío; `${{Tags | json:;}}` escribe una lista como un array JSON. Una lista
  impresa sin su separador recibe una advertencia, `TDC312`. →
  [`json`](./guides/masks-and-case.md#json--un-valor-json-completo)
- **`plus=` lee la distancia de una columna.** `<gen type="date" of="Start" plus="Length m">`
  termina cada cita su propia duración después de empezar. →
  [Una distancia leída de otra columna](./generators/date.md#una-distancia-leída-de-otra-columna)
- **El `if=` de una línea con `each` decide elemento por elemento.** `<line each="Orders"
  if="Orders > 5000">` imprime solo los pedidos grandes; antes conservaba o quitaba la línea
  entera. →
  [Lo que se ve dentro de una línea con `each`](./constructs/relational-tables.md#qué-se-ve-dentro-de-una-línea-con-each)
- **Las líneas de los fixtures se comprueban, y su `if=` se lee.** Un `${{Name}}` mal escrito en
  `<before>` es un error en `check` en lugar de llegar al archivo tal cual. →
  [Fixtures](./core-concepts/output-formatting.md#fixtures--texto-alrededor-de-los-registros)
- **Identificadores de salud con dígitos de control reales:** el NPI de EE. UU., el KVNR y el
  LANR de Alemania, el RPPS y el FINESS de Francia, el CNS de Brasil. →
  [Números fiscales y de documentos por país](./reference/identifiers.md#números-fiscales-y-de-documentos-por-país)
- **Los teléfonos de EE. UU. y Canadá usan cualquier código de área en servicio**, con los
  números 555-0100 a 555-0199, reservados para la ficción. Antes cada número de EE. UU. empezaba
  por `+1 202 555`. → [Números de teléfono](./reference/identifiers.md#números-de-teléfono)
- **El registro de paquetes tiene 295 conjuntos.** Ya se pueden descargar el chino
  tradicional, el uzbeko, el montenegrino, el bretón, el sindhi, cuatro idiomas más y 46 países,
  y `tdcv2 pack list` nombra los países como nombres: United States, no "Usa". →
  [`pack list`](./data-packs/installing-packs.md#pack-list--ver-el-catálogo)
- **Rust y C#:** un paquete cuya comprobación `<valid>` rechaza un valor ahora lo vuelve a sacar
  como lo hacen los otros tres. Antes estos dos paquetes podían sacar el mismo valor rechazado
  en cada intento, así que el paquete fallaba o daba valores distintos de los otros tres. Afectaba
  a once paquetes incluidos, entre ellos el código de contenedor ISO 6346 y los códigos postales
  de Eslovenia. →
  [`<valid>`](./compute/conditionals.md#valid--rechazar-y-reintentar)
- **Agentes de IA.** Claude Code, Codex, Cursor, VS Code y Gemini CLI pueden escribir y ejecutar
  configuraciones de TDC por usted, mediante un skill y un servidor MCP. →
  [Agentes de IA](./ai-agents/overview.md#top)

## 17 de octubre de 2026 — versión 0.3.5

- **`check` dice qué motor ejecutará la configuración y por qué.** Una segunda línea después de
  «is valid», como `runs on engine 1 (in memory): uniq="true" on "Code"`: de eso depende cuánta
  memoria gasta. `--brief` la omite. → [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **`--engine 3` avisa cuando la configuración la ejecuta el motor 1.** El motor 3 no sabe
  construir un total acumulado, una estadística ni una columna `uniq="true"`. Antes, con una
  configuración así, pasaba la ejecución al motor 1 en memoria sin decir nada, así que si usted
  medía la memoria, medía el motor 1 sin saberlo. Ahora imprime una nota. →
  [Qué motor corre su configuración](./guides/large-outputs.md#qué-motor-corre-su-configuración)
- **Corregido: una búsqueda o una fórmula que lee una columna de un grupo `<uniq>` recibe su
  valor final.** Antes recibía el valor de antes de que el grupo reordenara sus columnas, así que
  el día impreso y el día buscado a partir de él no coincidían en casi ninguna fila. →
  [`<uniq>` — entre secuencias separadas](./constructs/unique-values.md#uniq--entre-secuencias-separadas)
- **Corregido: `<assert>` e `if=` leen un campo a dos o más pools de profundidad**, como
  `D.room.dept.dep_id`. → [Hasta qué profundidad llega](./pools/linking.md#hasta-qué-profundidad-llega)
- **Corregido: un filtro dentro de un pool lee los campos de al lado.** `filter="dept_no == want"`,
  con `want` campo del mismo pool, se rechazaba como un filtro que nunca coincide. →
  [Qué significa un nombre dentro de `filter`](./pools/filter.md#qué-significa-un-nombre-dentro-de-filter)
- **Corregido: cada elemento de un `repeat=` es una extracción propia.** Un e-mail repetido ya no
  repite un solo dominio, y una distribución cuyo parámetro nombra otra columna lee el valor de
  su propia fila. → [Varios valores en una celda](./constructs/multiple-values.md#top)
- **Corregido: el 29 de febrero sigue siendo 29 de febrero.** En el paquete npm una fecha acotada
  por 2024-02-29 o medida desde ella salía como 1 de marzo. →
  [Una fecha aleatoria dentro de un rango](./generators/date.md#una-fecha-aleatoria-dentro-de-un-rango)
- **Python, Rust, Java y C#:** un `<switch>` sobre un campo de un registro de pool, una fecha
  medida desde uno y `repeat=` dentro de una rama de `<switch>` o un caso de `<mix>` funcionan
  como en el paquete npm. → [Dos nombres y un punto](./pools/overview.md#dos-nombres-y-un-punto)

## 16 de octubre de 2026 — versión 0.3.4

- **`init` puede omitir los ejemplos.** `tdcv2 init --yes --no-examples` escribe la
  configuración y la carpeta de paquetes, y nada más: para un script o un agente de IA que
  prepara un proyecto en nombre de otra persona. →
  [`--no-examples`](./data-packs/installing-packs.md#--no-examples--solo-la-configuración)
- **`check` advierte de tres errores que antes pasaban en silencio.** Cada uno se ejecutaba sin
  decir nada y daba datos equivocados:
  - un `<env>` sin `seed=`: cada ejecución da un archivo distinto →
    [`seed`](./core-concepts/configuration.md#seed)
  - `mm` en un formato de fecha son minutos, así que `YYYY-mm-DD` imprimía el mes `00`; el mes es
    `MM` → [Formato de la salida](./generators/date.md#formato-de-la-salida)
  - `&quot;` u otra entidad XML en `<data>` se imprime tal como está escrita →
    [`<data>` — texto crudo](./core-concepts/output-formatting.md#data--texto-crudo)

  Son advertencias: `check` sigue terminando con 0. Una ejecución con `--seed` no tiene nada que
  advertir, y una sin ella imprime en su lugar la semilla que sacó. →
  [`tdcv2 check`](./reference/cli.md#tdcv2-check), códigos `TDC309`–`TDC311` en la
  [referencia de diagnósticos](./reference/errors.md#top)
- **Una fecha medida desde otra fecha ahora tiene su formato revisado.** `format="YYY"` en una
  fecha con `of=`/`plus=` imprimía `25Y` en cada fila; ahora `check` lo rechaza, como en cualquier
  otra fecha. →
  [Una fecha medida desde otra fecha](./generators/date.md#un-intervalo-una-fecha-medida-desde-otra-fecha)
- **Paquete npm: `init --locale` sin valor se rechaza.** Antes escribía en silencio una
  configuración con `en`; las otras cuatro implementaciones ya lo rechazaban. →
  [`--locale`](./data-packs/installing-packs.md#--locale-loc--elegir-el-locale-por-omisión)

## 29 de septiembre de 2026 — versión 0.3.3

Nuevo: valores únicos a partir de un patrón `regex` o `advanced_regex`. Algunas configuraciones
que antes pasaban `check` y luego fallaban al ejecutarse ahora las rechaza el propio `check`. Si
su programa lee la salida de `check --brief`, vea el séptimo punto.

- **`uniq="true"` funciona con un patrón `regex` o `advanced_regex`.** Antes una columna así se
  rechazaba porque «sus valores no se pueden enumerar». Ahora TDC cuenta cuántas cadenas
  distintas puede dar el patrón: `[A-Z]{2}-[0-9]{4}` da 26² · 10⁴ = 6 760 000. Una petición de
  más filas se rechaza antes de generar, y el error nombra los dos números. En
  `advanced_regex` las cuotas siguen exactas: con `(?%{60:77;40:78})[A-Z]{2}[0-9]{3}`,
  exactamente el 60 % de los valores empieza por `77`, y no hay dos valores iguales. Una cuota
  que no puede dar suficientes cadenas distintas se rechaza con su porcentaje y los dos
  números. →
  [Valores únicos en `regex`](./generators/regex.md#valores-únicos--uniqtrue),
  [en `advanced_regex`](./generators/advanced-regex.md#valores-únicos--uniqtrue)
- **`formula` y una fecha medida desde otra fecha funcionan en una rama.** Antes, una fecha con
  `of=` y `plus=` dentro de un `<case>` perdía los dos atributos sin decir nada y sacaba en su
  lugar una fecha al azar. `formula`, `running` y `stat` ahí detenían la ejecución con
  `not yet supported`, aunque `check` había dado la configuración por válida, y
  `<gen if="…" type="formula">` se rechazaba con `TDC295`. Ahora `formula` y un
  desplazamiento de fecha funcionan en un `<case>`, en una rama `if=` y en la rama de reserva
  que va tras ellas. Solo se calculan las filas que le tocan a la rama: `Y / X` en una rama a
  la que nunca llega `X = 0` ya no detiene la ejecución con una división por cero. `running`,
  `stat` y una fórmula con `prev()` deben ser una `<sequence>` propia, y una columna derivada
  no puede ser parte de una secuencia compuesta por valor ni campo de una secuencia compuesta
  (`TDC295`). Una referencia a un pool fuera de una `<sequence>` propia es `TDC268`; antes,
  como rama de reserva o como parte de una secuencia compuesta por valor, imprimía
  `${{Ref.field}}` como texto. →
  [`formula` en una rama](./generators/formula.md#en-una-rama),
  [Una fecha en una rama](./generators/date.md#en-una-rama)
- **Una ejecución que falla deja intacto el archivo de salida.** Antes, con `-o out.csv`, una
  ejecución fallida borraba el contenido del `out.csv` existente (en un paquete, borraba el
  archivo), y si no había archivo, dejaba uno vacío que parecía un éxito. Ahora la salida se
  escribe en `out.csv.partial` y pasa a ser `out.csv` solo cuando la ejecución termina. Si
  falla, el archivo anterior queda igual, byte a byte. Parquet y `--jobs` funcionan igual. →
  [Opciones](./reference/cli.md#opciones)
- **`tdcv2 pack` pasa por el proxy que nombra el entorno.** Antes, detrás de un proxy —en una
  red corporativa o en un runner de CI—, `pack add` iba directo al registro y fallaba: el
  paquete de npm con `fetch failed`, el de Java con `(null)`, aunque npm y curl funcionaban en
  la misma máquina. Ahora los cinco paquetes siguen la regla que usan curl y npm:
  `https_proxy`/`HTTPS_PROXY` (`http_proxy`/`HTTP_PROXY` para una dirección `http`), luego
  `all_proxy`/`ALL_PROXY`, salvo los hosts de `no_proxy`/`NO_PROXY`. Un error nombra la
  dirección, el proxy y la variable de la que salió el proxy. →
  [Detrás de un proxy](./data-packs/installing-packs.md#detrás-de-un-proxy)
- **`check` revisa `<compute>` con más rigor.** Antes, un atributo mal escrito pasaba en
  silencio y cambiaba la salida: `<join sep="-">` da `a-b-c`, pero `<join seperator="-">` daba
  `abc`. Ahora es `TDC015`, con el nombre real más cercano, como en `<gen>`. Un segundo valor
  en una ranura reemplazaba al primero en silencio: `<result><str v="a"/><str v="b"/></result>`
  imprimía `b`. Ahora es `TDC189`. Varias formas más pasaban `check` y luego detenían la
  ejecución con un mensaje sin línea ni código: una ranura vacía, un `<test>` vacío, un
  `<when>` fuera de `<choose>` y otras. Ahora se rechazan antes de ejecutar (`TDC180`,
  `TDC181`, `TDC183`, `TDC187`). → [`<compute>`](./reference/errors.md#compute)
- **`check` rechaza un `uniq="true"` que la ejecución rechazaría (`TDC218`).** Un valor único
  se sortea sin reemplazo, y para eso hace falta de antemano la lista de todos los valores
  posibles. Antes `check` daba por válida una configuración así, y la ejecución fallaba. El
  caso más común es un e-mail único del paquete `common.internet.email`, que compone cada
  dirección. También se rechazan una plantilla de fecha incluida, un rango de fechas, un
  `timeseries`, una lista de texto con `percent=` y un `number` que no es un rango entero
  simple. La sugerencia indica la salida: construir el valor alrededor de un contador. →
  [`uniq` — la combinación nunca se repite](./constructs/unique-values.md#uniq--la-combinación-nunca-se-repite)
- **`check --brief` cuenta las columnas desde 1 y conserva el «did you mean».** Antes la línea
  breve contaba la columna desde 0 mientras el informe completo contaba desde 1, y la línea
  breve perdía el nombre más cercano. Ahora la línea es así:
  `CODE line:col message :: hint :: help: did you mean "…"?`. **Qué hacer:** si su programa
  sumaba uno a la columna por su cuenta, quítelo. →
  [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **Corregido:** `stat` con `mean`, `median` o `stddev` sobre una columna de palabras imprimía
  `NaN` en cada fila y terminaba con 0. Ahora se rechaza, con el nombre de la columna y la
  primera celda que no es un número (`count` sigue contando cualquier celda). En cuatro de los
  cinco paquetes, `toArray`, `toColumns`, `iterate` y `getAt` devolvían filas que no pasaban
  `<assert each>`. Ahora se niegan, con el mismo mensaje que la salida de texto.

## 22 de septiembre de 2026 — versión 0.3.2

- **`dotnet tool install --global Tdcv2.Cli` instala un comando que arranca.** Antes el
  comando estaba compilado para .NET 6 y sin .NET 6 no arrancaba: en una máquina con solo
  .NET 8 o 9, `tdcv2` respondía «You must install or update .NET to run this application». El
  soporte de .NET 6 terminó en noviembre de 2024, así que esto afectaba a la mayoría de las
  máquinas. Ahora el comando se ejecuta con la versión más nueva de .NET que esté instalada. La
  biblioteca `Tdcv2` no se veía afectada. → [Instalación](./getting-started/installation.md#top)

## 21 de septiembre de 2026 — versión 0.3.1

Nuevo: una comprobación en cada fila, valores faltantes que dependen de los datos, grupos con
nombre en los patrones y una columna `MAP` en Parquet. Una configuración en la que la condición
de un `<gen>` lee una columna declarada más abajo ahora se rechaza; vea el último punto.

- **`<assert each="…">` comprueba cada fila.** Antes `<assert>` solo tenía `that=`: una
  condición sobre toda la ejecución, que se lee una vez. Por eso `that="Amount > 0"` se
  rechazaba: habría comprobado una sola fila. Ahora `each="Amount > 0"` se comprueba en cada
  fila, en el mismo lenguaje que `if=`, y no necesita una columna `stat`. La ejecución se
  detiene en la primera fila que no cumple y nombra esa fila y su valor:
  `assert failed on row 16: a fee is never negative`. `that=` y `each=` en una misma etiqueta
  son un error, `TDC306`. En esta versión, una configuración así corría en un solo hilo incluso
  con `--jobs`; desde 0.5.3 se reparte entre hilos. →
  [Cada fila — `each=`](./constructs/self-checking.md#cada-fila--each)
- **`missing_when=` decide qué filas pueden quedar vacías.** Antes `missing="p"` vaciaba
  valores sin relación con el resto de los datos. Ahora una condición `missing_when`, escrita
  en el lenguaje de `if=`, elige las filas que pueden quedar vacías, y `missing=` fija con qué
  frecuencia lo hacen. Con `missing_when="Age < 30"`, el hueco depende de otra columna; con
  `missing_when="_value > 150000"`, depende del propio valor. `_value` es el valor después de
  `anomaly=`. Una condición vacía, una condición sin `missing=` y `missing_when` en una columna
  con `repeat=` son un error, `TDC303`. →
  [Qué filas pueden quedar vacías — `missing_when`](./guides/missing-data.md#qué-filas-pueden-quedar-vacías--missing_when)
- **`timeseries`: varias estaciones a la vez y ruido con memoria.** `period`, `amplitude` y
  `peak_at` aceptan una lista, un valor por onda, y las ondas se suman: `period="7,365"
  amplitude="120,400" peak_at="5,182"` es una estación semanal y otra anual en una sola
  columna. Una sola onda se imprime como antes, byte a byte. Antes el ruido era independiente;
  `noise_correlation="0.9"` lo vuelve «pegajoso»: tras un valor alto suele venir otro alto.
  Listas de longitudes distintas, o un `0` entre varios periodos, son `TDC304`; una correlación
  fuera de −1..1 o sin `noise=` es `TDC305`. →
  [Varias estaciones a la vez](./generators/timeseries.md#varias-estaciones-a-la-vez),
  [Ruido con memoria — `noise_correlation`](./generators/timeseries.md#ruido-con-memoria--noise_correlation)
- **Grupos con nombre y condicionales en `regex` y `advanced_regex`.** Antes un patrón podía
  repetir un grupo con `\1`, pero no depender de él, y un separador que pertenece a una parte
  opcional exigía dos configuraciones o un `<switch>`. Ahora, en `regex`, `(?<name>…)` nombra
  un grupo, `\k<name>` lo repite y `(?(name)sí|no)` elige según si el grupo produjo algo:
  `(?<area>0[1-9]{2})?(?(area)-|8 )[0-9]{4}`. En `advanced_regex`, la condicional `(?if{…})`
  lee una elección ponderada: `(?<sex>(?%{50:male;50:female}))/(?if{sex=male:Mr;sex=female:Ms})`,
  y las cuotas de la elección siguen exactas. Dos grupos con el mismo nombre, también
  anidados, son un error (`TDC097` en `regex`, `TDC130` en `advanced_regex`), igual que una
  referencia a un grupo declarado más adelante en el patrón. Antes `advanced_regex` imprimía
  `\k<name>` como texto: `(?<a>[A-Z]{2})-\k<a>` daba `RI-k<a>`. Ahora repite el grupo, como
  `regex`. →
  [Grupos con nombre](./generators/regex.md#grupos-con-nombre--name),
  [Que una parte siga a otra](./generators/advanced-regex.md#que-una-parte-siga-a-otra--if)
- **`number` acepta un solo número y una lista de números.** Antes `number` solo conocía
  rangos, y «siempre 50» había que escribirlo como `<gen type="text" value="50"/>`. Ahora
  funcionan `value="45"`, `value="10,20,35"` y una mezcla como `value="0,10..20,99"`. Los ceros
  a la izquierda fijan el ancho, como en un rango: `value="007"` tiene tres caracteres. Esto
  importa para `anomaly=`: en la lista de texto `hello,50,error,20`, solo los números pueden
  recibir una anomalía, así que `anomaly="0.5"` alteraba el 25,7 % de las filas. En `number`
  cada valor es un número, y la proporción declarada coincide con la obtenida. Las
  configuraciones con rangos dan lo mismo que antes. →
  [Un número, o unos pocos](./generators/number.md#un-número-o-unos-pocos)
- **`repeat=` con `order="sequential"`: varios valores en orden en una fila.** Antes esa
  combinación se rechazaba (`TDC254`). Ahora cada fila toma los N valores siguientes, y el
  recorrido continúa de una fila a la siguiente. `value="created,paid,shipped,delivered"
  repeat="4" order="sequential"` da la lista entera en cada fila, y `value="a,b,c" repeat="2"`
  da `a,b`, luego `c,a`, luego `b,c`. Con `repeat="1"` la columna es la misma que con
  `order="sequential"` solo. Siguen rechazados un rango como `repeat="2..5"` y una fecha con
  `order="sequential"` y `repeat=` (`TDC254`); `distinct="true"` junto a ellos es un error
  nuevo, `TDC307`. →
  [Varios valores por fila — `repeat="N"`](./generators/overview.md#varios-valores-por-fila--repeatn)
- **Parquet escribe una columna `MAP`: `type="{}int64"`.** Antes `MAP` figuraba como «aún no
  soportado». Ahora `<data name="gauges" type="{}int64|null">cpu:${{Cpu}},mem:${{Mem}}</data>`
  se lee como `MAP<STRING, INT64>`: `gauges['cpu']` es una consulta, y `missing=` en un valor
  da un `null` de verdad dentro del mapa. La clave es siempre texto: todo lo que va antes del
  primer `:`. Un trozo sin `:`, una clave vacía y una clave repetida en una misma fila se
  rechazan. →
  [Mapas](./guides/typed-output-parquet.md#mapas)
- **Una carpeta de paquetes puede describirse a sí misma —`_pack.json`—, y `tdcv2 pack info`
  lo lee.** Antes una carpeta de paquetes no decía de dónde venían sus datos, quién los
  escribió ni bajo qué licencia. Ahora la carpeta puede contener un `_pack.json` con nombre,
  versión, licencia, autor, sitio web y descripción; todos los campos son opcionales. El
  archivo no afecta a los datos: la misma semilla da los mismos bytes, esté o no esté. Un
  archivo roto es un error en `pack info` y se ignora al ejecutar. →
  [Describir una carpeta — `_pack.json`](./data-packs/writing-your-own.md#describir-una-carpeta--_packjson)
- **Corregido:**
  - **Una condición en un `<gen>` —`if=` o `missing_when=`— que lee una columna declarada
    más abajo es ahora un error, `TDC308`.** Antes el motor en memoria leía esa columna como
    vacía, mientras que el motor de streaming la construía al pedirla, así que una misma
    configuración daba archivos distintos en los dos motores. **Qué hacer:** suba la
    `<sequence>` que lee la condición por encima de la secuencia que contiene la condición.
    `<data if>`, `<line if>` y
    `<assert that>` pueden leer cualquier columna, como antes. →
    [Códigos de error](./reference/errors.md#top)
  - `${{Name}}` en un `<data>` dentro de un `<case>` se imprimía tal cual, y `check` daba la
    configuración por válida. Ahora lee el valor de esa fila, como en una línea de salida,
    filtros incluidos, y un nombre no declarado es `TDC193`. →
    [Porcentajes exactos dentro de un generador — `<mix>` + `percent`](./data-packs/writing-your-own.md#porcentajes-exactos-dentro-de-un-generador--mix--percent)
  - En el paquete de Rust, cuando los motores de streaming reconstruían un miembro de
    `<distinct>` con `repeat=` tras chocar con un vecino, dejaban en la celda un solo elemento
    en lugar de todos.
  - En el selector de `tdcv2 pack`, Esc ya no se come la tecla siguiente, Delete ya no escribe
    `~` en el cuadro de búsqueda y F5 ya no actúa como Home. En el modo ASCII, la marca de «se
    puede abrir» es ahora `+`, así que ya no se confunde con el cursor `>`. El punto de un país
    en el mapa queda en el mismo sitio en los cinco paquetes.

## 1 de septiembre de 2026 — versión 0.3.0

Lo principal de esta versión es `uniq` a gran escala: millones de filas únicas se resuelven en
disco en minutos, y `--progress` muestra qué está haciendo una ejecución. Además hay funciones
nuevas para las fórmulas, fechas en el idioma del paquete y correcciones de datos erróneos en
Python, Java, C# y Rust. **Con la misma semilla, muchas configuraciones dan otros valores, una
vez** (vea el sexto punto).

- **`<uniq>` sobre millones de filas se resuelve en disco, en minutos y no en horas.** Antes
  los motores en disco rechazaban un grupo `<uniq>` a nivel de `<env>`, y una configuración con
  `uniq` sobre 4 000 000 filas podía pasar tres horas y media sin escribir un byte. Ahora la
  misma configuración termina en 67 segundos. A partir del millón de filas, las repeticiones se
  buscan mediante huellas cortas en disco, sin una tabla en memoria: 194 millones de filas
  únicas (20 GB) pasan con la memoria limitada a 1 GB. En Python, Java y C#, un grupo `<uniq>`
  ahora también se reparte con `--jobs`. Si un grupo es demasiado estrecho para el motor 3,
  `--engine 3` se niega y dice qué hacer; antes ejecutaba el motor 1 sin decir nada. →
  [Unicidad en todo el conjunto de datos (`uniq`)](./guides/large-outputs.md#unicidad-en-todo-el-conjunto-de-datos-uniq)
- **`--progress` muestra qué está haciendo una ejecución larga.** Antes una ejecución callaba
  hasta el final, y un paso largo no se distinguía de un bloqueo. Ahora `--progress` escribe
  junto a la salida un archivo, `<output>.progress`. Es un objeto JSON pequeño que se
  actualiza más o menos una vez por segundo: la fase (`uniq-scan`, `uniq-sort`, `uniq-repair`,
  `render`), cuántas filas están hechas y el porcentaje. Una ejecución repartida entre procesos
  se cuenta entera. La biblioteca da lo mismo mediante `onProgress` (`on_progress`,
  `OnProgress`, `ProgressHook`). →
  [`--progress` — observar una ejecución larga](./reference/cli.md#--progress--observar-una-ejecución-larga)
- **Funciones nuevas en las fórmulas: `hash`, `noise`, `gauss`, `clamp`, `lerp` y `prev`.**
  `hash(n, salt)` da un número repetible en [0, 1), distinto en cada fila, sin el truco del
  `sin`. `noise(t, scale, salt)` es una deriva suave: un valor nuevo cada `scale` filas, con un
  cambio gradual entre ellos. `gauss(x, c, w)` es una campana; da los mismos bytes que
  `exp(-pow(…, 2))` escrito a mano. `clamp(x, lo, hi)` mantiene un valor dentro de unos
  límites, y `lerp(a, b, t)` da un punto entre `a` y `b`. `prev(Column, initial)` lee la
  columna en la fila anterior y da `initial` en la primera fila. Necesita
  `<env mode="sequential">`: las filas se calculan en orden, así que la ejecución se hace en
  memoria. Sin ese modo, `prev()` se rechaza. →
  [Azar repetible, y formas donde ponerlo](./reference/expressions.md#azar-repetible-y-formas-donde-ponerlo),
  [Una columna que lee su propio pasado](./reference/expressions.md#una-columna-que-lee-su-propio-pasado)
- **Una ejecución se puede obtener por columnas.** `toColumns()` (`to_columns()`,
  `ToColumns()`) está en los cinco paquetes. Devuelve cada columna como el array de números de
  su lenguaje —`Float64Array`, `double[]`, `Vec<f64>`, `array('d')`— si cada una de sus celdas
  es un número finito, y como texto si no. Una columna con celdas vacías, por ejemplo por
  `parent=`, llega como texto: TDC no pone `NaN` donde no hay valor. →
  [Métodos terminales](./bindings/typescript.md#métodos-terminales)
- **Fechas en el idioma del paquete, y una variante regional toma de su idioma base.** Antes el
  motor no abría el `DATE_LOCALE.json` de un paquete: con `local="ka"`, los nombres salían en
  georgiano y los meses en inglés. Ahora los cinco leen ese archivo, que tienen setenta
  idiomas. Escriben los meses, incluida la forma que se usa dentro de una fecha
  (`15 იანვარს`), los días de la semana y los formatos de `L` a `LLLL`. Los veinticuatro
  idiomas integrados no cambian. `local="en-gb"` antes se rechazaba, porque `en-gb` no tiene
  datos propios. Ahora una variante usa sus propios archivos donde los tiene y toma el resto de
  su idioma base, fechas incluidas: `en-gb` toma de `en`, y `de-at` escribe `März`, no
  `March`. Siempre es un solo paso, y nunca llega hasta el inglés. →
  [Formatos dependientes del locale: `L` y `LL`](./generators/date.md#formatos-dependientes-del-locale-l-y-ll),
  [Una variante regional hereda de su idioma base](./data-packs/overview.md#una-variante-regional-hereda-de-su-idioma-base)
- **Con la misma semilla, muchas configuraciones dan otros valores, una vez.** Son cuatro
  casos:
  - un paquete sin pesos y una lista `file` simple se distribuyen sobre la columna en
    proporciones iguales exactas, como una lista `text` simple. Antes cada fila sacaba su
    valor por su cuenta, y las proporciones variaban;
  - `uniq="true"` y `<uniq>` distribuyen las filas de otra forma: los mismos valores en las
    mismas proporciones, pero en otras filas. Con un `<switch>` en el grupo, los valores se
    reparten entre sus bloques en proporción, y un grupo estrecho admite más filas;
  - un paquete cuyo cuerpo declara proporciones (`hu.person.male.fullName`) o calcula
    (`usa.finance.aba_routing`). Antes los valores de un paquete así se movían al añadir a la
    configuración una columna sin relación, y un paquete con proporciones mandaba la ejecución
    al motor en memoria;
  - una dirección con interpolación (`person.${{G}}.firstName`) sobre un paquete ponderado
    respeta los pesos. Antes TypeScript los ignoraba, y los otros cuatro paquetes daban a cada
    fila el mismo valor.

  **Qué hacer:** si guarda ficheros esperados con columnas así, regenérelos una vez. →
  [Proporciones declaradas, o un sorteo de una fuente](./generators/overview.md#proporciones-declaradas-o-un-sorteo-de-una-fuente)
- **Python, Java, C# y Rust calculan igual que TypeScript.** Antes, en estos paquetes:
  - sumar columnas fraccionarias las pegaba: con `A=1.5` y `B=2.25`, la fórmula `A + B`
    imprimía `1.52.25` (Python, Java, C#, Rust);
  - `local=` en un `<gen>` se ignoraba: `value="person.lastName" local="de"` daba `Smith` en
    cada fila (Python, Java, C#). Ahora una ruta que no existe en ese idioma la rechaza ya
    `check` (`TDC217`);
  - un paquete generador con un `<mix percent>` dentro imprimía en cada fila su propio
    marcador `${{…}}` (Python, Java, C#);
  - una fórmula que da una etiqueta en lugar de un número, como
    `expr="A > 25 ? high : low"`, se rechazaba como referencia a una columna no declarada
    (`TDC240`) en los cuatro.

  Además, los cuatro sugieren ahora un nombre cercano en una línea `help:` aparte, como
  TypeScript. →
  [Una columna que sigue a otra](./generators/formula.md#una-columna-que-sigue-a-otra)
- **Corregido:** `<distinct>` o `<uniq>` sobre dos referencias a un mismo `<pool>` no hacía
  nada sin decirlo, así que una fila podía recibir dos veces el mismo registro. Ahora los
  registros de una fila son distintos, y tres formas que no pueden significar nada se rechazan
  (`TDC302`). `pattern` lee `<rect>`, `<circle>` y `<ellipse>` de un SVG; antes, junto a un
  `<path>`, desaparecían sin aviso, y un archivo solo con figuras se rechazaba. Un borde
  vertical del dibujo es ahora un escalón, no una pendiente. Un paquete de datos sin ninguna
  línea se caía con una traza de pila en Python, Rust, Java y C#; ahora los cinco dan `TDC170`
  con la dirección y el archivo. Los tamaños en `pack list` y en los avisos de memoria se
  imprimen en unidades adecuadas: `2.9 KB` y `20.5 GB` en lugar de `0.0 MB` y `20981 MB`.

## 15 de agosto de 2026 — versión 0.2.2

Novedades: una columna de fórmula, un archivo de mediciones leído como distribución y una forma
para las listas de `repeat`. Un cambio afecta a las reglas de CI: el aviso de memoria para
`uniq` tiene un código nuevo (vea el séptimo punto).

- **Una columna de fórmula: `<gen type="formula" expr="…">`.** Antes, una expresión solo podía
  responder sí o no, y el valor en sí se descartaba. Ahora una fórmula calcula una columna a
  partir de las demás columnas de su fila: `expr="Weight / pow(Height / 100, 2)"`. `decimals=`
  redondea la respuesta; sin él, el valor se imprime completo, y un número entero sigue siendo
  entero. Una celda de origen vacía da una respuesta vacía. Un ternario da una etiqueta en lugar
  de un número: `expr="BMI > 25 ? over : normal"`. A diferencia de `running` y `stat`, una
  fórmula va en flujo. →
  [El generador `formula`](./generators/formula.md#top)
- **Un archivo de mediciones como distribución: `read="quantile"`.** Una lectura normal toma uno
  de los valores del archivo. Para mediciones, eso es incorrecto: mil importes registrados,
  estirados sobre un millón de filas, dan los mismos mil valores y nada entre ellos. Ahora
  `<gen type="file" src="amounts.txt" read="quantile"/>` ordena el archivo y lo usa como una
  regla, y una fila puede caer en cualquier punto entre dos valores vecinos. Un valor repetido
  conserva su proporción, y nada cae fuera del rango observado. `sample="exact"` no sortea los
  puntos al azar: los reparte por toda la distribución, así que a lo largo de la ejecución la
  columna reproduce la muestra sin ruido de muestreo. En Parquet, una columna así es un número:
  `INT64` con `decimals="0"` y `DOUBLE` en otro caso. →
  [`read="quantile"`](./generators/file.md#readquantile--una-muestra-medida-como-distribución)
- **Una forma para `repeat`: `lengths=`.** Antes, cada longitud de lista en una celda salía con
  la misma frecuencia, y una relación real de uno a muchos nunca es así. Ahora
  `repeat="1..6" lengths="40,25,15,10,7,3"` fija una proporción para cada longitud, empezando
  por la más corta; las proporciones suman 100. Si el número de proporciones no coincide con el
  número de longitudes del rango, la configuración se rechaza. →
  [`lengths=`](./constructs/multiple-values.md#lengths--qué-proporción-de-filas-recibe-cada-cantidad)
- **Un parámetro de distribución puede leer las columnas de al lado.** Antes, un parámetro solo
  podía ser un número. Ahora `lambda="Traffic * 0.1"` es una intensidad que fija otra columna,
  y `sd="0.1 + 0.5 * _count"` es un sensor cada vez más ruidoso a medida que avanza la
  ejecución. Una columna así sigue yendo en flujo. Un parámetro que lee una celda vacía da una
  celda vacía, y el resto de la columna no se desplaza. Una columna que no existe, o que se
  declara más abajo, es un error, `TDC240`. →
  [Un parámetro puede seguir a otra columna](./guides/statistical-distributions.md#un-parámetro-puede-seguir-a-otra-columna)
- **`fit=` en `pattern`: dónde cae un dibujo venido de un archivo.** Un archivo solo lleva una
  forma, sin unidades y sin origen. Ahora `fit="low..high"` dice en qué números se convierten
  el punto más bajo y el más alto del dibujo. Sin `fit=`, el dibujo ocupa todo el `y_range`.
  Junto a `points=`, `upper=` o `lower=`, `fit=` es un error, `TDC300`. También se corrigieron
  dos errores de los dibujos vectoriales: un SVG de un solo trazo podía caer en el fondo mismo
  del rango, y un corredor escrito en la configuración se estiraba sobre todo el rango en los
  paquetes de Python, Rust, Java y C#. →
  [`fit` — dónde cae un dibujo venido de un archivo](./generators/pattern.md#fit--dónde-cae-un-dibujo-venido-de-un-archivo)
- **`check` revisa las expresiones dondequiera que aparezcan y detecta tres errores más.** Cada
  uno de ellos pasaba antes `check`:
  - un nombre de función mal escrito en `filter=`, `expr=` o un parámetro de distribución.
    Antes, `check` solo miraba `if=`, y la ejecución se detenía con un simple
    `unknown function`, sin código y sin línea. Ahora el mensaje nombra el lugar, por ejemplo
    `in an expr= expression`;
  - `plus=` en una fecha sin `of=` (`TDC264`). Antes se ignoraba, y la columna salía como
    fechas aleatorias normales;
  - `inject=` con dos lugares para un valor, como `inject="[%]-[%]"` (`TDC021`). Antes ningún
    paquete sustituía nada, y `[Id]-[Id]` se imprimía tal cual;
  - un `percent=` que deja un valor nombrado en 0% (`TDC301`, un aviso):
    `value="a,b,c" percent="50,50"` nunca da `c`. Un cero escrito explícitamente
    (`percent="50,0,50"`) no genera aviso.

  → [Códigos de error](./reference/errors.md#top)
- **El aviso de memoria para `uniq` es ahora `TDC299`, no `TDC236`.** Antes, un mismo código
  significaba dos cosas distintas: un error (un pool lee un pool declarado más abajo) y un
  aviso (una columna `uniq` de más de 100 000 filas). Una regla de CI que filtra por `TDC236`
  no podía distinguir una configuración rechazada de una ejecución que va a guardar la columna
  en memoria. **Qué hacer:** si su filtro capturaba el aviso de memoria por `TDC236`, cambie el
  código a `TDC299`. Un filtro que capturaba el error del pool no necesita cambios. →
  [Códigos de error](./reference/errors.md#top)
- **Corregido:** `--data-path` era la fuente más débil de los archivos `@data/…` en lugar de la
  más fuerte, como promete `--help`, así que un archivo del proyecto ganaba a uno de la
  bandera; `anomaly_flag` escribía `true` junto a una celda que `missing=` había vaciado, y para
  un contador, un `timeseries` y otros tipos en línea, los motores de streaming de Python, Rust,
  Java y C# no creaban la columna de la marca en absoluto; en el paquete de npm, un
  `parent="Name"` sin valor escribía un archivo vacío con 100 000 filas y salía con código 1;
  un contador fraccionario (`<gen type="decrement" value="9.99" step="0.50"/>`) se rechazaba en
  los paquetes de Python, Rust, Java y C#, y en el paquete de npm no se podía escribir en
  Parquet; los paquetes de Python, Rust, Java y C# escribían las columnas `pattern`, `running`,
  `stat` y `formula` en Parquet como texto en lugar de números; en esos mismos cuatro paquetes,
  un parámetro de paquete fijado que lee una comprobación `<valid>` se volvía a sortear, como si
  no se hubiera dado; en el paquete de C#, `decimals=` redondeaba una mitad al dígito par en
  lugar de alejarla del cero.

## 11 de agosto de 2026 — versión 0.2.1

Una configuración con `<gen type="pattern">` sin `y_range` ya no se ejecuta: vea el tercer
punto. Muchas configuraciones que antes daban datos equivocados en silencio ahora se detienen en
`check` y dicen qué corregir.

- **`distinct="true"`: ningún valor dos veces en una celda.** Antes, `repeat=` podía tomar el
  mismo valor dos veces: `sport, sport, tech`. Ahora `distinct="true"` sortea los valores de la
  fila sin reemplazo. Funciona con cualquier generador que admita `repeat`; por defecto, las
  repeticiones siguen permitidas. El precio es la precisión de las proporciones: la columna elige
  los valores en cada fila en lugar de repartirlos exactamente sobre toda la ejecución, así que
  `percent` junto a `distinct` es un error, `TDC291`. Si la lista tiene menos valores distintos
  de los que necesita la celda, es un error, `TDC292`, no una celda más corta. →
  [Sin repeticiones dentro de una celda](./constructs/multiple-values.md#sin-repeticiones-dentro-de-una-celda-distinct)
- **`http` firma sus peticiones: `secret=`.** Antes, un servicio no podía distinguir una
  petición de TDC de la de cualquiera que llegara a su puerto. Ahora, con `secret=`, cada
  petición lleva las cabeceras `X-TDC-Timestamp` y `X-TDC-Signature` — un HMAC-SHA256 de la
  hora, la semilla, el número de filas y el cuerpo —, y la clave misma nunca se envía. Los cinco
  paquetes producen la misma firma para la misma petición. La clave sale de `env:NAME` o
  `file:PATH`; una clave escrita directamente en la configuración funciona con un aviso
  `TDC284`, y `secret=""` es un error. Una cabecera nueva, `X-TDC-Input: N`, dice cuántas
  líneas de entrada lleva una petición con `in=`: antes, un valor vacío daba un cuerpo vacío, y
  el servicio no podía distinguirlo de una petición sin entrada. Más tarde, la firma pasó a
  cubrir el desplazamiento y el total (0.4.0), y después el método y la ruta (0.5.0). →
  [Probar que la petición viene de TDC](./generators/http.md#probar-que-la-petición-viene-de-tdc)
- **`pattern` exige `y_range` y escala el lienzo, no la línea.** Antes, un dibujo sin `y_range`
  daba coordenadas crudas, y la escala salía de la propia línea: su punto más bajo se convertía
  en el mínimo, y el más alto en el máximo. Por eso una ondulación de diez unidades y una
  montaña que ocupaba todo el lienzo daban los mismos números, y una línea horizontal a media
  altura salía como ceros. Ahora la escala es el lienzo: el marco de un PNG o un SVG y, para los
  puntos de la configuración, un tablero 0..100. Una línea en 50 es el centro de cualquier
  rango. Una fila lee el valor donde su línea vertical cruza el dibujo, no una media del tramo
  que la rodea, e `interp="step"` llega hasta el último punto dibujado. **Qué hacer:** añada
  `y_range` dondequiera que falte, y vuelva a dibujar en un tablero 0..100 los puntos escritos
  en la configuración. `check` nombra cada uno de esos lugares (`TDC293`). →
  [`y_range` — la escala, y es obligatoria](./generators/pattern.md#y_range--la-escala-y-es-obligatoria)
- **`===` y `!==` comparan caracteres.** Antes comprobaban «el mismo tipo y el mismo valor», y
  toda columna en TDC es texto. Así, para una columna `N` con el valor `1`, la condición
  `N === 1` era falsa en todas las filas, y las filas que debía marcar simplemente faltaban.
  Ahora `===` pregunta si los dos lados se imprimen igual, y `==`, como antes, si son el mismo
  número. También se corrigieron dos casos vecinos: `Total == 100` es ahora verdadero para
  `100.00` (antes era falso, aunque `Total > 99` era verdadero), e `if="1 - 1"` es falso en
  todos los paquetes (antes era falso en tres y verdadero en dos). →
  [`===` — el mismo texto](./reference/comparison.md#--el-mismo-texto)
- **`check` rechaza configuraciones que antes daban datos equivocados en silencio.** Cada una
  se ejecutaba sin decir nada:
  - un atributo que este generador no lee. `<gen type="number" from="1000" to="9999"/>`
    imprimía `3 4 4 6`; ahora `TDC015` nombra el generador al que pertenece el atributo. Lo
    mismo vale para otros once atributos, como `format`, `length` y `decimals`;
  - `uniq="true"` junto a `mask=`, `case=`, `missing=`, `repeat=`, `separator=` o `anomaly=`
    (`TDC267`). Se descartaban, y una columna con máscara salía sin ella;
  - `percent=` junto a `order="sequential"` (`TDC271`). `percent="98,1,1"` en 100 filas daba
    34 / 33 / 33;
  - dos formas de escribir un mismo rango de fechas en un mismo `<gen>` (`TDC280`): una
    funcionaba y las demás se descartaban; un rango que termina antes de empezar (`TDC281`):
    los extremos se intercambiaban;
  - un segundo `<env>` o `<block>` (`TDC270`). Se descartaba entero;
  - un `value=""` vacío. Los paquetes lo entendían de formas distintas: `number` imprimía
    números aleatorios en cuatro paquetes, e `increment` en el paquete de npm contaba desde
    cero;
  - `decimals=` en un `number` sin rango o junto a `length=`, y un `first_zero="false"` que el
    rango no puede cumplir (`TDC277`–`TDC279`).

  → [Códigos de error](./reference/errors.md#top)
- **Parámetros de paquetes: `base=` funciona, y el ancho se comprueba.** Antes,
  `<gen type="template" value="common.payment.card.pan" base="4111111111111"/>` daba `TDC015`,
  porque `base` es un atributo de `running` y `timeseries`. Así, `check` rechazaba el parámetro
  en 39 paquetes que construyen un número alrededor de un prefijo dado: ISBN13, IMEI, IBAN y
  números de tarjeta. Ahora el parámetro del paquete se acepta. Un parámetro de ancho equivocado
  es un error, `TDC276`: antes, `prefix="12345"` en `usa.finance.aba_routing` detenía la
  ejecución sin código, y `tail="678"` daba en silencio seis dígitos en lugar de un número de
  ruta bancaria. Se renombraron tres parámetros que no se podían fijar: `user` en
  `common.internet.email` (antes, `local="bob"` elegía un locale, no el nombre antes de la
  `@`), `kind` en los paquetes de nombres de calles y `serial` en `france.docs.nir`. →
  [Parámetros](./generators/template.md#parámetros)
- **`anomaly_flag` marca lo que pasó, y un pico conserva el formato de la columna.** Antes, la
  marca señalaba la fila elegida para un pico aunque el valor no cambiara: una columna de
  apellidos `type="template"` recibía `true` junto a un apellido normal. Ahora la marca sigue al
  resultado. Un pico conserva el ancho de `length=` y el número de decimales de `decimals=`:
  antes, aparecía `117` entre `00014 00046`, y `6.445` entre `85.66 40.97`. Los motores de
  streaming de Python, Rust, Java y C# no creaban la columna de la marca para `type="text"` ni
  para las columnas ponderadas, y `${{Flag}}` llegaba a la salida tal cual. `anomaly_flag` en un
  `<gen>` que es solo una parte de una secuencia es ahora un error, `TDC283`: antes, la columna
  de la marca no aparecía. →
  [La columna de verdad de referencia — `anomaly_flag`](./guides/anomalies.md#la-columna-de-verdad-de-referencia--anomaly_flag)
- **Corregido:** en el paquete de npm, una ejecución repartida entre procesos — por sí sola, al
  ser grande, o con `--jobs` — perdía el `local=` de la configuración, los paquetes instalados y
  la carpeta de la configuración, así que justo después del umbral el archivo salía en otro
  idioma; el filtro `group:` ponía un separador dentro de la parte fraccionaria de un número
  (`1 970 .30`), y ahora agrupa solo la parte entera: `1 234 567.89`; en el paquete de Python,
  `timeout=` en `http` se leía en milisegundos y valía 10 s por defecto — ahora son segundos y
  30 s, como en los demás; `uniq="True"` con mayúscula no hacía nada, en silencio; un archivo
  Parquet declara ahora el orden de clasificación de sus columnas — sin él, Spark, Hive e Impala
  no usaban las estadísticas de columna y leían cada grupo de filas entero; en el paquete de
  npm, `-o out.parquet` en una configuración con `http` escribía texto; en el paquete de Rust,
  `${{_item_id}}` en dos líneas `<line each>` seguía el orden alfabético de los nombres de las
  secuencias en lugar del orden en que se declararon.

## 7 de agosto de 2026 — versión 0.2.0

Las expresiones de `if=` se convirtieron en un lenguaje, y las fechas ganaron intervalos y un
eje de calendario. La versión salió con un mismo número en npm, PyPI, crates.io, Maven Central y
NuGet, y todo lo de abajo funciona en los cinco paquetes.

- **`if=` es ahora un lenguaje, no solo comparaciones.** Antes, `if=` sabía comparar. Ahora
  tiene aritmética y `%`, contadores de fila como números (`_count % 2 == 0`), las funciones
  `abs`, `round`, `min`, `max` y otras, la prueba `Country in [US, CA, MX]`, pruebas de texto
  como `contains` y `starts_with`, y el operador ternario `a ? b : c`. TDC calcula `sqrt`,
  `exp`, `log`, las funciones trigonométricas, `gamma` y otras funciones por su cuenta, en lugar
  de tomarlas de la plataforma, así que los cinco paquetes coinciden hasta el último bit. Los
  números enteros siguen siendo enteros más allá de 2^53: `9007199254740993 == 9007199254740992`
  es falso, y la diferencia es 1. Antes, las dos respuestas eran incorrectas. →
  [Funciones](./reference/expressions.md#funciones)
- **`<gen type="stat">` — un número para toda la ejecución, en cada fila.** Antes no había
  forma de preguntar si una fila está por encima de la media: la media no se conoce hasta que
  existe la última fila. Ahora `op=` — `sum`, `mean`, `median`, `min`, `max`, `count` o `stddev` —
  calcula el número sobre una columna declarada más arriba y lo pone en cada fila. `stat` no
  sortea nada, así que las demás columnas no cambian. →
  [`stat` — un número para toda la ejecución](./generators/stat.md#top)
- **Una fecha medida desde otra fecha, y una fecha que avanza por pasos.** Antes, una fecha solo
  podía sortearse de un rango. Ahora `of=` y `plus=` dan un intervalo: ingreso y alta, pedido y
  envío. `plus="3..10d"` sortea una distancia nueva en cada fila, `plus="7d"` da siempre la
  misma distancia, y los límites negativos cuentan hacia atrás. El desplazamiento lee el valor
  de la columna, no el texto impreso, así que una fuente con el formato `MMMM D`, sin año, se
  desplaza igual de bien, y un mes se cuenta según el calendario: desde el final de enero, cae
  en el último día de febrero. `order="sequential"` recorre el rango según el calendario:
  `step=` fija el paso (`15m`, `1h30m`, `3mo`), `weekdays="mon..fri"` deja solo algunos días, y
  un eje sin límite superior crece con la ejecución. →
  [Un intervalo](./generators/date.md#un-intervalo-una-fecha-medida-desde-otra-fecha),
  [un eje de fechas](./generators/date.md#un-eje-de-fechas-recorrer-el-rango-en-vez-de-sortear-de-él)
- **Una lista dentro de una fila: `<split>` y `at()`.** Antes, una columna con `repeat=` llegaba
  a una expresión como texto unido, y nada podía volver a separarla, así que no se podía
  escribir una suma de «cantidad × precio» sobre los artículos de un pedido. Ahora `<split>` en
  `<compute>` divide una cadena en una lista: es lo inverso de `<join>`. `at()` en una expresión
  toma el n-ésimo elemento de una lista de la fila, y los errores — no es una lista, un índice
  negativo o fraccionario — ahora se nombran en lugar de dar una columna vacía. Desde 0.5.1, las
  funciones de listas leen una columna con `repeat=` sin dividirla. →
  [`<split>`](./compute/lists.md#split--una-cadena-a-una-lista),
  [Listas dentro de una fila](./reference/expressions.md#listas-dentro-de-una-fila)
- **`<assert that="…" says="…"/>` — una configuración comprueba su propia salida.** Una
  afirmación sobre toda la ejecución va en `<env>` junto a `<uniq>` y `<distinct>`. Por ejemplo,
  `percent="70"`, un filtro `parent=` y una condición juntos pueden dejar un 42 por ciento en el
  archivo, y antes nada lo decía. Si la condición se cumple, no pasa nada. Si no, la ejecución
  se detiene antes de la primera fila, imprime su frase de `says=` y sale con código 1. →
  [`<assert>`](./constructs/self-checking.md#top)
- **`check` es más estricto y sabe responder en breve.** `check --brief` imprime una línea por
  mensaje: para un script, no para una persona. Pasan a ser errores estas configuraciones, que
  antes daban una columna de aspecto correcto: un `<mask>` sin patrón (`TDC256`), `decimals=`
  junto a `include=` o `exclude=` (`TDC255`), un atributo de `<gen>` que este tipo no lee
  (`TDC015`) y una etiqueta de cierre que no coincide con la de apertura. Una etiqueta inventada
  se rechaza en todas partes con las mismas palabras. Una proporción de `percent` menor que una
  fila — el 10% de cinco filas — es ahora un aviso, `TDC251`; antes, el motor la descartaba en
  silencio. → [`tdcv2 check`](./reference/cli.md#tdcv2-check)
- **Paquetes: las direcciones `person.*` en diez locales, no en dos.** El paquete ucraniano
  recibió los datos básicos de personas y las fechas; las formas masculinas y femeninas de
  apellidos y patronímicos coinciden línea a línea. El paquete chino estaba montado como paquete
  de idioma, aunque sus datos son de un país, así que no se podía usar. Ahora es el paquete de
  país `china` y el paquete de idioma `zh-cn`. →
  [Datos de personas](./generators/template.md#datos-de-personas)
- **Corregido:** un grupo `uniq` al que no le alcanzan los valores para `count` ahora lo dice
  antes de ocupar memoria — antes, dos listas de diez valores y `count="1000000000"` caían con
  un volcado de memoria —; una fecha medida desde una fecha con `order="sequential"` salía
  vacía; en el paquete de npm, `${{Name}}` en `<before>`, `<after>` y las etiquetas vecinas
  ahora se sustituye, como en los otros cuatro; los tipos del paquete de npm ya no prometen
  `require()`, ya que el paquete funciona solo como ESM.

## 4 de agosto de 2026 — versión 0.1.7

Nuevo: un `<switch>` dentro de un `<case>`. **Los valores de dos tipos de configuración cambian
en esta versión**: con una proporción dentro de una rama de `<switch>`, o con `local="ru"`, la
misma configuración con la misma semilla imprime filas distintas que en 0.1.6.

- **Un `<switch>` dentro de un `<case>`.** Una rama puede contener una segunda tabla de consulta
  entera, para un valor que depende de dos columnas: de `a` y, para un valor de `a`, también de
  `b`. Antes hacía falta una secuencia aparte para cada combinación, más una expresión que
  eligiera entre ellas. Un `<switch>` anidado también funciona en un `<case>` de un `<mix>`. Un
  `name` en él es un error (`TDC245`), y su `<default>` cubre las filas de su propia rama que no
  coinciden con ninguna clave.
  → [Un `<switch>` dentro de un `<case>`](./constructs/switch.md#un-switch-dentro-de-un-case)
- **Una proporción dentro de una rama de `<switch>` se cuenta sobre las filas de esa rama.**
  Antes, `<mix percent="20,80">` dentro de `<case is="a">` repartía su 20% sobre toda la
  ejecución, y los valores que caían en filas de otra rama se perdían. Una rama de cinco filas
  recibía 0, 1 o 2 valores en lugar de uno, y en 23 ejecuciones de cada 100 no recibía ninguno.
  Ahora la proporción es exacta dentro de la rama. Una rama con una sola clave sigue yendo en
  flujo. Una proporción en una rama con varias claves (`is="a|b"`) o en `<default>` pasa la
  configuración al motor en memoria.
  → [Una proporción dentro de una rama](./constructs/switch.md#una-proporción-dentro-de-una-rama)
- **Los nombres rusos son más completos.** Las listas de nombres de `local="ru"` se ampliaron
  hasta el tamaño de las inglesas, así que los nombres que salen de ellas cambian con la misma
  semilla.
- **Java: la dependencia ya no arrastra el compilador de ANTLR.** Antes, el paquete de Maven
  Central exigía `org.antlr:antlr4` y, detrás de él, ICU4J: unos 34 MB de herramientas de
  compilación. El jar de la línea de comandos ocupaba 16,68 MB. Ahora la única dependencia es
  `antlr4-runtime`, y el jar ocupa 1,24 MB.
  → [Cómo obtenerlo](./bindings/java.md#cómo-obtenerlo)
- **Corregido:** `--jobs` ya no corta una ejecución que termina bien en un solo hilo, porque el
  motor para esa configuración se elige ahora antes de empezar; Python y Rust comprueban el
  contenido del `<case>` y del `<default>` de un `<switch>`, donde antes ejecutaban una
  configuración que el paquete de npm rechazaba.

## 3 de agosto de 2026 — versión 0.1.6

- **El paquete de Rust vuelve a llevar los paquetes de datos.** La versión 0.1.5 salió sin el
  juego inicial incrustado, y `cargo install tdcv2` daba un programa que respondía a cualquier
  `type="template"` con `no data packs found`. Esa versión se retiró de crates.io, y la 0.1.6
  lleva los 489 archivos incrustados. Los otros cuatro paquetes estaban bien en la 0.1.5. Se
  publicaron como 0.1.6 sin cambios, para que los cinco sigan compartiendo un mismo número de
  versión. → [Cómo obtenerlo](./bindings/rust.md#cómo-obtenerlo)

## 3 de agosto de 2026 — versión 0.1.5

- **Rust: el total acumulado funciona.** Antes, una configuración con `<gen type="running">`
  fallaba en Rust y funcionaba en los otros cuatro. El motor de flujo rechaza una configuración
  así, y los otros cuatro pasaban la ejecución al motor en memoria, pero Rust no. Ahora sí lo
  hace. Una configuración que nombra ella misma el motor de flujo (`engine="2"`,
  `mode="stream"`) sigue recibiendo el rechazo.
  → [Qué motor lo ejecuta](./generators/running.md#qué-motor-lo-ejecuta)
- **Rust: `-o` en el motor de flujo ya no guarda toda la salida en memoria.** Antes, la memoria
  crecía con el número de filas, hasta 1 051 MB para 2 000 000 filas. Ahora las filas se
  escriben en el archivo una a una, y cualquier tamaño entre 10 000 y 2 000 000 filas ocupa
  4 MB. Los bytes son los mismos.
- **Corregido:** el rechazo de `uniq` en un número nombraba cuatro de los cinco atributos que lo
  impiden y omitía `first_zero=`, que es como un número obtiene un ancho fijo; con
  `order="sequential" cycle="false"`, el mensaje sobre una fuente que se agotó nombra la fila en
  la que se agotó, donde antes una configuración con `count="6"` sobre un archivo de cuatro
  líneas recibía `only 4 values for 5 rows`.

## 3 de agosto de 2026 — versión 0.1.4

- **Las cinco implementaciones buscan los paquetes de datos con una sola regla.** Antes, la
  misma configuración, ejecutada fuera de una copia del repositorio, obtenía nombres polacos en
  npm, Rust y C#, y en Python y Java un error que decía que la dirección `pl.person.lastName` no
  existía. Ahora el orden es el mismo en todas: la carpeta que nombra `TDCV2_PACKS`, luego el
  código fuente de TDC desde el que se compiló el programa y luego el juego inicial dentro del
  paquete. Una carpeta suya que simplemente se llame `data/packs` ya no se toma por error.
  → [De dónde sale la capa base](./data-packs/installing-packs.md#de-dónde-sale-la-capa-base)
- **Un paquete de datos rechaza lo que no puede cumplir.** `uniq=` y `order=` describen la
  columna entera, y un paquete de datos responde con un valor por fila. Antes los cinco los
  aceptaban y no hacían nada; ahora son un error. Un `<mix>` dentro de la `<sequence>` de un
  paquete de datos también se rechaza, como en una configuración. Antes, el paquete de npm
  imprimía el marcador `${{…}}` directamente en los datos, y la ejecución parecía correcta.
  `<distinct>` en un paquete de datos funciona como antes.
  → [Un generador que llama a otro generador](./data-packs/writing-your-own.md#un-generador-que-llama-a-otro-generador)
- **Un paquete de datos no puede acceder a la red ni a archivos, ahora en los cinco.** El cuerpo
  de un paquete de datos puede usar los ocho generadores que producen un valor por sí mismos
  (`text`, `number`, `regex`, `advanced_regex`, `symbol`, `date`, `increment` y `decrement`),
  más `template` dentro de una `<sequence>`. El paquete de npm siempre rechazó los demás, pero
  Python, Java, C# y Rust terminaban con código 0 y una línea vacía ante un paquete de datos con
  `<gen type="http">`. Ahora los cinco lo rechazan y nombran el generador.
  → [Un generador que llama a otro generador](./data-packs/writing-your-own.md#un-generador-que-llama-a-otro-generador)
- **Se retira `src="pkg:…"` de los generadores `file` y `pattern`.** Leía un archivo de un
  paquete de npm instalado, así que solo funcionaba en npm. Ahora `pkg:@scope/name/file.txt` es
  un nombre de archivo corriente, y la ejecución se detiene con el error habitual de una fuente
  que no se puede leer. Para usar datos de un paquete ajeno, use un paquete de datos: funcionan
  en los cinco. → [Paquetes de datos](./data-packs/overview.md#top)
- **Corregido:** dos archivos con una misma dirección (`a.txt` y `a.tdc` en una carpeta) son
  ahora un error en los cinco, donde Python, Java, C# y Rust leían el `.txt` en silencio; un
  `<gen>` sin `type=` en un paquete de datos recibe un mensaje que dice exactamente eso, donde
  antes esos cuatro respondían con un `is not ported yet` interno.
  → [Errores y archivos ignorados](./data-packs/writing-your-own.md#errores-y-archivos-ignorados)

## 2 de agosto de 2026 — versión 0.1.3

Las cinco implementaciones — TypeScript, Python, Java, C# y Rust — salieron juntas, con un
mismo número de versión.

- **TDC para Java, C# y Rust.** Antes TDC se instalaba desde npm y PyPI. Ahora se suman Maven
  Central, NuGet y crates.io, y los cinco paquetes comparten un número de versión: el mismo
  número significa el mismo motor. El juego inicial de paquetes de datos (`common`, `en` y
  EE. UU.) va incrustado también en el programa de Rust, así que `cargo install tdcv2` funciona
  sin ningún otro archivo. Una carpeta de paquetes de datos en disco sigue teniendo prioridad
  sobre el juego incrustado.
  → [Instalación](./getting-started/installation.md#top)
- **Quick API en los cinco.** Antes, un valor suelto sin configuración solo se podía obtener en
  npm y Python. La forma es la que le conviene a cada lenguaje: en C#, `tdc.person.lastName()`;
  en Java y Rust, la dirección como cadena, `tdc.get("person.lastName")`. La cadena es a
  propósito: también sirve para la dirección de un paquete de datos descargado después de la
  compilación, como `tdc.get("ru.person.lastName")`. Con la misma semilla y la misma dirección,
  el valor es el mismo en los cinco. → [Quick API](./getting-started/quick-api.md#top)
- **Los parámetros de un paquete de datos funcionan en los cinco.**
  `<gen type="template" value="common.internet.email" domain="example.test"/>` pone su propio
  dominio en lugar de la secuencia `domain` del paquete de datos. Antes esto solo funcionaba en
  npm, y los otros cuatro rechazaban la configuración con `TDC015`.
  → [Parámetros](./generators/template.md#parámetros)
- **Los errores en los parámetros de un paquete de datos ya no pasan en silencio.** Un parámetro
  en un paquete de datos que es una lista simple (`value="person.lastName" domain="x"`) antes no
  hacía nada ni decía nada. Ahora es un error, porque una lista no tiene parámetros. Una
  dirección sin locale (`person.lastName`) ahora se comprueba igual que una completa
  (`common.…`); antes solo se comprobaban las completas. → [Códigos de error](./reference/errors.md#top)
- **`<tdc version="…">` es la versión del lenguaje, no del paquete.** Antes, la versión más alta
  que aceptaba el paquete de npm subía con cada publicación: `<tdc version="0.1.3">` pasaba en
  npm y los otros cuatro lo rechazaban con `TDC005`. Ahora el techo es `0.1.0` en los cinco, y
  solo sube cuando el lenguaje gana algo que una versión anterior no habría entendido. **Qué
  hacer:** si una configuración dice `version="0.1.1"` o más, ponga `0.1.0` o quite el atributo.
  → [`version` (alias `v`)](./core-concepts/configuration.md#version-alias-v)

## 2 de agosto de 2026 — versión 0.1.2

- **TDC para Python: `pip install tdcv2`.** Antes TDC solo estaba en npm. El mismo número de
  versión significa el mismo motor: `tdcv2 0.1.2` de PyPI y de npm dan los mismos bytes con la
  misma configuración.
  → [Cómo obtenerlo](./bindings/python.md#cómo-obtenerlo)
- **Quick API en Python.** `from tdcv2 import tdc`, y luego `tdc.person.lastName()`,
  `tdc.person.lastName.many(5)` o `tdc.gen.number("18..80")`. Con la misma semilla y la misma
  dirección, el valor es el mismo que en npm. `seed()` y `locale()` devuelven un objeto nuevo en
  lugar de cambiar uno compartido, así que dos pruebas pueden tener dos semillas distintas a la
  vez. → [Quick API](./getting-started/quick-api.md#top)
- **Una dirección de un paquete de datos no instalado nombra el paquete y el comando que lo
  instala.** Antes, `tdc.lang.ru.person.lastName()` en una instalación nueva respondía
  `Did you mean "en.person.lastName"?`. Esa respuesta proponía inglés a quien había pedido ruso,
  como si la dirección tuviera una errata. Una errata dentro de un paquete de datos instalado
  sigue recibiendo la dirección más cercana.
  → [Una dirección no instalada lo dice](./getting-started/quick-api.md#una-dirección-no-instalada-lo-dice)

## 2 de agosto de 2026 — versión 0.1.1

- **La página del paquete en npm muestra las dos formas de trabajar con TDC:** obtener un valor
  con una llamada a `tdc.person.lastName()`, o describir un conjunto de datos en una
  configuración. Son dos herramientas sobre los mismos datos, y la página empieza con la
  elección entre ellas.
  → [Formas de usar TDC](./getting-started/ways-to-use.md#top)

## 2 de agosto de 2026 — versión 0.1.0

La primera versión pública: el paquete `tdcv2` en npm (`npm install tdcv2`), con una
biblioteca para Node.js y el comando `tdcv2`. TDC construye datos de prueba a partir de una
configuración `.tdc`. Usted describe las columnas, sus proporciones y los vínculos entre
ellas, y TDC imprime filas en el formato de texto que necesite. Aún no había paquetes para
otros lenguajes: Python llegó en la 0.1.2, y Java, C# y Rust en la 0.1.3.

- **Una configuración describe el conjunto de datos entero.** Una columna es una `<sequence>`,
  y una línea de salida es una `<line>` con `${{Name}}`, así que el formato puede ser cualquier
  texto: CSV, JSON, SQL o Markdown. `percent=` fija proporciones exactas: `42,58` sobre 100
  filas son exactamente 42 y 58. `parent=` llena una columna solo donde el padre dio el valor
  indicado, y las proporciones dentro de ella se cuentan sobre esas filas. `if=` y `<switch>`
  eligen un valor según otras columnas, y `uniq` impide que los valores se repitan. La misma
  semilla da los mismos bytes. Sin semilla, cada ejecución es nueva, y la semilla que imprime
  reproduce esa ejecución.
  → [Secuencias](./core-concepts/sequences.md#top)
- **Generadores:** `text`, `number`, `date`, `file` (las líneas de un archivo o una columna de
  un CSV; `row=` toma campos de una misma línea del CSV), `template` (datos de los paquetes de
  datos, como nombres y países), `regex` y `advanced_regex` (el segundo con elección ponderada,
  `(?%{70:A;30:B})`), `symbol` (una cadena de un alfabeto con nombre: cirílico, griego, hebreo
  o kana), `increment` y `decrement`, y `pattern` (valores a lo largo de una curva de un dibujo
  PNG o SVG).
  → [Los generadores](./generators/overview.md#los-generadores)
- **Identificadores, mediante `<gen type="preset">`:** UUID, IBAN, números de tarjeta, ISBN,
  IMEI, VIN, el SSN de EE. UU., el PESEL polaco, el SNILS y el INN rusos, el CPF brasileño, los
  números de IVA de todos los países de la UE y decenas más, con dígitos de control correctos
  donde los hay. Más tarde, `preset` se sustituyó por rutas de `template`, como
  `common.id.uuid`.
  → [Identificadores técnicos](./generators/template.md#identificadores-técnicos)
- **`<pool>`: una fila se refiere a un registro entero.** Un pool es una tabla pequeña que se
  construye antes de las filas de salida. Una secuencia saca de él un registro entero, y los
  campos se leen como `${{Ref.field}}`, así que dos campos de una misma referencia en una fila
  siempre vienen del mismo registro. `filter=` acota la elección (`filter="price <= Budget"`),
  y un registro de un pool puede contener un registro de otro.
  → [Pools](./pools/overview.md#top)
- **Totales acumulados.** `accumulate="sum"` (o `min`, o `max`) convierte una lista `repeat` en
  una celda, `100, 150, 150`, en `100, 250, 400`. `<gen type="running" of="Op">` arrastra un
  total por la columna: `base=` fija el valor inicial, y `reset=` vuelve a empezar el total
  para cada grupo.
  → [`running`](./generators/running.md#top)
- **Una secuencia compone su propio valor.** Las etiquetas `<gen>` sin nombre y el texto de
  `<data>` entre ellas se unen en `${{Name}}`, como un nombre de pila, un espacio y un apellido.
  Un `<gen>` con nombre sigue siendo un campo al lado. `<data name="source">import</data>` es un
  campo constante en cada registro. A diferencia de un `<gen type="text">` con el mismo valor,
  no gasta números aleatorios, así que las columnas que vienen después no se desplazan.
  → [Una secuencia compuesta por valor](./core-concepts/sequences.md#una-secuencia-compuesta-por-valor)
- **El comando `tdcv2`.** `tdcv2 data.tdc` imprime los datos o los escribe en un archivo
  (`-o out.csv`), y `--seed`, `--count` y `--locale` sustituyen los valores de la
  configuración. `tdcv2 check` comprueba una configuración sin ejecutarla, y un error en una
  configuración detiene también la ejecución, en lugar de dar datos equivocados en silencio.
  `tdcv2 pack` abre un selector de paquetes de datos a pantalla completa, con un mapa de los
  continentes y una búsqueda. → [Referencia de la CLI](./reference/cli.md#top)
- **Una biblioteca para Node.js.** La clase `TDC` toma una configuración de un archivo o de una
  cadena. Devuelve el resultado como texto, mediante `toString()`, `writeFile()`,
  `toIterator()` o el flujo `toStream()`, o como objetos, mediante `toArray()` y
  `getAt(index)`. Los valores sueltos sin configuración venían de `tdc.gen.*`
  (`tdc.gen.person.firstName()`, `tdc.gen.id.uuid()`); más tarde ocupó su lugar la
  [Quick API](./getting-started/quick-api.md#top).
  → [Métodos terminales](./bindings/typescript.md#métodos-terminales)

---

← Anterior: [Introducción](./intro.md#top) · **[Contenido](./README.md#top)** · Siguiente: [Instalación](./getting-started/installation.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/whats-new)**
