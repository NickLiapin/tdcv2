<a name="top"></a>

[English](../../generators/http.md#top) · [Русский](../../ru/generators/http.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/http)**

← Anterior: [Pattern (dibujo)](./pattern.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Total acumulado](./running.md#top) →

---

# El generador `http`

**Úselo cuando** el valor tiene que venir de una lógica que TDC no tiene: un algoritmo
de dígito de control real que usted ya escribió, una consulta a su propia base, cualquier
cálculo que sería doloroso expresar en el config. Usted levanta un pequeño servicio y TDC
lo llama: el motor se vuelve **cliente** de su servicio, no anfitrión de su código. Ese
es el punto de extensión — cualquier cosa que ponga detrás de un endpoint HTTP se vuelve
parte de sus datos.

## Dos modos: genera, o procesa

Un solo atributo decide cuál, y son trabajos genuinamente distintos:

|               | `in`     | qué recibe su servicio     | qué hace                                            |
| :------------ | :------- | :------------------------- | :-------------------------------------------------- |
| **Fuente**    | ausente  | nada más que un conteo     | inventa los valores él mismo — actúa como generador |
| **Manejador** | presente | sus valores, uno por línea | transforma lo que envió y lo devuelve               |

Los dos a la vez, contra el mismo servicio — la primera columna se entrega y vuelve
cambiada, la segunda se saca de la nada:

```xml
<sequence name="City">
  <gen type="text" value="Paris,Berlin,Tokyo" order="sequential"/>
</sequence>

<sequence name="Handled">
  <gen type="http" src="http://127.0.0.1:5599/gen" in="City"/>   <!-- manejador -->
</sequence>

<sequence name="Made">
  <gen type="http" src="http://127.0.0.1:5599/gen"/>             <!-- fuente -->
</sequence>
```

`tdcv2 modes.tdc`

```
Paris  ->  [Paris ok]    |  Made: SRC-000
Berlin ->  [Berlin ok]   |  Made: SRC-001
Tokyo  ->  [Tokyo ok]    |  Made: SRC-002
```

El modo manejador es el más útil de los dos, y el más fácil de pasar por alto: deja que
un servicio que usted ya tiene **termine** un valor que TDC empezó — validarlo, agregarle
un dígito de control, buscarlo, traducirlo — en vez de reemplazar el generador entero.

Su servicio distingue los modos por el cuerpo de la petición: **cuerpo vacío es modo
fuente**, la cabecera `X-TDC-Count` dice cuántos valores inventar, y `X-TDC-Offset`, para
qué filas son.

> [!TIP]
> **Cómo escribir el servicio**
>
> Un servicio completo y funcionando — en **Node, Python, Java, C# y Rust**, con ambos modos — y cómo
> hacerlo reproducible a partir de la semilla, viven en su propia página:
> **[Escribir un generador de servicio](../guides/writing-a-service.md#top)**.

![](../../img/generators/http-flow.svg)

*Cada lote de entradas se envía en una sola petición; la respuesta vuelve un valor por fila, en el mismo orden. Aquí el servicio pasa cada valor a mayúsculas (a → A).*

- **A** — la columna de entrada — los valores que produjo su secuencia
- **B** — su servicio: TDC solo habla con él, nunca lo ejecuta
- **C** — la respuesta — un valor por fila, en el orden enviado

## Atributos

| Atributo   | Qué define                                                                                                                                                                          |
| :--------- | :---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `src`      | la URL del servicio — `http://127.0.0.1:5566/gen` (local, rápido) o un host público. `https` también sirve                                                                          |
| `in`       | la secuencia cuyo valor se envía en cada fila — esto es lo que convierte al servicio en **manejador**. Omítalo y el servicio es una **fuente**: no recibe nada e inventa cada valor |
| `on_error` | `fail` (por omisión) — detenerse con un mensaje claro; o `empty` — dejar la celda vacía y seguir                                                                                    |
| `timeout`  | segundos a esperar la respuesta de un lote antes de rendirse. Por omisión 30                                                                                                        |
| `batch`    | filas por petición. Por omisión 10000                                                                                                                                               |
| `parallel` | cuántas peticiones pueden estar en curso a la vez. Por omisión 1 — de una en una, lo seguro para un servicio que no aguanta dos                                                      |
| `secret`   | la clave con la que se **firma** cada petición, para que su servicio distinga a TDC de cualquier otro que alcance el puerto. Tres formas — vea [Probar que la petición viene de TDC](#probar-que-la-petición-viene-de-tdc) |

`in` nombra una secuencia **anterior** — se envía el valor que produjo en cada fila.

## El contrato que implementa su servicio

El motor habla un protocolo pequeño y no espera nada más de vuelta:

- **`POST`** a `src`, con una cabecera **`X-TDC-Count: N`** — cuántos valores quiere esta
  petición: las filas de un [lote](#lotes-una-petición-cada-diez-mil-filas).
- **`X-TDC-Offset`** es la fila de la corrida en la que empieza el lote, contando desde 0, y
  **`X-TDC-Total`** es el número de filas de toda la corrida. El tercer lote de una corrida de
  25 000 filas lleva `X-TDC-Count: 5000`, `X-TDC-Offset: 20000` y `X-TDC-Total: 25000`.
- **`Content-Type: text/plain`**, exactamente eso, sin parámetro charset. Las cinco
  implementaciones envían la misma cadena, así que un servicio puede compararla al pie de la letra.
- El **cuerpo** son los `N` valores de entrada, **uno por línea**, en orden de fila. Sin
  `in`, el cuerpo está vacío y `N` viene de la cabecera. Un valor sale tal cual, así que la
  columna que nombra `in` no debe llevar saltos de línea: un valor de dos líneas hace el cuerpo
  más largo de lo que dice `X-TDC-Input`, y un servicio que responde línea por línea detiene la
  corrida con `returned 4 line(s) for a batch of 2`.
- **`X-TDC-Input: N`** viaja siempre que hay `in`, y dice cuántas líneas de entrada trae el
  cuerpo. Es lo que distingue un manejador de una fuente donde el cuerpo no puede: un `in`
  que nombra una columna con un solo valor vacío envía un cuerpo vacío — byte por byte lo
  mismo que envía una fuente. Un servicio que ignore la cabecera lee el cuerpo como siempre.
- **`X-TDC-Seed`** son ocho dígitos hexadecimales derivados de la semilla de la corrida y
  del nombre de la secuencia: el mismo valor cada vez, y distinto para cada secuencia, para
  que un servicio que genere a partir de él sea reproducible por su cuenta.
- **`X-TDC-Timestamp`** y **`X-TDC-Signature`** viajan solo cuando la configuración lleva
  [`secret`](#probar-que-la-petición-viene-de-tdc).
- La **respuesta** debe ser exactamente **`N` líneas**, en el mismo orden — la línea _i_
  responde a la entrada _i_. Texto plano en **UTF-8**. Una línea vacía es un valor vacío, también
  al final; se admite un salto de línea después del último valor. La marca de orden de bytes (BOM)
  al principio de la respuesta y el retorno de carro de un salto de línea CRLF no forman parte de
  los valores.
- **Una fuente devuelve `X-TDC-Offset`** en su respuesta, con el valor que recibió. Una
  fuente decide cada valor por su fila, así que tiene que saber a qué filas responde; una
  que ignora el desplazamiento responde cada lote con las filas 0, 1, 2… otra vez. El eco
  es cómo TDC sabe que no fue así: en cuanto la corrida ocupa más de un lote, una respuesta
  de fuente sin él detiene la corrida. Un manejador no necesita eco: cada respuesta sale de
  la línea que se le envió.

Todo lo estructurado es trabajo de su servicio. Si por dentro trabaja con JSON, devuelve
el único campo que usted quiere, como texto — TDC mantiene todo como cadenas por dentro.

## Lotes: una petición cada diez mil filas

TDC corta la columna en **lotes** de `batch` filas — diez mil si no se indica otra
cosa, y nunca más que las de la corrida — y envía una petición por lote. Mil filas son una petición; un millón, cien. Un servicio
escrito «una línea entra, una línea sale» también funciona: recorre en bucle las líneas de
la petición que recibe.

![](../../img/generators/http-batch.svg)

*Por qué diez mil filas son una petición. La forma por fila (izquierda) sería un viaje de ida y vuelta por valor; TDC envía un lote entero en uno (derecha).*

- **A** — una petición por fila — lo que TDC NO hace; sería una llamada por valor
- **B** — una petición por lote — diez mil filas por omisión, un viaje de ida y vuelta

Las filas se escriben a medida que llegan las respuestas, y mientras se escribe un lote el
siguiente ya está en camino. En memoria hay unos pocos lotes, nunca la columna, así que una
corrida con `http` puede ser tan grande como cualquier otra. `parallel="4"` pone cuatro
lotes en camino a la vez, para un servicio que los aguante; las filas siguen saliendo en
orden.

> [!WARNING]
> **Una corrida con `http` va a la velocidad de su servicio**
>
> Todo lo demás en TDC lo limita su máquina. Un config con `http` espera la respuesta de cada
> lote, así que un servicio que tarda un segundo por lote hace un millón de filas en unos cien
> segundos, en cualquier máquina. Es el precio, no un fallo: la corrida termina, de cualquier
> tamaño, al ritmo del servicio. Mida un lote antes de una corrida larga, y suba `parallel`
> solo si el servicio puede responder varias peticiones a la vez.

`--jobs` reparte una corrida así entre procesos solo cuando usted le da un número: cada
proceso pide sus propios lotes, así que el servicio recibe esas peticiones a la vez. Sin
`--jobs`, un config que llama a un servicio corre como un solo proceso, por grande que sea. Un
config que además elige filas por algo que no es una lista corriente no se reparte nunca; vea
[Salidas grandes](../guides/large-outputs.md#paralelismo--automático).

En un programa, un objeto `TDC` pide cada lote una sola vez y guarda las respuestas. El texto,
los registros y el archivo que usted saca de él llevan los mismos valores, los lea las veces
que los lea. Los primeros 4 MB de una columna quedan en memoria y el resto va a un archivo
temporal. Un objeto así escribe su archivo con un solo trabajador, sea cual sea el número que
usted pase. Para tener varias peticiones en camino, use `parallel`.

## Un servicio entero, en cinco lenguajes

Cada uno está completo y responde a **ambos** modos: envuelve lo que usted manda e
inventa valores cuando el cuerpo viene vacío. Elija su lenguaje — se comportan igual.

#### Node.js

```js
import { createServer } from 'node:http';

createServer((req, res) => {
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', () => {
    const count = Number(req.headers['x-tdc-count'] ?? '0');
    const offset = Number(req.headers['x-tdc-offset'] ?? '0');
    const sent = Buffer.concat(chunks).toString('utf8');

    const out =
      sent === ''
        ? Array.from({ length: count }, (_, i) => 'SRC-' + String(offset + i).padStart(3, '0')) // source
        : sent.split('\n').map((line) => '[' + line + ' ok]'); // handler

    const body = out.join('\n');
    res.writeHead(200, {
      'Content-Type': 'text/plain',
      'Content-Length': Buffer.byteLength(body),
      'X-TDC-Offset': String(offset),
    });
    res.end(body);
  });
}).listen(5801, '127.0.0.1');
```

#### Python

```python
from http.server import BaseHTTPRequestHandler, HTTPServer


class H(BaseHTTPRequestHandler):
    def do_POST(self):
        n = int(self.headers.get("Content-Length", 0))
        sent = self.rfile.read(n).decode() if n else ""
        count = int(self.headers.get("X-TDC-Count", "0"))
        offset = int(self.headers.get("X-TDC-Offset", "0"))

        if sent == "":
            out = [f"SRC-{offset + i:03d}" for i in range(count)]          # source
        else:
            out = [f"[{line} ok]" for line in sent.split("\n")]   # handler

        body = "\n".join(out).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("X-TDC-Offset", str(offset))
        self.end_headers()
        self.wfile.write(body)


HTTPServer(("127.0.0.1", 5802), H).serve_forever()
```

#### Java

```java
import com.sun.net.httpserver.HttpServer;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

public class S3 {
    public static void main(String[] args) throws Exception {
        HttpServer server = HttpServer.create(new InetSocketAddress("127.0.0.1", 5803), 0);
        server.createContext("/", exchange -> {
            String sent = new String(exchange.getRequestBody().readAllBytes(),
                                     StandardCharsets.UTF_8);
            String raw = exchange.getRequestHeaders().getFirst("X-TDC-Count");
            int count = Integer.parseInt(raw == null ? "0" : raw);
            String rawOffset = exchange.getRequestHeaders().getFirst("X-TDC-Offset");
            int offset = Integer.parseInt(rawOffset == null ? "0" : rawOffset);

            List<String> out = new ArrayList<>();
            if (sent.isEmpty()) {
                for (int i = 0; i < count; i++) out.add(String.format("SRC-%03d", offset + i));  // source
            } else {
                for (String line : sent.split("\n", -1)) out.add("[" + line + " ok]");  // handler
            }

            byte[] body = String.join("\n", out).getBytes(StandardCharsets.UTF_8);
            exchange.getResponseHeaders().set("X-TDC-Offset", String.valueOf(offset));
            exchange.sendResponseHeaders(200, body.length);
            try (OutputStream os = exchange.getResponseBody()) { os.write(body); }
        });
        server.start();
    }
}
```

#### C#

```csharp
using System.Net;
using System.Text;

var server = new HttpListener();
server.Prefixes.Add("http://127.0.0.1:5804/");
server.Start();

while (true)
{
    HttpListenerContext ctx = server.GetContext();
    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
    string sent = reader.ReadToEnd();
    int count = int.Parse(ctx.Request.Headers["X-TDC-Count"] ?? "0");
    int offset = int.Parse(ctx.Request.Headers["X-TDC-Offset"] ?? "0");

    IEnumerable<string> lines = sent.Length == 0
        ? Enumerable.Range(0, count).Select(i => $"SRC-{offset + i:D3}")     // fuente
        : sent.Split('\n').Select(line => $"[{line} ok]");          // manejador

    byte[] body = Encoding.UTF8.GetBytes(string.Join("\n", lines));
    ctx.Response.AddHeader("X-TDC-Offset", offset.ToString());
    ctx.Response.ContentLength64 = body.Length;
    ctx.Response.OutputStream.Write(body);
    ctx.Response.Close();
}
```

#### Rust

```rust
use std::io::{BufRead, BufReader, Read, Write};
use std::net::TcpListener;

fn main() -> std::io::Result<()> {
    let listener = TcpListener::bind("127.0.0.1:5805")?;
    for stream in listener.incoming() {
        let mut stream = stream?;
        let mut reader = BufReader::new(stream.try_clone()?);

        let (mut length, mut count, mut offset) = (0usize, 0usize, 0usize);
        loop {
            let mut line = String::new();
            if reader.read_line(&mut line)? == 0 || line == "\r\n" {
                break;
            }
            let lower = line.to_ascii_lowercase();
            if let Some(v) = lower.strip_prefix("content-length:") {
                length = v.trim().parse().unwrap_or(0);
            } else if let Some(v) = lower.strip_prefix("x-tdc-count:") {
                count = v.trim().parse().unwrap_or(0);
            } else if let Some(v) = lower.strip_prefix("x-tdc-offset:") {
                offset = v.trim().parse().unwrap_or(0);
            }
        }

        let mut sent = vec![0u8; length];
        reader.read_exact(&mut sent)?;
        let sent = String::from_utf8_lossy(&sent);

        let out: Vec<String> = if sent.is_empty() {
            (0..count).map(|i| format!("SRC-{:03}", offset + i)).collect()             // source
        } else {
            sent.split('\n').map(|line| format!("[{line} ok]")).collect()   // handler
        };

        let body = out.join("\n");
        write!(
            stream,
            "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nX-TDC-Offset: {offset}\r\nContent-Length: {}\r\n\r\n{body}",
            body.len()
        )?;
    }
    Ok(())
}
```

Sin crates: la biblioteca estándar trae un listener TCP, y una petición HTTP son
unas cuantas líneas de cabeceras seguidas de un cuerpo.

Arranque uno, apunte `src` a su puerto y corra el config de
[Dos modos](#dos-modos-genera-o-procesa) — los cinco producen la misma salida.

> [!CAUTION]
> **Lea esto antes de escribir el suyo — no es opcional**
>
> Los servicios de arriba son lo más corto que funciona. Solo numeran las filas e **ignoran la
> semilla**: cambie `seed` y los valores inventados siguen siendo los mismos. En cambio, un
> servicio que toma un número al azar o la hora da valores distintos en cada corrida.
>
> **[→ Escribir un generador de servicio](../guides/writing-a-service.md#top)** es la página que
> importa. Allí, con código funcionando en los cinco lenguajes:
>
> - **cómo hacer que los valores sigan a la semilla** y se repitan con ella, usando el
>   `X-TDC-Seed` que TDC le envía — lo único que le devuelve a este generador su garantía;
> - **por qué `valor(seed, i)` y nunca `next()`** — un servicio no puede prometer el orden de
>   las llamadas, y un iterador se rompe en silencio cuando llegan varias peticiones a la vez;
> - **la trampa de los 32 bits** que hace que un port ingenuo a Python discrepe de Node y Java;
> - la lista previa al vuelo: conteo exacto de líneas, orden, saltos de línea, concurrencia, lote.
>
> Sáltesela y sus datos se verán bien, pero no seguirán a la semilla, y otra corrida puede no
> repetirlos. Ese es el tipo caro de estar equivocado.

## Cuando algo falla

El servicio está fuera del control de TDC, así que los fallos se manejan, no se ocultan:

- **`on_error="fail"`** (el valor por omisión) detiene la corrida con un mensaje que
  nombra la secuencia, el servicio y, cuando hay más de un lote, las filas —
  `http service for sequence "Checked" at … (rows 10000–19999) returned 500`. Una columna
  en blanco en un archivo terminado es peor sorpresa que una parada clara.
- **`on_error="empty"`** deja en blanco las filas del lote que falló y termina, para cuando
  lo que quiere es una salida de mejor esfuerzo. Los huecos los revisa usted.
- **`429` (límite de tasa) siempre detiene**, incluso con `empty`. TDC no puede frenar a
  petición del servicio, y seguir dejaría en blanco el resto de la columna en silencio.
- Un servicio que **nunca responde** se corta por `timeout`, que se aplica a cada lote, en
  vez de colgar la corrida.
- Un servicio que **inunda** — respondiendo mucho más que un valor por línea — se corta
  a los 64 MB por lote con un error, en vez de leerse en memoria hasta el final.
- Una respuesta **en otra codificación** hace fallar el lote: `answered with text that is not
  UTF-8`. Leída de todos modos como UTF-8, perdería todas las letras fuera de ASCII.
- Una **fuente que no devuelve `X-TDC-Offset`** detiene una corrida de más de un lote en la
  primera respuesta, incluso con `empty`: `answered the batch at row 0 without echoing
  X-TDC-Offset`. Si no, cada lote después del primero repetiría el primero.
- Un **`secret` que no se puede leer** — variable sin definir, archivo ausente — detiene la
  corrida antes de que esa secuencia envíe nada, y el mensaje la nombra. Una secuencia `http`
  declarada más arriba puede haber llamado ya a su propio servicio. Enviar el lote sin
  firmar sería justo el desenlace que el atributo existe para evitar.

## Probar que la petición viene de TDC

Un servicio que responde peticiones `http` hace trabajo de verdad — calcula el hash de una
contraseña, emite un número de cuenta, llama a un modelo que cuesta dinero. Si algo más que
su propia máquina lo alcanza, debería poder distinguir las peticiones de TDC de las ajenas.

`secret=` hace eso **sin poner nunca la clave en la red**. Cada petición lleva una marca de
tiempo y una firma calculada a partir del secreto; el servicio recalcula lo mismo con su
propia copia y compara.

```xml
<sequence name="Hashed">
  <gen type="http" src="https://svc.example.com/hash" in="Password"
       secret="env:TDC_HTTP_SECRET"/>
</sequence>
```

Con la petición viajan dos cabeceras más:

```
X-TDC-Timestamp: 1786000000
X-TDC-Signature: hex(HMAC-SHA256(secret, method \n path \n timestamp \n seed \n count \n offset \n total \n body))
```

Dentro de la firma está todo lo que decide la respuesta: cambie la ruta, el cuerpo, la
cuenta, el desplazamiento del lote, la semilla o el minuto y deja de coincidir. Verificarla
son unas pocas líneas:

```js
import crypto from 'node:crypto';

const ts = req.headers['x-tdc-timestamp'];
const total = req.headers['x-tdc-total'];
const mine = crypto
  .createHmac('sha256', process.env.TDC_HTTP_SECRET)
  .update(`${req.method}\n${req.url}\n${ts}\n${seed}\n${count}\n${offset}\n${total}\n${body}`)
  .digest('hex');
if (mine !== req.headers['x-tdc-signature']) return res.writeHead(401).end();
```

`method` es siempre `POST`. `path` es la ruta y la consulta **exactamente como llegaron en la
línea de petición**: `/hash`, `/v1/score?model=small`. En Node es `req.url`. Tómela de la
petición, nunca de su propia copia de `src=`: antes de enviar, TDC escribe toda ruta en una
sola forma (`%7e` pasa a `~`, `'` a `%27`, un espacio a `%20`, un `?` vacío se descarta),
porque los cinco clientes HTTP la habrían cambiado cada uno a su manera. Por la misma razón
se rechaza un `src` con un segmento `.` o `..` ([`TDC066`](../reference/errors.md#top)).

El host y el puerto no se firman. Un proxy o una redirección de puertos los cambia por el
camino, y la firma se rompería sin motivo.

Las cinco implementaciones producen la **misma** firma para la misma petición, así que un
solo servicio acepta peticiones de cualquiera de ellas.

### Dónde vive la clave

| Forma                               | De dónde se lee                                                   |
| :---------------------------------- | :----------------------------------------------------------------- |
| `secret="env:TDC_HTTP_SECRET"`      | una variable de entorno — **la recomendada**                       |
| `secret="file:~/.tdc/service.key"`  | un archivo, sin espacios al borde; las rutas relativas se resuelven junto a la configuración |
| `secret="k7Fm2p…"`                  | el valor mismo — funciona, y advierte ([`TDC284`](../reference/errors.md#top)) |

El literal advierte en vez de fallar porque un servicio en `127.0.0.1` por una tarde es un
uso real. Pero una configuración va al control de versiones y la clave va con ella: por eso
existen las otras dos formas. `secret=""` es un error: firmar con nada produce una firma
que cualquiera puede falsificar.

### Qué hace la firma y qué no

- Prueba que quien envía **tiene el secreto**, y que la petición no fue alterada en el camino.
- La marca de tiempo es lo que vuelve inútil mañana una petición capturada. **Qué tan
  estrecha es esa ventana lo decide su servicio.** TDC envía su reloj real, no el `--now` de
  la corrida, así que una configuración fijada a una fecha pasada sigue funcionando.
- **La ventana no vuelve la petición de un solo uso.** Dentro de ella, una petición
  capturada puede enviarse otra vez tantas veces como se quiera, y cada copia hace trabajar
  de nuevo a su servicio. Si ese trabajo es caro, recuerde las firmas ya vistas durante la
  ventana o limite la frecuencia de peticiones.
- La ruta se firma, el host no. Un secreto puede servir a todas las rutas de un servicio,
  pero **dos servicios que comparten secreto aceptan las peticiones del otro** para la misma
  ruta. Dé a cada servicio el suyo.
- **Detrás de un proxy que reescribe la ruta** (TDC llama a `/tdc/hash`, el servicio ve
  `/hash`), compruebe la firma contra la ruta de fuera: su servicio tiene que conocer su
  prefijo.
- El secreto **no caduca**. Una prueba que corre una vez por trimestre firma bien con una
  clave puesta meses atrás — por eso aquí hay una firma y no un token que expira.
- **No oculta el contenido.** Por `http://` simple, el cuerpo y la respuesta son visibles
  para quien escuche el canal. Si por el servicio pasan secretos de verdad, use también
  `https://` — resuelven problemas distintos.
- La firma cambia en cada corrida, porque cambia la marca de tiempo. Eso no afecta a los
  datos.

## Lo que no promete

Este es el único generador que cede garantías que el resto de TDC mantiene. Dígaselas a
sí mismo antes de recurrir a él:

- **No reproducible solo con TDC.** El servicio decide los valores, así que `seed` no garantiza
  nada y **volver a correr puede dar datos distintos**. La corrida se repite solo si el servicio
  calcula cada valor a partir de lo que TDC le envía — vea
  [Escribir un generador de servicio](../guides/writing-a-service.md#reproducibilidad-para-qué-sirve-la-semilla).
- **El orden sigue al servicio**, no a la semilla.
- **El ritmo de su servicio.** La corrida va tan rápido como responde el servicio — vea el
  [aviso de arriba](#lotes-una-petición-cada-diez-mil-filas). Contra un endpoint público, una corrida grande es además una gran
  cantidad de llamadas salientes: cien por millón de filas.
- **No se reordena.** Una columna `http` no puede ser miembro de `<uniq>` ni de `<distinct>`
  ([`TDC314`](../reference/errors.md#top)): esos grupos mueven valores entre filas o piden
  otro, y una respuesta pertenece a la fila por la que se preguntó. Ponga el grupo alrededor
  de las columnas que lee el servicio y deje la columna `http` fuera.
- **La unicidad se comprueba, no se fabrica.** `uniq="true"` en una secuencia `http` propia
  no sortea nada — los valores los decide el servicio. La corrida lee todas las respuestas
  antes de la primera fila y se detiene en la primera repetida, nombrando ambas filas. A
  cada lote se le pregunta al servicio una sola vez.

## Vea también

- [Escribir un generador de servicio](../guides/writing-a-service.md#top) — servicios funcionando en Node, Python, Java, C# y Rust
- [Visión general de generadores](../generators/overview.md#top)
- [Códigos de error](../reference/errors.md#top) — `TDC065`–`TDC069`, `TDC284`, `TDC313`, `TDC314` y los fallos en corrida

---

← Anterior: [Pattern (dibujo)](./pattern.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Total acumulado](./running.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/generators/http)**
