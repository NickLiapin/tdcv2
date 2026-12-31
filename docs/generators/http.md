<a name="top"></a>

**English** · [Русский](../ru/generators/http.md#top) · [Español](../es/generators/http.md#top)

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/http)**

← Previous: [Pattern](./pattern.md#top) · **[Contents](../README.md#top)** · Next: [Running total](./running.md#top) →

---

# The `http` generator

**Use it when** the value has to come from logic TDC doesn't have — a real check-digit
algorithm you already wrote, a lookup in your own database, any calculation that would
be painful to express in the config. You stand up a small service, and TDC calls it: it
becomes the **client** of your service, not the host of your code. That is the extension
point — anything you can put behind an HTTP endpoint becomes part of your data.

## Two modes: it generates, or it processes

One attribute decides which, and the two are genuinely different jobs:

|             | `in`    | what your service receives | what it does                                       |
| :---------- | :------ | :------------------------- | :------------------------------------------------- |
| **Source**  | absent  | nothing but a count        | invents the values itself — it acts as a generator |
| **Handler** | present | your values, one per line  | transforms what you sent and hands it back         |

Both at once, against the same service — the first column is handed over and comes back
changed, the second is conjured from nothing:

```xml
<sequence name="City">
  <gen type="text" value="Paris,Berlin,Tokyo" order="sequential"/>
</sequence>

<sequence name="Handled">
  <gen type="http" src="http://127.0.0.1:5599/gen" in="City"/>   <!-- handler -->
</sequence>

<sequence name="Made">
  <gen type="http" src="http://127.0.0.1:5599/gen"/>             <!-- source -->
</sequence>
```

`tdcv2 modes.tdc`

```
Paris  ->  [Paris ok]    |  Made: SRC-000
Berlin ->  [Berlin ok]   |  Made: SRC-001
Tokyo  ->  [Tokyo ok]    |  Made: SRC-002
```

The handler mode is the more useful of the two, and the one that is easy to miss. It lets
a service you already have **finish** a value TDC started rather than replace the
generator outright: validate it, add a check digit, look it up, translate it.

Your service tells the two apart by the request body: **an empty body means source
mode**, the `X-TDC-Count` header says how many values to invent, and `X-TDC-Offset` says
which rows they are for.

> [!TIP]
> **Writing the service itself**
>
> A complete, working service in **Node, Python, Java, C# and Rust** — covering both modes, plus
> how to make it reproducible from the seed — gets a page of its own:
> **[Writing a service generator](../guides/writing-a-service.md#top)**.

![](../img/generators/http-flow.svg)

*Each batch of inputs is sent in one request; the reply comes back one value per row, in the same order. Here the service upper-cases each value (a → A).*

- **A** — the input column — the values your sequence produced
- **B** — your service: TDC only talks to it, never runs it
- **C** — the reply — one value per row, in the order sent

## Attributes

| Attribute  | Meaning                                                                                                                                                                               |
| :--------- | :------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `src`      | the service URL — `http://127.0.0.1:5566/gen` (local, fast) or a public host. `https` works too                                                                                       |
| `in`       | the sequence whose value is sent on each row — this is what turns the service into a **handler**. Omit it and the service is a **source**: it receives nothing and invents each value |
| `on_error` | `fail` (default) — stop with a clear message; or `empty` — blank the cell and continue                                                                                                |
| `timeout`  | seconds to wait for one batch's answer before giving up. Default 30                                                                                                                   |
| `batch`    | rows per request. Default 10000                                                                                                                                                       |
| `parallel` | how many requests may be on the wire at once. Default 1 — one at a time, which is safe for a service that cannot take two                                                             |
| `secret`   | the key each request is **signed** with, so your service can tell TDC from anyone else who can reach the port. Three spellings — see [Proving the request came from TDC](#proving-the-request-came-from-tdc) |

`in` names an **earlier** sequence — the value it produced on each row is what gets sent.

## The contract your service implements

The engine speaks one small protocol and expects nothing else back:

- **`POST`** to `src`, with a header **`X-TDC-Count: N`** — how many values this request
  wants: the rows of one [batch](#batches-one-request-per-ten-thousand-rows).
- **`X-TDC-Offset`** is the row of the run the batch starts at, counting from 0, and
  **`X-TDC-Total`** is the number of rows in the whole run. The third batch of a run of
  25,000 carries `X-TDC-Count: 5000`, `X-TDC-Offset: 20000` and `X-TDC-Total: 25000`.
- **`Content-Type: text/plain`**, exactly that, with no charset parameter. All five
  implementations send the same string, so a service may match it literally.
- The **body** is the `N` input values, **one per line**, in row order. With no `in`,
  the body is empty and `N` comes from the header. A value goes out as it is, so keep line
  breaks out of the column that `in` names: a value of two lines makes the body longer than
  `X-TDC-Input` says, and a service that answers line by line stops the run with
  `returned 4 line(s) for a batch of 2`.
- **`X-TDC-Input: N`** travels whenever `in` is present, and says how many input lines the
  body holds. It is what tells a handler from a source when the body cannot: `in` naming a
  column of one empty value sends an empty body, which is byte for byte what a source sends.
  A service that ignores the header reads the body exactly as it always did.
- **`X-TDC-Seed`** is eight hex digits derived from the run's seed and the sequence name —
  the same value every time, and different for every sequence, so a service that generates
  from it can be reproducible on its own.
- **`X-TDC-Timestamp`** and **`X-TDC-Signature`** travel only when the config carries
  [`secret`](#proving-the-request-came-from-tdc).
- The **response** must be exactly **`N` lines**, in the same order — line _i_ answers
  input line _i_. Plain text in **UTF-8**. An empty line is an empty value, also at the end; one
  line break after the last value is allowed. A byte order mark at the start of the reply and the
  carriage return of a CRLF line end are not part of the values.
- **A source sends `X-TDC-Offset` back** in its response, with the value it received. A
  source decides each value from its row, so it has to know which rows it is answering — one
  that ignores the offset answers every batch with rows 0, 1, 2… again. The echo is how TDC
  knows it did not: once a run takes more than one batch, a source reply without it stops
  the run. A handler needs no echo — each answer comes from the line it was sent.

Anything structured is your service's job. If it works with JSON internally, it
returns the one field you want, as text — inside TDC every value is a string anyway.

## Batches: one request per ten thousand rows

TDC cuts the column into **batches** of `batch` rows — ten thousand unless you say
otherwise, and never more than the run has — and sends one request per batch. A thousand rows is one request; a million is a
hundred. A service written "one line in, one line out" still works: it loops over the lines
of the request it receives.

![](../img/generators/http-batch.svg)

*Why ten thousand rows are one request. The per-row shape (left) would be a round trip per value; TDC sends a whole batch in one (right).*

- **A** — one request per row — what TDC does NOT do; it would be a call per value
- **B** — one request per batch — ten thousand rows by default, one round trip

Rows are written as the answers arrive, and while one batch is written the next is already
on the wire. Memory holds a few batches, never the column, so a run with `http` can be as
large as any other. `parallel="4"` puts four batches on the wire at once, for a service
that can take them; the rows still come out in order.

> [!WARNING]
> **An `http` run goes at the speed of your service**
>
> Everything else in TDC is limited by your machine. A config with `http` waits for each
> batch's answer, so a service that takes a second per batch makes a million rows take about
> a hundred seconds, on any machine. That is the price, not a fault: the run finishes, at any
> size, at the service's pace. Time one batch before a long run, and raise `parallel` only if
> the service can answer several requests at once.

`--jobs` splits such a run across processes only when you give it a number: each process
asks for its own batches, so the service gets that many requests at once. Without `--jobs`
a config that calls a service runs as one process, however large. A config that also picks rows
by something other than a plain list is never split; see
[Large outputs](../guides/large-outputs.md#parallelism--automatic).

In a program, one `TDC` object asks for each batch once and keeps the answers. The text, the
records and the file you take from it hold the same values, however often you read them. The
first 4 MB of a column stay in memory, and the rest goes to a temporary file. Such an object
writes its file with one worker, whatever number you pass. To have several requests on the
wire, use `parallel`.

## A whole service, in five languages

Each of these is complete and answers **both** modes: it wraps whatever you send, and
invents values when the body is empty. Pick your language — they behave identically.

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
        ? Enumerable.Range(0, count).Select(i => $"SRC-{offset + i:D3}")     // source
        : sent.Split('\n').Select(line => $"[{line} ok]");          // handler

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

No crates: the standard library has a TCP listener, and an HTTP request is a few
lines of headers followed by a body.

Start one, point `src` at its port, and run the config from
[Two modes](#two-modes-it-generates-or-it-processes) — all five produce the same output.

> [!CAUTION]
> **Read this before writing your own — it is not optional**
>
> The services above are the shortest thing that works. They number the rows and **ignore the
> seed**: change `seed` and the invented values stay the same. A service that takes a random
> number or the clock instead gives different values on every run.
>
> **[→ Writing a service generator](../guides/writing-a-service.md#top)** is the page that
> matters. It covers, with working code in all five languages:
>
> - **how to make values follow the seed**, and repeat with it, using the `X-TDC-Seed` header
>   TDC sends you — the one thing that gets this generator's guarantee back;
> - **why `value(seed, i)` and never `next()`** — a service cannot promise call order, and
>   an iterator quietly breaks when several requests arrive at once;
> - **the 32-bit trap** that makes a naive Python port silently disagree with Node and Java;
> - the pre-flight list: exact line counts, order, newlines, concurrency, batching.
>
> Skip it and your data will look fine, but it won't follow the seed, and a re-run may not
> repeat it. That's the expensive kind of wrong.

## When it goes wrong

The service is outside TDC's control, so failures are handled, not hidden:

- **`on_error="fail"`** (the default) stops the run with a message naming the sequence,
  the service and, when the run has more than one batch, the rows —
  `http service for sequence "Checked" at … (rows 10000–19999) returned 500`. A blank
  column in a finished file is a worse surprise than a clear stop.
- **`on_error="empty"`** blanks the rows of the batch that failed and finishes, for when a
  best-effort output is what you want. Checking for the gaps is then on you.
- **`429` (rate limited) always stops**, even under `empty`. TDC cannot slow down on the
  service's say-so, and going on would quietly blank the rest of the column.
- A service that **never answers** is cut off by `timeout`, which applies to each batch,
  rather than hanging the run.
- A service that **floods** — answering with far more than one value per line — is cut
  off at 64 MB per batch with an error instead of being read into memory to the end.
- A reply in **another encoding** fails the batch: `answered with text that is not UTF-8`. Read
  as UTF-8 anyway, it would lose every letter outside ASCII.
- A **source that does not send `X-TDC-Offset` back** stops a run of more than one batch, at
  its first answer and even under `empty`: `answered the batch at row 0 without echoing
  X-TDC-Offset`. Every batch after the first would otherwise repeat the first.
- A **`secret` that cannot be read** — an unset variable, a missing file — stops the run
  before that sequence sends anything, and the message names the sequence. An `http` sequence
  declared above it may have asked its own service already. Sending the batch unsigned instead
  would be the one outcome the attribute exists to prevent.

## Proving the request came from TDC

A service that answers `http` requests is doing real work — hashing a password, minting an
account number, calling a model that costs money. If it is reachable by anything other than
your own machine, it should be able to tell TDC's requests from anyone else's.

`secret=` does that **without ever putting the key on the wire**. Each request carries a
timestamp and a signature computed from the secret; the service recomputes the same thing
with its own copy and compares.

```xml
<sequence name="Hashed">
  <gen type="http" src="https://svc.example.com/hash" in="Password"
       secret="env:TDC_HTTP_SECRET"/>
</sequence>
```

Two extra headers travel with the request:

```
X-TDC-Timestamp: 1786000000
X-TDC-Signature: hex(HMAC-SHA256(secret, method \n path \n timestamp \n seed \n count \n offset \n total \n body))
```

Everything that decides the answer is inside the signature. Change the path, the body, the
count, the batch's offset, the seed or the minute, and it no longer matches. Verifying it is
a few lines:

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

`method` is always `POST`. `path` is the path and query **exactly as they arrived on the
request line**: `/hash`, `/v1/score?model=small`. In Node that is `req.url`. Read it from the
request, never from your own copy of `src=`: before sending, TDC writes every path in one
form (`%7e` becomes `~`, `'` becomes `%27`, a space becomes `%20`, an empty `?` is dropped),
because the five HTTP clients would each have changed it differently. A `src` with a `.` or
`..` segment is refused ([`TDC066`](../reference/errors.md#top)) for the same reason.

The host and port are not signed. A proxy or port forwarding changes them on the way, and
the signature would break for no reason.

All five implementations produce the **same** signature for the same request, so one
service accepts requests from any of them.

### Where the key lives

| Spelling                            | Where it reads from                                              |
| :---------------------------------- | :--------------------------------------------------------------- |
| `secret="env:TDC_HTTP_SECRET"`      | an environment variable — **the recommended one**                |
| `secret="file:~/.tdc/service.key"`  | a file, trimmed; relative paths resolve beside the config         |
| `secret="k7Fm2p…"`                  | the value itself — works, and warns ([`TDC284`](../reference/errors.md#top)) |

The literal warns rather than fails because a service on `127.0.0.1` for an afternoon is a
real use. But a config goes into version control and the key goes with it, which is why the
other two spellings exist. `secret=""` is an error: signing with nothing produces a
signature anyone could forge.

### What signing does and does not do

- It proves the sender **holds the secret**, and that the request was not altered on the way.
- The timestamp is what makes a captured request useless tomorrow — **how strict that
  window is, is your service's decision.** TDC sends its real clock, not the run's
  `--now`, so a config pinned to a past date still works.
- **The window does not make a request single-use.** Inside it, a captured request can be
  sent again as often as anyone likes, and every copy makes your service do the work again.
  If that work is expensive, remember the signatures you have already seen for the length
  of the window, or limit the request rate.
- The path is signed, the host is not. One secret can serve every path of one service, but
  **two services that share a secret accept each other's requests** for the same path. Give
  each service its own.
- **Behind a proxy that rewrites the path** (TDC calls `/tdc/hash`, the service sees
  `/hash`), check the signature against the outside path: your service has to know its
  prefix.
- The secret has **no expiry**. A test that runs once a quarter signs correctly with a key
  set months ago, which is why this is a signature and not an expiring token.
- It does **not hide the contents.** Over plain `http://` the body and reply are visible to
  anyone listening. If real secrets travel through the service, use `https://` as well —
  the two solve different problems.
- The signature changes every run, because the timestamp does. That has no effect on the
  data.

## What it does not promise

This is the one generator that trades away guarantees the rest of TDC keeps. State them
to yourself before reaching for it:

- **Not reproducible by TDC alone.** The service decides the values, so `seed` guarantees
  nothing and **a re-run may give different data**. It repeats only when the service computes
  every value from what TDC sends it — see
  [Writing a service generator](../guides/writing-a-service.md#reproducibility-what-the-seed-is-for).
- **Order follows the service**, not the seed.
- **Your service's pace.** The run is as fast as the service answers — see the
  [warning above](#batches-one-request-per-ten-thousand-rows). Against a public endpoint, a
  large run is also a large number of outbound calls: a hundred per million rows.
- **Not rearranged.** An `http` column cannot be a member of `<uniq>` or `<distinct>`
  ([`TDC314`](../reference/errors.md#top)): those groups move values between rows or ask for
  another one, and an answer belongs to the row it was asked for. Put the group around the
  columns the service reads, and leave the `http` column outside it.
- **Checked, not made, unique.** `uniq="true"` on an `http` sequence of its own does not
  draw anything — the service decides the values. The run reads every answer before the
  first row is written and stops at the first repeat, naming both rows. The service is
  still asked for each batch once.

## See also

- [Writing a service generator](../guides/writing-a-service.md#top) — working services in Node, Python, Java, C# and Rust
- [Generators overview](../generators/overview.md#top)
- [Error codes](../reference/errors.md#top) — `TDC065`–`TDC069`, `TDC284`, `TDC313`, `TDC314`, and the run-time failures

---

← Previous: [Pattern](./pattern.md#top) · **[Contents](../README.md#top)** · Next: [Running total](./running.md#top) →

📖 **[Read this on the documentation site →](https://nickliapin.github.io/tdcv2/docs/generators/http)**
