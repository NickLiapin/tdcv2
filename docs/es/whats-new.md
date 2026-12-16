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
  [Tres casos donde la inferencia se omite](./guides/typed-output-parquet.md#tres-casos-donde-la-inferencia-se-omite-a-propósito)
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
- **El registro de paquetes tiene 294 conjuntos.** Ya se pueden descargar el chino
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

---

← Anterior: [Introducción](./intro.md#top) · **[Contenido](./README.md#top)** · Siguiente: [Instalación](./getting-started/installation.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/whats-new)**
