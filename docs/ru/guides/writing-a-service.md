<a name="top"></a>

[English](../../guides/writing-a-service.md#top) · **Русский** · [Español](../../es/guides/writing-a-service.md#top)

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/guides/writing-a-service)**

← Назад: [Большие объёмы](./large-outputs.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Производительность](./performance.md#top) →

---

# Как написать сервис-генератор

[Генератор `http`](../generators/http.md#top) отдаёт решение о значениях сервису, который
написали вы. Эта страница — вторая половина: **как написать такой сервис** на любом из
пяти языков, чтобы он был быстрым, корректным и **воспроизводимым**. Воспроизводимость требует
отдельных усилий: сервис волен отвечать по-разному на каждый запрос.

Ниже по одному рабочему сервису на язык. Каждый закрывает оба режима: придумывает номера
счетов, когда у него просят значения, и приписывает контрольную цифру Луна, когда ему
значения присылают.

## Что сервис обязан делать

Полный контракт — на [странице генератора](../generators/http.md#контракт-который-реализует-ваш-сервис).
Чтобы написать сервис, хватает вот этой части:

- приходит **`POST`** с заголовками `X-TDC-Count: N`, `X-TDC-Offset: K` и `X-TDC-Seed: <hex>`;
- **тело** — это `N` значений, по одному на строку, либо **пустое**, что значит «придумай их»;
- `K` — строка прогона, с которой начинается запрос. Прогон длиннее одного
  [пакета](../generators/http.md#пакеты-один-запрос-на-десять-тысяч-строк) — по умолчанию
  десяти тысяч строк — приходит несколькими запросами, и строка _i_ запроса — это строка
  `K + i` прогона;
- **`X-TDC-Input: N`** присутствует ровно тогда, когда вызывающий прислал входные данные, и
  говорит, сколько строк в теле. Читать его необязательно, но стоит — см. ниже;
- ответить нужно ровно **`N` строками**, в том же порядке;
- источник отвечает с заголовком **`X-TDC-Offset: K`** — тем значением, что получил. По нему
  TDC знает, что сервис прочитал смещение; прогон длиннее одного пакета без него
  останавливается;
- обычный текст, никакого JSON нигде не требуется.

**Сравнивайте имена заголовков без учёта регистра**, как того требует HTTP. Пять реализаций
пишут их на проводе по-разному: HTTP-библиотека Python приводит `X-TDC-Count` к каноническому
`X-Tdc-Count`. Все помощники, которые используются на этой странице (`self.headers.get` в
Python, `getRequestHeaders().getFirst` в Java, `req.headers` в Node), регистр уже игнорируют.
Сервис, который сравнивает имя как обычную строку, будет работать с четырьмя рантаймами и не работать
с пятым.

### Читайте `X-TDC-Input`, если можете

«Пустое тело значит придумай значения» верно почти всегда и неверно в одном случае:
конфигурация, у которой колонка в `in=` держит единственное пустое значение, тоже шлёт
пустое тело. Без заголовка эти два случая неразличимы, и сервис, угадавший «источник»,
придумывал значение там, где его просили обработать.

```js
const declared = req.headers['x-tdc-input'];      // undefined → входных данных не прислали
const inputs =
  declared === undefined ? [] :
  Number(declared) === 0 ? [] :
  body.length === 0 ? [''] : body.split('\n');
```

Сервис, который заголовок игнорирует, работает ровно как раньше — ради этого он и сделан
заголовком, а не новым форматом тела.

## Сервис на пяти языках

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

Запуск: `node service.mjs`, затем направьте `src` на `http://127.0.0.1:5701/`.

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

Запуск: `python3 service.py`, затем направьте `src` на `http://127.0.0.1:5702/`.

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

Запуск: `javac Service.java && java Service`, затем направьте `src` на
`http://127.0.0.1:5703/`.

#### C#

```csharp
using System.Net;
using System.Text;

// FNV-1a (32 бита). Без `unchecked` константа ниже не компилируется как int.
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

// Режим источника: восьмизначный счёт для строки `i`, зависящий только от (seed, i).
static string AccountFor(string seed, int i) =>
    ((uint)Fnv1a($"{seed}#{i}") % 100000000L).ToString("D8");

// Режим обработчика: контрольная цифра Луна от присланного.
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
        ? Enumerable.Range(0, count).Select(i => AccountFor(seed, offset + i))   // источник
        : body.Split('\n').Select(line => line + Luhn(line));           // обработчик

    byte[] payload = Encoding.UTF8.GetBytes(string.Join("\n", lines));
    ctx.Response.ContentType = "text/plain";
    ctx.Response.AddHeader("X-TDC-Offset", offset.ToString());
    ctx.Response.ContentLength64 = payload.Length;
    ctx.Response.OutputStream.Write(payload);
    ctx.Response.Close();
}
```

Запуск: `dotnet run`, затем направьте `src` на `http://127.0.0.1:5704/`.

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

Запуск: `cargo run`, дальше указать `src` на `http://127.0.0.1:5705/`. Ни одной
зависимости: `wrapping_mul` даёт ту самую 32-битную арифметику, которая нужна FNV-1a.

Любой из пяти, на одном и том же конфиге:

<!-- doc-check: skip needs one of this page's own services listening on 127.0.0.1:5701 -->

```xml
<tdc>
  <env count="3" seed="demo">
    <sequence name="Payload"><gen type="number" value="10000000..99999999"/></sequence>
    <sequence name="Card"><gen type="http" src="http://127.0.0.1:5701/" in="Payload"/></sequence>
    <sequence name="Acct"><gen type="http" src="http://127.0.0.1:5701/"/></sequence>
  </env>
  <block>
    <line><data>${{Payload}} -> ${{Card}}   |  счёт: ${{Acct}}</data></line>
  </block>
</tdc>
```

`tdcv2 demo.tdc`

```
10047634 -> 100476340   |  счёт: 71102997
48577070 -> 485770705   |  счёт: 54325378
44149883 -> 441498839   |  счёт: 37547759
```

`Card` прошла через обработчик — полезная часть вернулась с контрольной цифрой. `Acct`
придумана из одного лишь сида. Поменяйте порт на 5702, 5703, 5704 или 5705 — вывод будет символ в
символ тем же.

## Воспроизводимость: зачем нужен сид

Генератор `http` — единственное место, где TDC [жертвует своей гарантией](../generators/http.md#чего-он-не-обещает):
значения решает сервис, поэтому движок не может обещать, что повторный прогон
воспроизведётся. **Ваш сервис — может**, и `X-TDC-Seed` это и делает возможным.

Правило в одну строку: **выводите каждое значение из сида, никогда — из часов или
генератора случайных чисел.**

```js
accountFor(seed, offset + i); // reproducible — same seed, same row, same answer
Math.random(); // not
new Date(); // not
```

Сид, который шлёт TDC, стабилен между прогонами и **разный для каждой
последовательности**, поэтому две `http`-последовательности к одному сервису никогда не
получат один и тот же поток.

Написанный так прогон воспроизводится:

`tdcv2 demo.tdc — дважды`

```
прогон 1:  71102997  54325378  37547759
прогон 2:  71102997  54325378  37547759
```

### Считайте строку напрямую, а не перебором

Обратите внимание на форму `accountFor(seed, offset + i)`: она принимает **строку
прогона** — смещение запроса плюс строку в нём — и возвращает значение этой строки, не таща
состояние между вызовами. Это сделано нарочно, и это стоит перенять. Именно смещение держит
это между пакетами: строка 10 000 приходит строкой 0 второго запроса, и выйти она должна
строкой 10 000, а не снова строкой 0.

Генератор, который идёт по последовательности — «вызови `next()` N раз», — обязан
вызываться в правильном порядке, с начала и ровно один раз. Рассчитывать на это сервис не
может: с `parallel=` или `--jobs` несколько запросов приходят сразу и в любом порядке, а
следующий прогон снова начинается со строки 0, пока сервис продолжает работать. Функция без
состояния от `(сид, i)` даёт одни и те же ответы при любом порядке, а писать её не сложнее.

### Ловушка: 32 бита на пяти языках

Чтобы все пять сошлись, должна сойтись арифметика. Именно здесь ломается наивный перенос,
и лечится это одной строкой на язык:

| Язык   | Что удерживает хеш в 32 битах                                                             |
| :----- | :---------------------------------------------------------------------------------------- |
| Node   | `Math.imul(h, prime) >>> 0` — обычное `*` прошло бы через double и потеряло младшие биты  |
| Python | `& 0xFFFFFFFF` — целые здесь неограниченной длины, само ничего не переполнится            |
| Java   | ничего — умножение `int` уже заворачивается                                               |
| C#     | `unchecked { … }` — `int` заворачивается и сам, но `(int)0x811C9DC5` без него не компилируется |
| Rust   | `wrapping_mul` — обычное `*` в отладочной сборке _паникует_ на переполнении               |

Пропустите это в Python — числа будут расти бесконечно и тихо дадут значения, отличные от
остальных. Движку TDC приходится решать ровно ту же задачу: его генератор случайных
чисел написан через `Math.imul` и 32-битные операции именно ради того, чтобы все пять
реализаций совпадали, — так что ограничение это не выдумка примера.

Все пять сервисов выше были запущены и получили один и тот же вопрос — восемь значений,
один сид, — а ответы сверены:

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

Идентичны, а не «похожи». Если переносите это на шестой язык — сделайте ту же
проверку, прежде чем доверять.

### Обработчик обычно воспроизводим и так

Стоит заметить: `luhn()` вообще не трогает сид. Обработчик считает ответ **из того
значения, что вы ему прислали**, то есть он чистая функция по своей природе: тот же вход —
тот же выход, в любом прогоне. Работать ради воспроизводимости приходится только режиму
**источника**.

## Если до сервиса дотягивается кто-то ещё

Сервис-генератор обычно делает то, чего не хотелось бы позволять постороннему: считает хеш
пароля, выдаёт номер счёта, тратит деньги на вызов модели. На `127.0.0.1` защитой служит
сам сокет. Где угодно ещё — попросите вызывающего подписываться.

Конфигурация добавляет [`secret=`](../generators/http.md#доказать-что-запрос-от-tdc); с
запросом тогда едут ещё два заголовка, а сам секрет не едет никуда:

```
X-TDC-Timestamp: 1786000000
X-TDC-Signature: hex(HMAC-SHA256(secret, method \n path \n timestamp \n seed \n count \n offset \n total \n body))
```

Проверка — те же несколько строк на любом языке: пересчитать и сравнить.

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

`seed`, `count` и `offset` берутся из `X-TDC-Seed`, `X-TDC-Count` и `X-TDC-Offset`, а `body` —
это тело запроса текстом, ещё не разделённое на строки.

`req.url` — путь и строка запроса так, как они пришли в строке запроса HTTP, `/hash?v=2`,
без разбора и раскодирования. В других серверах то же значение называется иначе:
`self.path` в `http.server` Python, `getRawPath()` плюс `getRawQuery()` в Java, `RawUrl` в
.NET. Раз путь подписан, один секрет может закрывать все адреса сервиса: запрос, подписанный
для одного пути, на любом другом получит 401.

Четыре вещи, которые стоит знать до того, как писать эту проверку:

- **Окно выбираете вы.** TDC ставит свои настоящие часы и ничего больше; насколько старым
  может быть запрос, прежде чем вы его отклоните, — ваша политика. Несколько минут —
  разумное значение по умолчанию, и оно требует, чтобы часы на двух машинах примерно
  совпадали.
- **Секрет не протухает**, поэтому набор тестов, который гоняют раз в квартал, подпишется
  верно. Ради этого здесь подпись, а не токен.
- **Подпись — не шифрование.** По обычному `http://` тело всё ещё читается тем, кто сидит
  на канале. Если сами значения чувствительные, добавьте `https://`.
- **Подписанный запрос не одноразовый.** Внутри окна его можно отправить сколько угодно
  раз. Если работа дорогая, запоминайте уже виденные подписи на время окна или ограничьте
  частоту запросов.

## Прежде чем направлять на него TDC

Короткий список, и каждый пункт взят из того, как этот генератор ломается на деле:

- **Отвечайте ровно `N` строками.** Одной больше или меньше — и прогон встанет с
  `returned N line(s) for a batch of M`. Проверка существует потому, что расхождение в
  длине означает: ответы больше не совпадают со строками, иначе была бы тихая порча.
- **Держите порядок.** Строка _i_ ответа должна отвечать строке _i_ запроса. Перестановку
  TDC обнаружить не может — вы просто получите неверные данные.
- **В значениях не должно быть перевода строки**, ни туда, ни обратно: протокол
  построчный, а TDC отправляет значение как есть. Одно значение из двух строк делает тело на
  строку длиннее, чем сказано в `X-TDC-Input`, и прогон останавливается с
  `returned N line(s) for a batch of M`.
- **Возвращайте `X-TDC-Offset`** из источника — то значение, что получили. Источник, который
  о нём забыл, отвечает на каждый пакет строками 0, 1, 2… — TDC такой прогон отклоняет,
  а не пишет одни и те же значения раз за разом.
- **Будьте безопасны при одновременных вызовах**, прежде чем поднимать `parallel=` или
  передавать `--jobs`. По умолчанию TDC шлёт по одному запросу.
- **Обрабатывайте всю пачку одним запросом.** Не разворачивайте её внутри в вызов на
  каждое значение — именно пачка держит скорость.
- **Отказывайте до того, как начали работать.** Если проверяете подпись, проверяйте её первой:
  сервис, который посчитал хеши тысячи паролей и только потом отклонил запрос, деньги уже
  потратил.

## См. также

- [Генератор `http`](../generators/http.md#top) — атрибуты, контракт, режимы отказа
- [Коды ошибок](../reference/errors.md#top) — `TDC065`–`TDC069`, `TDC284` и `TDC313`

---

← Назад: [Большие объёмы](./large-outputs.md#top) · **[Оглавление](../README.md#top)** · Вперёд: [Производительность](./performance.md#top) →

📖 **[Открыть на сайте документации →](https://nickliapin.github.io/tdcv2/ru/docs/guides/writing-a-service)**
