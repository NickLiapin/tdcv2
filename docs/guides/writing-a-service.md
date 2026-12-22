<a name="top"></a>

**English** · [Русский](../ru/guides/writing-a-service.md#top) · [Español](../es/guides/writing-a-service.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/guides/writing-a-service)**

← Previous: [Large outputs & streaming](./large-outputs.md#top) · **[Contents](../README.md#top)** · Next: [Performance](./performance.md#top) →

---

# Writing a service generator

The [`http` generator](../generators/http.md#top) lets a service you wrote decide values.
This page is the other half: **how to write that service**, in any of five languages, so
that it is fast, correct, and **reproducible**. Reproducibility is the one that takes
deliberate work, because a service is free to answer differently every time it is asked.

Below is one working service per language. Each one covers both modes: it invents account
numbers when asked for values, and appends a Luhn check digit when handed values to
process.

## What the service must do

The full contract lives on the [generator's page](../generators/http.md#the-contract-your-service-implements).
This much of it is all you need to write one:

- a **`POST`** arrives, carrying `X-TDC-Count: N`, `X-TDC-Offset: K` and `X-TDC-Seed: <hex>`;
- the **body** is `N` values, one per line — or **empty**, which means "invent them";
- `K` is the row of the run the request starts at. A run longer than one
  [batch](../generators/http.md#batches-one-request-per-ten-thousand-rows) — ten thousand
  rows by default — arrives as several requests, and line _i_ of a request is row `K + i`
  of the run;
- **`X-TDC-Input: N`** is present exactly when the caller sent inputs, and says how many
  lines the body holds. Reading it is optional and worth doing — see below;
- answer with exactly **`N` lines**, in the same order;
- a source answers with the header **`X-TDC-Offset: K`** — the value it received. It is how
  TDC knows the service read the offset; a run longer than one batch stops without it;
- plain text, no JSON needed anywhere.

**Match the header names case-insensitively**, as HTTP requires. The five implementations do
not spell them alike on the wire — Python's HTTP library canonicalises `X-TDC-Count` to
`X-Tdc-Count` — and every helper used on this page (`self.headers.get` in Python,
`getRequestHeaders().getFirst` in Java, `req.headers` in Node) already ignores case.
A service that compares the name as a plain string will work with four runtimes and not the
fifth.

### Read `X-TDC-Input` if you can

"Empty body means invent the values" is true almost always, and wrong in one case: a
config whose `in=` column holds a single empty value sends an empty body too. Without the
header the two are indistinguishable, and a service that guessed "source" invented a value
where it had been asked to process one.

```js
const declared = req.headers['x-tdc-input'];      // undefined → the caller sent no inputs
const inputs =
  declared === undefined ? [] :
  Number(declared) === 0 ? [] :
  body.length === 0 ? [''] : body.split('\n');
```

A service that ignores the header keeps working exactly as before — which is why this is a
header and not a new body format.

## The service, in five languages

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

Run it with `node service.mjs`, then point `src` at `http://127.0.0.1:5701/`.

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

Run it with `python3 service.py`, then point `src` at `http://127.0.0.1:5702/`.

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

Run it with `javac Service.java && java Service`, then point `src` at
`http://127.0.0.1:5703/`.

#### C#

```csharp
using System.Net;
using System.Text;

// FNV-1a (32-bit). Without `unchecked` the constant below does not compile as an int.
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

// Source mode: an 8-digit account for row `i`, decided only by (seed, i).
static string AccountFor(string seed, int i) =>
    ((uint)Fnv1a($"{seed}#{i}") % 100000000L).ToString("D8");

// Handler mode: the Luhn check digit of what was sent.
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
        ? Enumerable.Range(0, count).Select(i => AccountFor(seed, offset + i))   // source
        : body.Split('\n').Select(line => line + Luhn(line));           // handler

    byte[] payload = Encoding.UTF8.GetBytes(string.Join("\n", lines));
    ctx.Response.ContentType = "text/plain";
    ctx.Response.AddHeader("X-TDC-Offset", offset.ToString());
    ctx.Response.ContentLength64 = payload.Length;
    ctx.Response.OutputStream.Write(payload);
    ctx.Response.Close();
}
```

Run it with `dotnet run`, then point `src` at `http://127.0.0.1:5704/`.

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

Run it with `cargo run`, then point `src` at `http://127.0.0.1:5705/`. No crates:
`wrapping_mul` gives the 32-bit arithmetic FNV-1a needs without a single dependency.

Any of the five, against the same config:

<!-- doc-check: skip needs one of this page's own services listening on 127.0.0.1:5701 -->

```xml
<tdc>
  <env count="3" seed="demo">
    <sequence name="Payload"><gen type="number" value="10000000..99999999"/></sequence>
    <sequence name="Card"><gen type="http" src="http://127.0.0.1:5701/" in="Payload"/></sequence>
    <sequence name="Acct"><gen type="http" src="http://127.0.0.1:5701/"/></sequence>
  </env>
  <block>
    <line><data>${{Payload}} -> ${{Card}}   |  account: ${{Acct}}</data></line>
  </block>
</tdc>
```

`tdcv2 demo.tdc`

```
10047634 -> 100476340   |  account: 71102997
48577070 -> 485770705   |  account: 54325378
44149883 -> 441498839   |  account: 37547759
```

`Card` went through the handler — the payload came back with its check digit. `Acct` was
invented from the seed alone. Swap the port for 5702, 5703, 5704 or 5705 and the output is
character for character the same.

## Reproducibility: what the seed is for

The `http` generator is the one place TDC [gives up its guarantee](../generators/http.md#what-it-does-not-promise):
the service decides the values, so the engine can't promise that a re-run produces the
same data. **Your service can promise it** — and `X-TDC-Seed` is what makes that possible.

The rule is one line: **derive every value from the seed, never from a clock or a random
number generator.**

```js
accountFor(seed, offset + i); // reproducible — same seed, same row, same answer
Math.random(); // not
new Date(); // not
```

The seed TDC sends is stable across runs and **different for every sequence**, so two
`http` sequences pointed at one service never receive the same stream.

Written this way, the run reproduces:

`tdcv2 demo.tdc — twice`

```
run 1:  71102997  54325378  37547759
run 2:  71102997  54325378  37547759
```

### Compute each row directly, don't iterate

Note the shape of `accountFor(seed, offset + i)`: it takes the **row of the run** — the
request's offset plus the line — and returns that row's value, with no state carried between
calls. That's deliberate, and worth copying. The offset is what makes it hold across
batches: row 10,000 arrives as line 0 of the second request, and it has to come out as row
10,000, not as row 0 again.

A generator that walks a sequence — "call `next()` N times" — has to be called in the
right order, from the start, exactly once. A service can't count on any of that: with
`parallel=` or `--jobs` several requests arrive at once and in any order, and the next run
starts over at row 0 while the service keeps running. A stateless function of `(seed, i)`
gives the same answers whatever the order, and it's no harder to write.

### The trap: 32 bits in five languages

For all five to agree, the arithmetic has to agree. This is where a naive port breaks,
and it comes down to one line per language:

| Language | What keeps the hash 32-bit                                                                |
| :------- | :---------------------------------------------------------------------------------------- |
| Node     | `Math.imul(h, prime) >>> 0` — a plain `*` would go through a double and lose the low bits |
| Python   | `& 0xFFFFFFFF` — integers are arbitrary-precision, so nothing overflows on its own        |
| Java     | nothing — `int` multiplication already wraps                                              |
| C#       | `unchecked { … }` — `int` wraps by itself, but `(int)0x811C9DC5` does not compile without it |
| Rust     | `wrapping_mul` — a plain `*` _panics_ on overflow in a debug build                        |

Miss it in Python and the numbers grow forever, silently producing different values from
the rest. TDC's own engine has to solve exactly this problem: its PRNG is written in
terms of `Math.imul` and 32-bit operations precisely so that all five bindings agree —
which means the constraint isn't an artifact of this example.

All five services above were started and asked the same question — eight values, one
seed — and their replies compared:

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

Identical, not merely similar. If you port this to a sixth language, do the same check
before trusting it.

### The handler is usually reproducible already

Worth noting: `luhn()` never touches the seed. A handler computes its answer **from the
value you sent it**, so it's a pure function by nature — same input, same output, every
run. Only the **source** mode has to work at reproducibility.

## If the service is reachable by anyone else

A generator service usually does something you would not want a stranger doing — hashing a
password, minting an account number, spending money on a model call. On `127.0.0.1` the
socket is the protection. Anywhere else, ask the caller to sign.

A config adds [`secret=`](../generators/http.md#proving-the-request-came-from-tdc); the
request then carries two more headers, and the secret itself never travels:

```
X-TDC-Timestamp: 1786000000
X-TDC-Signature: hex(HMAC-SHA256(secret, method \n path \n timestamp \n seed \n count \n offset \n total \n body))
```

Verifying is the same few lines in any language — recompute and compare:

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

`seed`, `count` and `offset` come from `X-TDC-Seed`, `X-TDC-Count` and `X-TDC-Offset`, and
`body` is the request body as text, before it is split into lines.

`req.url` is the path and query as they arrived on the request line, `/hash?v=2`, not
parsed and not decoded. Other servers have the same value under another name: `self.path`
in Python's `http.server`, `getRawPath()` plus `getRawQuery()` in Java, `RawUrl` in .NET.
Because the path is signed, one secret can cover every endpoint of your service: a request
signed for one path gets 401 at any other.

Four things worth knowing before you write that check:

- **The window is yours to choose.** TDC stamps its real clock and nothing else; how old a
  request may be before you refuse it is your policy. A few minutes is a sensible default,
  and it means clocks on the two machines have to roughly agree.
- **The secret does not expire**, so a suite that runs once a quarter still signs
  correctly. That is the reason for a signature rather than a token.
- **Signing is not encryption.** Over plain `http://` the body is still readable by anyone
  on the path. Use `https://` as well when the values themselves are sensitive.
- **A signed request is not single-use.** Inside the window it can be sent again as often
  as anyone likes. If the work is expensive, remember the signatures you have seen for the
  length of the window, or limit the request rate.

## Before you point TDC at it

A short list, each item learned from the way this generator actually fails:

- **Answer with exactly `N` lines.** One too many or too few and the run stops with
  `returned N line(s) for a batch of M`. That check exists because a length mismatch
  means the answers no longer line up with the rows — silent corruption otherwise.
- **Keep the order.** Line _i_ of the response must answer line _i_ of the request. TDC
  can't detect a shuffle; you'd just get wrong data.
- **Values must not contain a newline**, in either direction — the protocol is
  line-delimited, and TDC sends a value as it is. One value of two lines makes the body one
  line longer than `X-TDC-Input` says, and the run stops with
  `returned N line(s) for a batch of M`.
- **Send `X-TDC-Offset` back** from a source, with the value you received. A source that
  forgets it answers every batch with rows 0, 1, 2… — TDC refuses that run rather than
  write the same values over and over.
- **Be safe to call concurrently** before you raise `parallel=` or pass `--jobs`. By
  default TDC sends one request at a time.
- **Handle the whole batch in one request.** Don't fan out internally to one call per
  value; the batch is what keeps this fast.
- **Refuse before you work.** If you check a signature, check it first — a service that
  hashes a thousand passwords and then rejects the request has already spent the money.

## See also

- [The `http` generator](../generators/http.md#top) — the attributes, the contract, the failure modes
- [Error codes](../reference/errors.md#top) — `TDC065`–`TDC069`, `TDC284` and `TDC313`

---

← Previous: [Large outputs & streaming](./large-outputs.md#top) · **[Contents](../README.md#top)** · Next: [Performance](./performance.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/guides/writing-a-service)**
