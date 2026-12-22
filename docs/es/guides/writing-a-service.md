<a name="top"></a>

[English](../../guides/writing-a-service.md#top) · [Русский](../../ru/guides/writing-a-service.md#top) · **Español**

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/writing-a-service)**

← Anterior: [Salidas grandes y streaming](./large-outputs.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Rendimiento](./performance.md#top) →

---

# Escribir un generador de servicio

El [generador `http`](../generators/http.md#top) deja que un servicio escrito por usted
decida los valores. Esta página es la otra mitad: **cómo escribir ese servicio**, en
cualquiera de cinco lenguajes, de modo que sea rápido, correcto y **reproducible**. Lo último
exige un trabajo deliberado, porque un servicio es libre de responder distinto cada vez que se le
pregunta.

Abajo hay un servicio funcionando por lenguaje. Cada uno cubre los dos modos: inventa
números de cuenta cuando le piden valores, y agrega un dígito de control de Luhn cuando le
entregan valores para procesar.

## Qué debe hacer el servicio

El contrato completo está en la [página del generador](../generators/http.md#el-contrato-que-implementa-su-servicio).
Para escribir uno basta con esta parte:

- llega un **`POST`** con `X-TDC-Count: N`, `X-TDC-Offset: K` y `X-TDC-Seed: <hex>`;
- el **cuerpo** son `N` valores, uno por línea — o está **vacío**, lo que significa «invéntelos»;
- `K` es la fila de la corrida en la que empieza la petición. Una corrida más larga que un
  [lote](../generators/http.md#lotes-una-petición-cada-diez-mil-filas) — diez mil filas por
  omisión — llega en varias peticiones, y la línea _i_ de una petición es la fila `K + i`
  de la corrida;
- **`X-TDC-Input: N`** está presente exactamente cuando quien llama envió entradas, y dice
  cuántas líneas trae el cuerpo. Leerlo es opcional y vale la pena — vea abajo;
- responda con exactamente **`N` líneas**, en el mismo orden;
- una fuente responde con la cabecera **`X-TDC-Offset: K`**, el valor que recibió. Así
  sabe TDC que el servicio leyó el desplazamiento; sin ella, una corrida de más de un lote
  se detiene;
- texto plano, no hace falta JSON en ninguna parte.

**Compare los nombres de las cabeceras sin distinguir mayúsculas**, como exige HTTP. Las cinco
implementaciones no los escriben igual en el cable: la biblioteca HTTP de Python canoniza
`X-TDC-Count` como `X-Tdc-Count`. Todos los ayudantes que aparecen en esta página
(`self.headers.get` en Python, `getRequestHeaders().getFirst` en Java, `req.headers` en Node) ya
ignoran las mayúsculas. Un servicio que compare el nombre como una cadena corriente funcionará con cuatro
tiempos de ejecución y no con el quinto.

### Lea `X-TDC-Input` si puede

«Cuerpo vacío significa invente los valores» es cierto casi siempre, y falso en un caso: una
configuración cuya columna en `in=` guarda un único valor vacío también envía un cuerpo
vacío. Sin la cabecera los dos casos son indistinguibles, y un servicio que adivinaba
«fuente» inventaba un valor donde le habían pedido procesar uno.

```js
const declared = req.headers['x-tdc-input'];      // undefined → no enviaron entradas
const inputs =
  declared === undefined ? [] :
  Number(declared) === 0 ? [] :
  body.length === 0 ? [''] : body.split('\n');
```

Un servicio que ignore la cabecera sigue funcionando igual que antes — por eso esto es una
cabecera y no un formato de cuerpo nuevo.

## El servicio, en cinco lenguajes

#### Node.js

```js
import { createServer } from 'node:http';

/** FNV-1a (32-bit). The same three lines in every language — that is the point. */
function fnv1a(text) {
  let h = 0x811c9dc5;
  for (const ch of Buffer.from(text, 'utf8')) {
    h ^= ch;
    h = Math.imul(h, 0x01000193) >>> 0; // Math.imul keeps it 32-bit
  }
  return h >>> 0;
}

/** Source mode: an 8-digit account for row `i`, decided only by (seed, i). */
function accountFor(seed, i) {
  return String(fnv1a(`${seed}#${i}`) % 100000000).padStart(8, '0');
}

/** Handler mode: the Luhn check digit of what was sent. */
function luhn(number) {
  let sum = 0;
  let dbl = true;
  for (let i = number.length - 1; i >= 0; i--) {
    let d = number.charCodeAt(i) - 48;
    if (d < 0 || d > 9) continue;
    if (dbl) {
      d *= 2;
      if (d > 9) d -= 9;
    }
    sum += d;
    dbl = !dbl;
  }
  return String((10 - (sum % 10)) % 10);
}

createServer((req, res) => {
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', () => {
    const count = Number(req.headers['x-tdc-count'] ?? '0');
    const offset = Number(req.headers['x-tdc-offset'] ?? '0');
    const seed = String(req.headers['x-tdc-seed'] ?? '');
    const body = Buffer.concat(chunks).toString('utf8');

    const out =
      body.length === 0
        ? Array.from({ length: count }, (_, i) => accountFor(seed, offset + i)) // source
        : body.split('\n').map((line) => line + luhn(line)); // handler

    const payload = out.join('\n');
    res.writeHead(200, {
      'Content-Type': 'text/plain',
      'Content-Length': Buffer.byteLength(payload),
      'X-TDC-Offset': String(offset),
    });
    res.end(payload);
  });
}).listen(5701, '127.0.0.1');
```

Ejecútelo con `node service.mjs` y apunte `src` a `http://127.0.0.1:5701/`.

#### Python

```python
import sys
from http.server import BaseHTTPRequestHandler, HTTPServer


def fnv1a(text: str) -> int:
    """FNV-1a (32-bit). The mask is what keeps Python's big ints 32-bit."""
    h = 0x811C9DC5
    for byte in text.encode("utf-8"):
        h ^= byte
        h = (h * 0x01000193) & 0xFFFFFFFF
    return h


def account_for(seed: str, i: int) -> str:
    """Source mode: an 8-digit account for row `i`, decided only by (seed, i)."""
    return f"{fnv1a(f'{seed}#{i}') % 100000000:08d}"


def luhn(number: str) -> str:
    """Handler mode: the Luhn check digit of what was sent."""
    total, dbl = 0, True
    for ch in reversed(number):
        if not ch.isdigit():
            continue
        d = int(ch)
        if dbl:
            d *= 2
            if d > 9:
                d -= 9
        total += d
        dbl = not dbl
    return str((10 - total % 10) % 10)


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        n = int(self.headers.get("Content-Length", 0))
        body = self.rfile.read(n).decode("utf-8") if n else ""
        count = int(self.headers.get("X-TDC-Count", "0"))
        offset = int(self.headers.get("X-TDC-Offset", "0"))
        seed = self.headers.get("X-TDC-Seed", "")

        if body == "":
            out = [account_for(seed, offset + i) for i in range(count)]   # source
        else:
            out = [line + luhn(line) for line in body.split("\n")]  # handler

        payload = "\n".join(out).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "text/plain")
        self.send_header("Content-Length", str(len(payload)))
        self.send_header("X-TDC-Offset", str(offset))
        self.end_headers()
        self.wfile.write(payload)


HTTPServer(("127.0.0.1", 5702), Handler).serve_forever()
```

Ejecútelo con `python3 service.py` y apunte `src` a `http://127.0.0.1:5702/`.

#### Java

```java
import com.sun.net.httpserver.HttpServer;
import java.io.IOException;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

public class Service {

    /** FNV-1a (32-bit). Java's int overflow already wraps — no mask needed. */
    static int fnv1a(String text) {
        int h = 0x811C9DC5;
        for (byte b : text.getBytes(StandardCharsets.UTF_8)) {
            h ^= (b & 0xFF);
            h *= 0x01000193;
        }
        return h;
    }

    /** Source mode: an 8-digit account for row `i`, decided only by (seed, i). */
    static String accountFor(String seed, int i) {
        long h = fnv1a(seed + "#" + i) & 0xFFFFFFFFL;   // read the 32 bits as unsigned
        return String.format("%08d", h % 100000000L);
    }

    /** Handler mode: the Luhn check digit of what was sent. */
    static String luhn(String number) {
        int sum = 0;
        boolean dbl = true;
        for (int i = number.length() - 1; i >= 0; i--) {
            char c = number.charAt(i);
            if (c < '0' || c > '9') continue;
            int d = c - '0';
            if (dbl) {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            dbl = !dbl;
        }
        return String.valueOf((10 - sum % 10) % 10);
    }

    public static void main(String[] args) throws IOException {
        HttpServer server = HttpServer.create(new InetSocketAddress("127.0.0.1", 5703), 0);
        server.createContext("/", exchange -> {
            String body = new String(exchange.getRequestBody().readAllBytes(),
                                     StandardCharsets.UTF_8);
            String rawCount = exchange.getRequestHeaders().getFirst("X-TDC-Count");
            int count = Integer.parseInt(rawCount == null ? "0" : rawCount);
            String rawOffset = exchange.getRequestHeaders().getFirst("X-TDC-Offset");
            int offset = Integer.parseInt(rawOffset == null ? "0" : rawOffset);
            String seed = exchange.getRequestHeaders().getFirst("X-TDC-Seed");
            if (seed == null) seed = "";

            List<String> out = new ArrayList<>();
            if (body.isEmpty()) {
                for (int i = 0; i < count; i++) out.add(accountFor(seed, offset + i));  // source
            } else {
                for (String line : body.split("\n", -1)) out.add(line + luhn(line));  // handler
            }

            byte[] payload = String.join("\n", out).getBytes(StandardCharsets.UTF_8);
            exchange.getResponseHeaders().set("Content-Type", "text/plain");
            exchange.getResponseHeaders().set("X-TDC-Offset", String.valueOf(offset));
            exchange.sendResponseHeaders(200, payload.length);
            try (OutputStream os = exchange.getResponseBody()) {
                os.write(payload);
            }
        });
        server.start();
    }
}
```

Ejecútelo con `javac Service.java && java Service` y apunte `src` a
`http://127.0.0.1:5703/`.

#### C#

```csharp
using System.Net;
using System.Text;

// FNV-1a (32 bits). Sin `unchecked` la constante de abajo no compila como int.
static int Fnv1a(string text)
{
    unchecked
    {
        int h = (int)0x811C9DC5;
        foreach (byte b in Encoding.UTF8.GetBytes(text))
        {
            h ^= b;
            h *= 0x01000193;
        }

        return h;
    }
}

// Modo fuente: una cuenta de 8 dígitos para la fila `i`, decidida solo por (seed, i).
static string AccountFor(string seed, int i) =>
    ((uint)Fnv1a($"{seed}#{i}") % 100000000L).ToString("D8");

// Modo manejador: el dígito de control de Luhn de lo que llegó.
static string Luhn(string number)
{
    int sum = 0;
    bool dbl = true;
    for (int i = number.Length - 1; i >= 0; i--)
    {
        if (number[i] is < '0' or > '9') continue;
        int d = number[i] - '0';
        if (dbl) { d *= 2; if (d > 9) d -= 9; }
        sum += d;
        dbl = !dbl;
    }

    return ((10 - (sum % 10)) % 10).ToString();
}

var server = new HttpListener();
server.Prefixes.Add("http://127.0.0.1:5704/");
server.Start();

while (true)
{
    HttpListenerContext ctx = server.GetContext();
    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
    string body = reader.ReadToEnd();
    int count = int.Parse(ctx.Request.Headers["X-TDC-Count"] ?? "0");
    int offset = int.Parse(ctx.Request.Headers["X-TDC-Offset"] ?? "0");
    string seed = ctx.Request.Headers["X-TDC-Seed"] ?? "";

    IEnumerable<string> lines = body.Length == 0
        ? Enumerable.Range(0, count).Select(i => AccountFor(seed, offset + i))   // fuente
        : body.Split('\n').Select(line => line + Luhn(line));           // manejador

    byte[] payload = Encoding.UTF8.GetBytes(string.Join("\n", lines));
    ctx.Response.ContentType = "text/plain";
    ctx.Response.AddHeader("X-TDC-Offset", offset.ToString());
    ctx.Response.ContentLength64 = payload.Length;
    ctx.Response.OutputStream.Write(payload);
    ctx.Response.Close();
}
```

Ejecútelo con `dotnet run` y apunte `src` a `http://127.0.0.1:5704/`.

#### Rust

```rust
use std::io::{BufRead, BufReader, Read, Write};
use std::net::TcpListener;

/// FNV-1a (32-bit). The same three lines in every language — that is the point.
fn fnv1a(text: &str) -> u32 {
    let mut h: u32 = 0x811c9dc5;
    for b in text.bytes() {
        h ^= u32::from(b);
        h = h.wrapping_mul(0x01000193); // wrapping_mul keeps it 32-bit
    }
    h
}

/// Source mode: an 8-digit account for row `i`, decided only by (seed, i).
fn account_for(seed: &str, i: usize) -> String {
    format!("{:08}", fnv1a(&format!("{seed}#{i}")) % 100_000_000)
}

/// Handler mode: the Luhn check digit of what was sent.
fn luhn(number: &str) -> String {
    let (mut sum, mut dbl) = (0u32, true);
    for ch in number.chars().rev() {
        let Some(d) = ch.to_digit(10) else { continue };
        let d = if dbl && d * 2 > 9 {
            d * 2 - 9
        } else if dbl {
            d * 2
        } else {
            d
        };
        sum += d;
        dbl = !dbl;
    }
    ((10 - sum % 10) % 10).to_string()
}

fn main() -> std::io::Result<()> {
    let listener = TcpListener::bind("127.0.0.1:5705")?;
    for stream in listener.incoming() {
        let mut stream = stream?;
        let mut reader = BufReader::new(stream.try_clone()?);

        let (mut length, mut count, mut offset, mut seed) = (0usize, 0usize, 0usize, String::new());
        loop {
            let mut line = String::new();
            if reader.read_line(&mut line)? == 0 || line == "\r\n" {
                break;
            }
            let Some((name, value)) = line.split_once(':') else { continue };
            match name.to_ascii_lowercase().as_str() {
                "content-length" => length = value.trim().parse().unwrap_or(0),
                "x-tdc-count" => count = value.trim().parse().unwrap_or(0),
                "x-tdc-offset" => offset = value.trim().parse().unwrap_or(0),
                "x-tdc-seed" => seed = value.trim().to_string(),
                _ => {}
            }
        }

        let mut body = vec![0u8; length];
        reader.read_exact(&mut body)?;
        let body = String::from_utf8_lossy(&body);

        let out: Vec<String> = if body.is_empty() {
            (0..count).map(|i| account_for(&seed, offset + i)).collect()  // source
        } else {
            body.split('\n')
                .map(|line| format!("{line}{}", luhn(line)))     // handler
                .collect()
        };

        let payload = out.join("\n");
        write!(
            stream,
            "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nX-TDC-Offset: {offset}\r\nContent-Length: {}\r\n\r\n{payload}",
            payload.len()
        )?;
    }
    Ok(())
}
```

Ejecútelo con `cargo run` y apunte `src` a `http://127.0.0.1:5705/`. Sin ninguna
dependencia: `wrapping_mul` da la aritmética de 32 bits que FNV-1a necesita.

Cualquiera de los cinco, contra el mismo config:

<!-- doc-check: skip needs one of this page's own services listening on 127.0.0.1:5701 -->

```xml
<tdc>
  <env count="3" seed="demo">
    <sequence name="Payload"><gen type="number" value="10000000..99999999"/></sequence>
    <sequence name="Card"><gen type="http" src="http://127.0.0.1:5701/" in="Payload"/></sequence>
    <sequence name="Acct"><gen type="http" src="http://127.0.0.1:5701/"/></sequence>
  </env>
  <block>
    <line><data>${{Payload}} -> ${{Card}}   |  cuenta: ${{Acct}}</data></line>
  </block>
</tdc>
```

`tdcv2 demo.tdc`

```
10047634 -> 100476340   |  cuenta: 71102997
48577070 -> 485770705   |  cuenta: 54325378
44149883 -> 441498839   |  cuenta: 37547759
```

`Card` pasó por el manejador — la carga volvió con su dígito de control. `Acct` se inventó
solo a partir de la semilla. Cambie el puerto por 5702, 5703, 5704 o 5705 y la salida es
carácter por carácter la misma.

## Reproducibilidad: para qué sirve la semilla

El generador `http` es el único lugar donde TDC [cede su garantía](../generators/http.md#lo-que-no-promete):
el servicio decide los valores, así que el motor no puede prometer que volver a correr
reproduzca. **Su servicio sí puede prometerlo**, y `X-TDC-Seed` es lo que lo hace posible.

La regla cabe en una línea: **derive cada valor de la semilla, nunca de un reloj ni de un
generador de números aleatorios.**

```js
accountFor(seed, offset + i); // reproducible — same seed, same row, same answer
Math.random(); // not
new Date(); // not
```

La semilla que envía TDC es estable entre corridas y **distinta para cada secuencia**, así
que dos secuencias `http` apuntadas al mismo servicio nunca reciben el mismo flujo.

Escrito así, la corrida se reproduce:

`tdcv2 demo.tdc — dos veces`

```
corrida 1:  71102997  54325378  37547759
corrida 2:  71102997  54325378  37547759
```

### Calcule cada fila directamente, no itere

Fíjese en la forma de `accountFor(seed, offset + i)`: toma la **fila de la corrida** — el
desplazamiento de la petición más la línea — y devuelve el valor de esa fila, sin arrastrar
estado entre llamadas. Es deliberado, y conviene copiarlo. El desplazamiento es lo que lo
mantiene entre lotes: la fila 10 000 llega como línea 0 de la segunda petición, y tiene que
salir como fila 10 000, no otra vez como fila 0.

Un generador que recorre una secuencia — «llame a `next()` N veces» — tiene que llamarse
en el orden correcto, desde el principio, exactamente una vez. Un servicio no puede contar con
eso: con `parallel=` o `--jobs` llegan varias peticiones a la vez y en cualquier orden, y la
corrida siguiente empieza otra vez en la fila 0 mientras el servicio sigue en marcha. Una
función sin estado de `(seed, i)` da las mismas respuestas en cualquier orden, y no cuesta más
escribirla.

### La trampa: 32 bits en cinco lenguajes

Para que los cinco coincidan, tiene que coincidir la aritmética. Aquí es donde se rompe un
port ingenuo, y se arregla con una línea por lenguaje:

| Lenguaje | Qué mantiene el hash en 32 bits                                                                     |
| :------- | :-------------------------------------------------------------------------------------------------- |
| Node     | `Math.imul(h, prime) >>> 0` — un `*` normal pasaría por un double y perdería los bits bajos         |
| Python   | `& 0xFFFFFFFF` — los enteros son de precisión arbitraria, nada se desborda solo                     |
| Java     | nada — la multiplicación de `int` ya da la vuelta                                                   |
| C#       | `unchecked { … }` — `int` da la vuelta solo, pero `(int)0x811C9DC5` no compila sin él |
| Rust     | `wrapping_mul` — un `*` normal _entra en pánico_ al desbordar en una compilación de depuración      |

Olvídelo en Python y los números crecen sin fin, produciendo en silencio valores distintos
de los demás. El propio motor de TDC tiene que resolver exactamente este problema — su
PRNG está escrito con `Math.imul` y operaciones de 32 bits justamente para que las cinco
implementaciones coincidan — así que la restricción no es un invento de este ejemplo.

Los cinco servicios de arriba se arrancaron y recibieron la misma pregunta — ocho
valores, una semilla — y sus respuestas se compararon:

```bash
for p in 5701 5702 5703 5704 5705; do
  curl -s -X POST -H "X-TDC-Count: 8" -H "X-TDC-Seed: demo" --data-binary "" \
    http://127.0.0.1:$p/ > out.$p.txt
done
```

`shasum -a 256 out.*.txt`

```
1d7bf9b2a4ef1ded8558cc0afd0ef18d15321a9da2398dc72c87cb8629c2ca2d  out.node.txt
1d7bf9b2a4ef1ded8558cc0afd0ef18d15321a9da2398dc72c87cb8629c2ca2d  out.py.txt
1d7bf9b2a4ef1ded8558cc0afd0ef18d15321a9da2398dc72c87cb8629c2ca2d  out.java.txt
1d7bf9b2a4ef1ded8558cc0afd0ef18d15321a9da2398dc72c87cb8629c2ca2d  out.cs.txt
1d7bf9b2a4ef1ded8558cc0afd0ef18d15321a9da2398dc72c87cb8629c2ca2d  out.rs.txt
```

Idénticas, no meramente parecidas. Si lo lleva a un sexto lenguaje, haga la misma
comprobación antes de confiar en él.

### El manejador ya suele ser reproducible

Vale la pena notarlo: `luhn()` nunca toca la semilla. Un manejador calcula su respuesta **a
partir del valor que usted le mandó**, así que es una función pura por naturaleza: misma
entrada, misma salida, en cada corrida. Trabajar por la reproducibilidad le toca solo al
modo **fuente**.

## Si el servicio es alcanzable por alguien más

Un servicio generador suele hacer algo que usted no querría que hiciera un desconocido:
calcular el hash de una contraseña, emitir un número de cuenta, gastar dinero en una llamada
a un modelo. En `127.0.0.1` la protección es el propio socket. En cualquier otro sitio, pida
que quien llama firme.

La configuración añade [`secret=`](../generators/http.md#probar-que-la-petición-viene-de-tdc);
la petición lleva entonces dos cabeceras más, y el secreto no viaja nunca:

```
X-TDC-Timestamp: 1786000000
X-TDC-Signature: hex(HMAC-SHA256(secret, method \n path \n timestamp \n seed \n count \n offset \n total \n body))
```

Verificar son las mismas pocas líneas en cualquier lenguaje: recalcular y comparar.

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

`seed`, `count` y `offset` salen de `X-TDC-Seed`, `X-TDC-Count` y `X-TDC-Offset`, y `body` es el
cuerpo de la petición como texto, antes de separarlo en líneas.

`req.url` es la ruta y la consulta tal como llegaron en la línea de petición, `/hash?v=2`,
sin analizar ni decodificar. Otros servidores tienen el mismo valor con otro nombre:
`self.path` en `http.server` de Python, `getRawPath()` más `getRawQuery()` en Java, `RawUrl`
en .NET. Como la ruta va firmada, un secreto puede cubrir todas las rutas de su servicio:
una petición firmada para una ruta recibe 401 en cualquier otra.

Cuatro cosas que conviene saber antes de escribir esa comprobación:

- **La ventana la elige usted.** TDC estampa su reloj real y nada más; cuán vieja puede ser
  una petición antes de que la rechace es su política. Unos minutos es un valor por omisión
  sensato, y exige que los relojes de ambas máquinas coincidan más o menos.
- **El secreto no caduca**, así que una suite que corre una vez por trimestre sigue firmando
  bien. Esa es la razón de una firma y no de un token.
- **Firmar no es cifrar.** Por `http://` simple el cuerpo sigue siendo legible para quien
  esté en el camino. Use también `https://` cuando los valores mismos sean sensibles.
- **Una petición firmada no es de un solo uso.** Dentro de la ventana puede enviarse otra
  vez tantas veces como se quiera. Si el trabajo es caro, recuerde las firmas ya vistas
  durante la ventana o limite la frecuencia de peticiones.

## Antes de apuntarle TDC

Una lista corta, y cada punto sale de cómo falla este generador en la práctica:

- **Responda con exactamente `N` líneas.** Una de más o de menos y la corrida se detiene
  con `returned N line(s) for a batch of M`. Esa comprobación existe porque un desajuste de
  longitud significa que las respuestas ya no cuadran con las filas — si no, sería
  corrupción silenciosa.
- **Conserve el orden.** La línea _i_ de la respuesta debe responder a la línea _i_ de la
  petición. TDC no puede detectar un barajado; usted simplemente obtendría datos erróneos.
- **Los valores no deben contener un salto de línea**, en ninguna dirección: el protocolo
  va por líneas, y TDC envía el valor tal cual. Un valor de dos líneas hace el cuerpo una línea
  más largo de lo que dice `X-TDC-Input`, y la corrida se detiene con
  `returned N line(s) for a batch of M`.
- **Devuelva `X-TDC-Offset`** desde una fuente, con el valor que recibió. Una fuente que lo
  olvida responde cada lote con las filas 0, 1, 2… — TDC rechaza esa corrida en vez de
  escribir los mismos valores una y otra vez.
- **Sea seguro ante llamadas concurrentes** antes de subir `parallel=` o pasar `--jobs`.
  Por omisión TDC envía una petición cada vez.
- **Atienda todo el lote en una petición.** No lo despliegue internamente en una llamada
  por valor; el lote es lo que mantiene esto rápido.
- **Rechace antes de trabajar.** Si comprueba una firma, compruébela primero: un servicio que
  calcula el hash de mil contraseñas y después rechaza la petición ya ha gastado el dinero.

## Vea también

- [El generador `http`](../generators/http.md#top) — los atributos, el contrato, los modos de fallo
- [Códigos de error](../reference/errors.md#top) — `TDC065`–`TDC069`, `TDC284` y `TDC313`

---

← Anterior: [Salidas grandes y streaming](./large-outputs.md#top) · **[Contenido](../README.md#top)** · Siguiente: [Rendimiento](./performance.md#top) →

📖 **[Abrir en el sitio de documentación →](https://nickliapin.github.io/tdcv2/es/docs/guides/writing-a-service)**
