<a name="top"></a>

[English](../../reference/cli.md#top) · [Русский](../../ru/reference/cli.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/reference/cli)**

← Anterior: [Cree su propio paquete](../data-packs/writing-your-own.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Etiquetas](./tags.md#top) →

---

# Referencia de la CLI

Toma un config `.tdc`, genera y escribe el resultado en un archivo o en stdout — sin escribir código.

```bash
tdcv2 <input.tdc> [options]
```

> [!NOTE]
> **De dónde sale `tdcv2`**
>
> `pip install tdcv2` y `cargo install tdcv2` dejan el comando `tdcv2` en su PATH, desde el
> mismo paquete que lleva la biblioteca. `npm install -D tdcv2` lo deja en `node_modules/.bin`
> del proyecto, así que ahí escriba `npx tdcv2`. Maven y NuGet no tienen equivalente del `bin`
> de npm, así que en Java y C# la línea de comandos es un segundo artefacto;
> [Instalación](../getting-started/installation.md#top) tiene la pestaña de cada uno. Un alias hace que todos los comandos de esta página se lean igual. Todo lo de abajo
> funciona igual en cualquier implementación.

Además de generar, la CLI tiene `tdcv2 init` y `tdcv2 pack` para la configuración inicial
y los datos — vea [Instalar packs](../data-packs/installing-packs.md#top) — más `tdcv2 check`
([abajo](#tdcv2-check)) y `tdcv2 format` ([abajo](#tdcv2-format)).

## Opciones

| Opción                  | Qué hace                                                                                                                                                                                                                                                                                                                                                                         |
| :---------------------- | :------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `-o, --output <path>`   | Escribe en un archivo. Sin ella, imprime en stdout. Una ruta terminada en `.parquet` selecciona el escritor [Parquet](../guides/typed-output-parquet.md#top) — es la única forma de obtenerlo. El archivo aparece solo cuando la corrida termina: se escribe como `<path>.partial` y se renombra, así que una corrida que falla, o que se detiene con Ctrl-C o `kill`, deja intacto el archivo existente y no crea ninguno. Un `<path>.partial` que ya está ahí pertenece a otra corrida y no se toca: la segunda corrida escribe en `<path>.2.partial` |
| `--seed <seed>`         | Sobrescribe el `seed` de `<env>`                                                                                                                                                                                                                                                                                                                                                 |
| `--count <n>`           | Sobrescribe el `count` de `<env>` — un entero no negativo, solo dígitos, hasta 2147483647                                                                                                                                                                                                                                                                                                          |
| `--locale <loc>`        | Sobrescribe el locale (por omisión `en`)                                                                                                                                                                                                                                                                                                                                         |
| `--now <date>`          | Fija el reloj que leen `today`, `now` y `b_day`                                                                                                                                                                                                                                                                                                                                  |
| `--data-path <dir>`     | Agrega una carpeta de datos para `@data/…` (repetible)                                                                                                                                                                                                                                                                                                                           |
| `--jobs <n>`            | Cantidad de hilos de trabajo, un entero positivo (por omisión lo decide TDC; Rust lo acepta y corre en un solo hilo)                                                                                                                                                                                                                                                             |
| `--mode <memory\|disk>` | Motor: `disk` (por omisión) o `memory`                                                                                                                                                                                                                                                                                                                                           |
| `--engine <1\|2\|3>`    | Forzar un motor específico (avanzado)                                                                                                                                                                                                                                                                                                                                            |
| `--disk`                | Atajo de `--mode disk` — ya es el valor por omisión                                                                                                                                                                                                                                                                                                                              |
| `--progress`            | Escribe `<output>.progress`, un pequeño archivo JSON de estado (necesita `-o`)                                                                                                                                                                                                                                                                                                   |
| `--stream`              | Alias heredado de `--engine 2`                                                                                                                                                                                                                                                                                                                                                   |
| `-h, --help`            | Muestra la ayuda                                                                                                                                                                                                                                                                                                                                                                 |
| `-v, --version`         | Muestra la versión                                                                                                                                                                                                                                                                                                                                                               |

Las opciones largas también aceptan `=`: `tdcv2 demo.tdc --output=out.csv --count=100`.

En los ejemplos de abajo se usa este `demo.tdc`:

```xml
<tdc>
  <env count="10" seed="demo" local="en">
    <sequence name="Id"><gen type="increment" value="1"/></sequence>
    <sequence name="City"><gen type="text" value="Moscow,Berlin,Paris" order="sequential"/></sequence>
    <sequence name="Status"><gen type="text" value="new,active,closed"/></sequence>
    <before><line><data>Id,City,Status</data></line></before>
  </env>
  <block><line><data>${{Id}},${{City}},${{Status}}</data></line></block>
</tdc>
```

`tdcv2 demo.tdc`

```
Id,City,Status
1,Moscow,active
2,Berlin,closed
3,Paris,new
4,Moscow,active
5,Berlin,new
6,Paris,closed
7,Moscow,active
8,Berlin,closed
9,Paris,active
10,Moscow,new
```

## `--seed` — cambiar la aleatoriedad

El config trae una semilla fija, pero usted quiere otro conjunto de valores sin tocar el
archivo. `--seed` lo sobrescribe: las columnas de contador (`Id`) y de recorrido cíclico
(`City`) no dependen de la semilla, así que solo cambia `Status`.

## `--count` — cuántas filas

`--count 4` renderiza cuatro filas, y son las cuatro primeras de las diez de arriba:
cada columna, `Status` incluida, continúa la misma serie sea cual sea el conteo. Las
partes como `percent` son exactas en cada ventana completa de filas: 10 para decenas enteras,
100 para cualquier porcentaje entero. Lo que describe toda la ejecución sí cambia con el conteo: `uniq`, un `stat`, un
`pattern` estirado sobre la ejecución y los nombres integrados como `_total` y `_last`. Vea
[Determinismo y proporciones](../core-concepts/determinism.md#una-ejecución-larga-empieza-por-la-corta).

## `--output` — escribir en un archivo

`-o` (o `--output`) escribe en un archivo; a stdout no sale nada:

```bash
tdcv2 demo.tdc -o out.csv
```

## `--locale` — el idioma de los datos de plantilla

Los generadores de plantilla (nombres, ciudades) usan inglés por omisión; `--locale ru`
cambia todo el archivo al ruso, posición por posición. Una dirección sin datos en ese idioma se
rechaza antes de la primera fila (`TDC217`).

## `--now` — fijar el reloj

Algunos generadores leen el reloj: `value="today"`, `value="now"`, `person.b_day` (una
ventana de edad medida hacia atrás desde hoy) y un generador `date` al que no se le dieron
límites. Está pensado así — un cumpleaños que sigue a la fecha de hoy es justamente el
punto. Pero eso vuelve al reloj una entrada de la corrida junto al config y la semilla,
y la única que no se puede anotar. El mismo archivo con la misma semilla le da otras
filas mañana.

`--now` la anota:

```bash
tdcv2 people.tdc --seed demo --now 2026-04-23 -o out.csv
```

Corra eso dentro de un año y obtiene los mismos bytes. Quite la bandera y la corrida lee
el reloj real, que es lo que quiere en producción y no lo que quiere en una prueba.

El valor es una fecha en la misma sintaxis que toma `<gen type="date" value="…">`:
`2026-04-23`, o `2026-04-23T09:30:00` cuando importa la hora. No hay zona horaria: toda
fecha en TDC es UTC. Un valor que TDC no puede leer es un error, no un regreso silencioso
al reloj real:

```
tdcv2: invalid --now "yesterday" — expected YYYY-MM-DD or YYYY-MM-DDTHH:mm:ss (UTC)
```

## `--data-path` — datos externos

Cuando un config lee `src="@data/…"`, la CLI necesita saber dónde está la carpeta
`data/`. Se le indica con `--data-path`. La opción es repetible, y las carpetas se recorren de
la última a la primera: si dos de ellas tienen el mismo archivo, gana la carpeta indicada en
último lugar.

```bash
tdcv2 demo.tdc --data-path ./data --data-path ./private-data -o out.csv
```

Una ruta relativa simple como `src="names.txt"` se busca primero junto al archivo `.tdc`
y después en las carpetas de `--data-path`, en ese mismo orden.

## Velocidad y motores — `--jobs`, `--mode`, `--engine`

Normalmente no necesita ninguno de estos: TDC elige el motor a partir del config y decide
por su cuenta si paralelizar. En resumen:

- **`--jobs N`** — fija a mano la cantidad de hilos de trabajo. Esto es **solo cuestión
  de velocidad**: la salida es byte por byte idéntica a la de una corrida de un solo hilo.
- **`--mode memory`** — el motor pequeño en RAM (una salida de emergencia para datos
  chicos y para la API de objetos). Mantiene cada columna en RAM en vez de transmitirla, y da
  **los mismos valores** que los demás motores ([determinismo](../core-concepts/determinism.md#top)).
  Las excepciones son un grupo `<uniq>` y `uniq="true"` en una secuencia compuesta: este motor
  acomoda sus filas de otra manera que el motor 3.
- **`--engine 1|2|3`** — fuerza un motor específico; `--stream` es un alias heredado de
  `--engine 2`. `--mode` describe un coste, y una ejecución que describe un coste todavía
  puede acabar en otro motor.

  `--engine 2` **rechaza** todo lo que no puede transmitir, así que una medición mide lo que
  dice medir. `--engine 3` rechaza en un solo caso — un `uniq` demasiado ajustado para su
  reparación acotada — y en los demás le pasa la ejecución al motor en memoria, que imprime los
  bytes: código 0 y una nota por stderr con el motivo. Es angosto a propósito: las formas que
  el motor 3 pasa son justo las que el camino perezoso no puede expresar, y cubrirlas es para
  lo que existe. Eso sí implica que una medición de memoria hecha con `--engine 3` sobre un
  `stat`, un total acumulado o un `uniq` simple es una medición del motor 1, que es justo lo
  que dice la nota. [Qué motor ejecuta su
  configuración](../guides/large-outputs.md#qué-motor-corre-su-configuración) lista las formas.

TypeScript y Python calculan cuántos hilos caben en la RAM de esta máquina y no arrancan más
que esos: en una máquina débil la corrida simplemente va más lenta, no se cae a la mitad. Java
y C# toman hasta todos los núcleos menos uno y no miran la memoria: si a la corrida le falta
RAM, fije `--jobs` a mano. Rust corre en un solo hilo. Todo el detalle está en
[Volúmenes grandes](../guides/large-outputs.md#top).

## `--progress` — observar una ejecución larga

Una ejecución de cien millones de filas guarda silencio durante mucho tiempo, y el silencio
se parece exactamente a un cuelgue. `--progress` escribe un pequeño archivo JSON junto a la
salida — `<output>.progress` — y lo reescribe aproximadamente una vez por segundo:

```bash
tdcv2 demo.tdc -o out.csv --progress
```

```json
{
  "phase": "render",
  "done": 4200000,
  "total": 10000000,
  "percent": 42,
  "startedAt": 1787871050458,
  "updatedAt": 1787871083822,
  "pid": 51234
}
```

`startedAt` y `updatedAt` son milisegundos desde la época. El que conviene mirar es
`updatedAt`: se mueve en cada escritura, así que distingue una corrida viva de una detenida
sin preguntarle al sistema de archivos por la hora de modificación.

Cada refresco escribe `<output>.progress.<pid>.tmp` y lo renombra sobre `<output>.progress`,
así que un lector nunca alcanza un archivo a medio escribir. El `.tmp` se ve por un momento
junto a la salida. `tdcv2 format -w` hace lo mismo con `<file>.partial`.

La primera escritura es `{"phase":"starting"}`, antes de que el trabajo tenga un número que
informar. Está ahí para que el archivo EXISTA desde el primer momento: quien no encuentra
archivo no puede distinguir "aún no empezó" de "murió", y levantar una docena de workers en
una configuración grande lleva segundos.

Después vienen las fases, en este orden cuando ocurren: `uniq-scan` (se calcula el hash de la tupla de cada
fila), `uniq-sort` (se ordenan los montones), `uniq-repair` (se comprueban y reordenan las
tuplas repetidas) y `render` (se escriben las filas).

**Cuáles informa una corrida depende del motor y no se sabe de antemano.** Medido sobre una
configuración con `<uniq>`: el motor en memoria informa solo `render`; el de streaming a
300.000 filas informa `uniq-repair` y luego `render`; la misma configuración a 1.500.000
filas, donde la corrida se reparte entre workers, informa las cuatro. Y el plan no queda
fijo ni siquiera al arrancar: el motor de streaming puede encontrar una configuración que no
sabe expresar, rendirse a mitad de camino y entregarle la corrida entera al motor en
memoria, que informa `render` y nada más.

Por eso el archivo no trae un NÚMERO de fases. Una "fase 2 de 4" publicada al principio
sería un número al que esta corrida quizá nunca llegue, y una barra construida sobre él
saltaría, que es lo único que una barra no debe hacer. Dibuje la fase y sus propios números:
esos siempre son ciertos.

En una corrida paralela `uniq-repair` trae `done` y `total` en `0`: allí el arreglo se calcula
en una sola llamada y no en pasos contables. Muestre la fase sin barra.

En una ejecución `uniq` grande ninguna fase domina. Medida en 6.000.000 de filas sobre
900.000.000 de pares posibles, escribir las filas llevó 17 segundos, calcular el hash de cada
tupla 12, ordenar los montones 3 y la reparación 7, de unos 40 en total.

Dentro de una fase los números solo suben, y la fase termina en su propio total: una barra
dibujada a partir de ellos nunca salta hacia atrás ni se queda corta. `uniq-repair` son
varios pasos de distinta naturaleza informados sobre una única escala creciente, así que su
total es el trabajo que la reparación lleva asumido hasta ese momento y no una cifra
conocida de antemano.

La última escritura es `{"phase":"done","percent":100,...}` con los
segundos de reloj que duró la ejecución.

Dos cosas hacen que sea seguro consultarlo. El archivo se reemplaza de forma atómica, así
que quien lo lee nunca ve medio JSON. Y se **reescribe al menos una vez por segundo** —el
mismo estado otra vez, con un `updatedAt` fresco— tenga o no el trabajo algo nuevo que
decir. Por eso un archivo que no se mueve durante minutos significa que el proceso ya no
está, diga lo que diga su contenido.

Ese latido es en la medida de lo posible, y conviene saberlo con precisión. El temporizador
vive en el mismo proceso, así que un tramo de cómputo ininterrumpido puede retenerlo: medido
en una corrida de 1.500.000 filas con `<uniq>`, el silencio más largo fue de 10,9 segundos,
durante el arreglo. Juzgue si la corrida sigue viva en minutos y no en segundos, y la regla se
sostiene.

Necesita `-o`: el archivo de estado vive junto a la salida, así que sin salida no hay dónde
ponerlo, y el comando lo dice en vez de aceptar la bandera y descartarla.

Una ejecución repartida entre workers se cuenta entera. Cada worker informa las filas que ha
escrito y el coordinador las suma, así que el porcentaje es el del archivo y no el de un
worker — lo cual importa, porque por encima de cien mil filas TDC reparte la ejecución por
su cuenta salvo que se indique otra cosa.

Una salida [Parquet](../guides/typed-output-parquet.md#top) también informa, una vez por grupo
de filas, es decir cada cincuenta mil. Más grueso que en el camino de texto y a propósito:
un grupo de filas es la unidad con la que trabaja ese escritor, y dentro de uno no hay
ningún momento en el que un grupo a medias signifique algo. Si el porcentaje llega al final
y vuelve a empezar, es que la ejecución se está recorriendo dos veces: convendría
reportarlo como un fallo en vez de convivir con ello.

El mismo canal está en la biblioteca en todas las implementaciones, como una devolución de
llamada. En TypeScript `onProgress` recibe un solo objeto, `{ phase, done, total }`; en Python,
Java, C# y Rust la función recibe tres argumentos, `(phase, done, total)`.

## `tdcv2 check`

Lee una configuración, la valida y no genera nada. Es lo que quiere en un hook de
pre-commit o en un paso de CI: encuentra los errores de una configuración sin gastar el tiempo
de correrla.

`check` no sortea valores, pero cuenta lo que la configuración deja escrito. Un grupo `<uniq>` de
listas y rangos que no puede dar bastantes filas distintas es `TDC341`, y una lista o un rango de
fechas con `cycle="false"` más corto que la ejecución es `TDC340`. Lo que no puede contar aparece
solo en la ejecución, con código de salida 1: los mismos dos casos sobre un paquete o un archivo, o
con `parent=` o `if=` en un miembro, y `uniq="true"` en una sola secuencia.

```bash
tdcv2 check demo.tdc
```

Todo sale por stderr — una configuración válida recibe dos líneas, y una inválida los
mismos diagnósticos que imprimiría `tdcv2 demo.tdc`. **Por stdout no sale nada**, a
propósito: el stdout de un hook es ruido, y quien quiera los datos ejecuta el generador.

`tdcv2 check demo.tdc`

```
tdcv2: demo.tdc is valid
tdcv2: runs on engine 2 (streaming): every column can be built one row at a time
```

La segunda línea dice qué motor ejecutará la configuración — 1 en memoria, 2 streaming,
3 exacto en disco — y por qué fue a parar ahí: `uniq="true" on "Code"`, por ejemplo, manda
la ejecución al motor 1. De eso depende cuánta memoria gasta, así que conviene saberlo antes
de una ejecución grande. `--brief` omite esa línea. Una configuración que nombra `engine="2"` o
`mode="stream"` y no se puede construir allí recibe en su lugar `TDC342`, con la misma frase con la
que se detendría la ejecución, y código de salida 1.

Las advertencias no hacen fallar la comprobación — se imprimen y el código de salida sigue
siendo `0`, porque una advertencia describe algo que funciona pero probablemente no es lo
que usted quería. Solo un error sale con `1`.

Una advertencia se ve solo aquí y en el editor: `TDC309`, un `<env>` sin `seed=`. Un run dice
lo mismo a su manera — imprime la semilla que sacó, que es lo que hace falta para obtener ese
archivo de nuevo — y a un run con `--seed` no hay nada que advertirle.

`--brief` es la única bandera que acepta `check`. Imprime una línea por diagnóstico —
código, posición, mensaje, pista y, al final, el nombre real más cercano cuando lo hay —
sin el extracto del fuente, para editores, CI y cualquier otra cosa que lea la salida en
vez de mirarla. Los campos van separados por ` :: `, el nombre cercano lleva la etiqueta
`help:` y la posición es la misma que da el informe completo:

`tdcv2 check --brief demo.tdc`

```
TDC015 3:71 <gen> has no "persent" attribute :: Check the spelling, or see the attributes reference for what a generator takes. :: help: did you mean "percent"?
```

## `tdcv2 format`

Deja ordenado un `.tdc` — sangría, espaciado de los atributos, tablas `<map>` alineadas —
con el mismo formateador del editor.

```bash
tdcv2 format demo.tdc        # imprime el config formateado en stdout
tdcv2 format -w demo.tdc     # reescribe el archivo en su lugar (-w / --write)
```

Formatear **nunca cambia** lo que genera un config. Un error de sintaxis se muestra y el
archivo queda intacto (código de salida 1). Toma un archivo por vez.

`-w` escribe el texto nuevo entero junto al archivo y después lo pone en su lugar, así que una
ejecución interrumpida deja el anterior. El archivo conserva sus permisos, y un enlace sigue
siendo un enlace: se reescribe el archivo al que apunta. Una fila de `<map>` que el formateador
no puede leer queda como está.

## Códigos de salida

| Código | Significado                                                                                                                                   |
| -----: | :-------------------------------------------------------------------------------------------------------------------------------------------- |
|    `0` | Generación exitosa — también la que detiene un lector al cerrar la tubería, como hace `\| head` —, `--help` o `--version` |
|    `1` | Error de lectura, parseo, validación o ejecución                                                                                              |
|    `2` | Argumentos de CLI incorrectos — y cualquier fallo de `pack` o `init` (una descarga, una suma de verificación, una configuración ya existente) |

## Vea también

- **[Instalar packs](../data-packs/installing-packs.md#top)** — `tdcv2 init`, `tdcv2 pack`.
- **[Volúmenes grandes](../guides/large-outputs.md#top)** — `--jobs`, `--mode`, `--engine` a fondo.

---

← Anterior: [Cree su propio paquete](../data-packs/writing-your-own.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Etiquetas](./tags.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/reference/cli)**
