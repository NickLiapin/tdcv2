#!/usr/bin/env node
/**
 * The values written beside the code in the READMEs and the docs are the real ones.
 *
 * `docs:examples` runs a config and compares it with the transcript under it. It never
 * reads the READMEs, and it never reads a value written in a comment:
 *
 *   demo.person.lastName(); // 'Price'
 *
 * Those are the first values anyone sees, and nothing tied them to the engine. When the
 * draws changed, 328 of them in 35 files went on showing the old ones.
 *
 * What is read here, in all five languages:
 *
 *   - Quick API calls, in the READMEs and on every docs page;
 *   - rows read from a config in code: `rows[0]; // { Id: '1', … }`;
 *   - in the READMEs, the output under a config, the counts under `sort | uniq -c`,
 *     and the error text of a misspelled address.
 *
 * Everything is worked out by the TypeScript build and then written the way the language
 * of the block prints it. `npm run parity` is what holds the other four to the same values.
 *
 * Reading is strict, because a check that quietly finds nothing passes for ever. A comment
 * beside a call is the value, or one of the REMARKS below, or a failure. A seeded call with
 * nothing beside it, a README without a value of each kind, and a README output no rule
 * here recognises are failures too.
 *
 *   node scripts/check-readme-values.mjs            # check
 *   node scripts/check-readme-values.mjs --update   # rewrite what fits on one line
 *   node scripts/check-readme-values.mjs FILE…      # only these files
 */

import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { join, relative, resolve } from "node:path";
import { pathToFileURL } from "node:url";

import { DOC_ROOTS, REPO, docFiles, matches } from "./doc-examples.mjs";

const BUILD = join(REPO, "typescript/dist/index.js");
if (!existsSync(BUILD)) {
  console.error(
    "check-readme-values: typescript/dist is missing — run `npm run build` first.",
  );
  process.exit(1);
}
const { TDC, tdc } = await import(pathToFileURL(BUILD).href);

const READMES = [
  "README.md",
  "README.ru.md",
  "README.es.md",
  "typescript/README.md",
  "python/README.md",
  "java/README.md",
  "csharp/README.md",
  "rust/README.md",
].map((file) => join(REPO, file));

/** What's new shows the values of the release it describes, not of this one. */
const HISTORY = /\/whats-new(-archive)?\.mdx$/;

/** The docs pages draw their unseeded examples under this seed; quick-api.mdx says so. */
const PAGE_SEED = "demo";

const LANGUAGES = new Set([
  "typescript",
  "ts",
  "python",
  "java",
  "csharp",
  "rust",
]);

/**
 * Comments beside a call that are not its value. The list is closed on purpose: a comment
 * that is neither the value nor in here fails, so a stale value cannot pass for prose.
 * What a remark captures has to be in the true value.
 */
const REMARKS = [
  /^(?:five of them|сразу пять|cinco de ellos)$/,
  /^(?:one of the three|одно из трёх|uno de los tres)$/,
  /^(?:always|всегда|siempre) '([^']+)' — /,
  /^(?:pinned and in Russian|закреплено и по-русски|fijado y en ruso)$/,
  /^(?:after|после|tras) `(?:java -jar tdcv2-cli\.jar|tdcv2) pack add ru`$/,
  /^(?:one row by its position|одна строка по позиции|una fila por su posición): .* (\d+)$/,
  /^(?:the whole output as text|весь вывод текстом|toda la salida como texto), /,
  /^(?:a|una fila) (Female|Male)(?: row)?$/,
  /^(женская|мужская) строка$/,
];
/** The Russian page inflects the word; the cell holds it in the dictionary form. */
const CELL = { женская: "Женщина", мужская: "Мужчина" };

/** What an unseeded call says. In a README it can say nothing else: no value there is true. */
const UNSEEDED =
  /^(?:a different surname on every run|каждый запуск — другая фамилия|un apellido distinto en cada ejecución)$/;

/** The Russian call on a machine without the Russian pack: the page shows the error. */
const NOT_INSTALLED =
  /^(?:TdcQuick(?:Error|Exception)|Err\(QuickError\)): the "ru" pack is not/;

const problems = [];
let updated = 0;

// ---------------------------------------------------------------- reading a page

/** Every fenced block: its language, its text and the line its text starts on. */
function fences(source) {
  const lines = source.split("\n");
  const out = [];
  for (let i = 0; i < lines.length; i++) {
    const open = /^\s*(`{3,})(\w*)/.exec(lines[i]);
    if (!open) continue;
    let end = i + 1;
    while (end < lines.length && lines[end].trim() !== open[1]) end++;
    out.push({ lang: open[2], line: i + 2, lines: lines.slice(i + 1, end) });
    i = end;
  }
  return out;
}

/** Where the comment on a line starts, reading past quoted text; -1 without one. */
function commentStart(line, mark) {
  let quote = "";
  for (let i = 0; i < line.length; i++) {
    if (quote !== "") {
      if (line[i] === "\\") i++;
      else if (line[i] === quote) quote = "";
    } else if (line.startsWith(mark, i)) return i;
    else if (line[i] === '"' || line[i] === "'" || line[i] === "`")
      quote = line[i];
  }
  return -1;
}

/** Round and square brackets still open at the end of this code, quoted text aside. */
function openBrackets(code) {
  const bare = code.replace(/"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'/g, "");
  return (
    (bare.match(/[([]/g) ?? []).length - (bare.match(/[)\]]/g) ?? []).length
  );
}

/**
 * The statements of a block, each with the comment that belongs to it: on its last line,
 * or on the lines right under it. A comment after a blank line belongs to nobody.
 */
function statements(block) {
  const mark = block.lang === "python" ? "#" : "//";
  const out = [];
  let code = "";
  let last; // the statement the next comment line would belong to
  for (const [i, line] of block.lines.entries()) {
    const at = commentStart(line, mark);
    const text = (at < 0 ? line : line.slice(0, at)).trim();
    const claim = at < 0 ? "" : line.slice(at + mark.length).trim();
    if (text === "" && code === "") {
      if (claim === "") last = undefined;
      else if (last?.open) {
        last.claims.push(claim);
        last.line ??= block.line + i;
      }
      continue;
    }
    code = `${code} ${text}`.trim();
    if (openBrackets(code) > 0) continue;
    last = { code, claims: claim === "" ? [] : [claim], open: claim === "" };
    if (claim !== "") last.line = block.line + i;
    last.at = block.line + i;
    out.push(last);
    code = "";
  }
  return out.map(({ code: text, claims, line, at }) => ({
    code: text.replace(/[;?]+$/, ""),
    claim: claims.join(" ").replace(/\s+/g, " "),
    line: line ?? at,
    oneLine: claims.length === 1,
  }));
}

// ---------------------------------------------------------------- the Quick API

const SEEDED =
  /^(?:tdc\.seed|Quick\.seeded|Quick\.Seed|Quick::seeded)\("([^"]*)"\)(?:\.locale\("([^"]*)"\))?/;

/** `tdc.toArray()`: one name and not a Quick method, so `tdc` is a config object here. */
const METHOD =
  /^tdc\.(?!(?:get|get_with|gen|genMany|gen_many|many)\()\w+(?:\(|$)/;

/** A line that calls the Quick API, in any of the five languages. */
const CALL =
  /\bQuick(?:\.\w+\(|::\w+\()|\btdc\.(?:seed|gen|person|common|country|lang)\b|\btdc\.get\("/;

const pinned = (seed, locale = "en") => ({
  root: tdc.seed(seed).locale(locale),
  pinned: true,
});

/** `const x = …`, `Quick x = …`, `let mut x = …` — and never the `=` inside a call. */
function assignment(code) {
  const m = /^([^()"'=]*?)(\w+)\s*=\s*(\S.*)$/s.exec(code);
  return m ? { name: m[2], value: m[3] } : { value: code };
}

/**
 * The arguments of a call in any of the five spellings: a count, a bare string, and
 * attributes as an object, keywords, a Map, a Dictionary or a slice of pairs.
 * `undefined` when anything in them is left unread.
 */
function readArguments(text, lang) {
  const pairs =
    lang === "java" || lang === "rust" ? /Map\.of\(|&\[/.exec(text) : null;
  const read = { strings: [], attributes: {} };
  const token =
    /\s*(?:"([^"]*)"|(\d+)|(\w+)|([:=])|new Dictionary<string, string>|Map\.of|[\s(){}[\],&*]+)/y;
  const loose = [];
  let key;
  let named = false;
  while (token.lastIndex < text.length) {
    const from = token.lastIndex;
    const m = token.exec(text);
    if (!m) return undefined;
    if (m[4] !== undefined) named = true;
    else if (m[2] !== undefined) read.count = Number(m[2]);
    else if (m[3] !== undefined) {
      const rest = text.slice(from).trimStart();
      const skip = /^(?:new Dictionary<string, string>|Map\.of)/.exec(rest);
      if (skip) token.lastIndex = text.length - rest.length + skip[0].length;
      else key = m[3];
    } else if (m[1] !== undefined) {
      if (named) {
        read.attributes[key] = m[1];
        named = false;
        key = undefined;
      } else if (pairs && from >= pairs.index) loose.push(m[1]);
      else if (/^\s*["']?\]?\s*[:=]/.test(text.slice(token.lastIndex)))
        key = m[1];
      else read.strings.push(m[1]);
    }
  }
  if (named || key !== undefined || loose.length % 2 !== 0) return undefined;
  for (let i = 0; i < loose.length; i += 2)
    read.attributes[loose[i]] = loose[i + 1];
  return read;
}

/** What a Quick call draws, `undefined` when this is not a call we can read. */
function drawn(root, tail, lang) {
  const asText = lang === "java" || lang === "rust";
  const m = (asText ? /^\.(\w+)\((.*)\)$/s : /^((?:\.\w+)+)\((.*)\)$/s).exec(
    tail,
  );
  const args = m && readArguments(m[2], lang);
  if (!args) return undefined;
  let path;
  if (asText) {
    const named = args.strings.shift();
    if (named === undefined) return undefined;
    if (/^gen/.test(m[1])) path = ["gen", named];
    else if (/^(?:get|get_with|many)$/.test(m[1])) path = named.split(".");
    else return undefined;
  } else {
    path = m[1].slice(1).split(".");
    if (path.at(-1) === "many") path.pop();
  }
  const attributes =
    Object.keys(args.attributes).length > 0 ? args.attributes : undefined;
  const given = args.strings[0] ?? attributes;
  try {
    const node = path.reduce((at, segment) => at[segment], root);
    return args.count === undefined
      ? node(given)
      : node.many(args.count, given);
  } catch (error) {
    return error.message;
  }
}

// ---------------------------------------------------------------- rows of a config

const CONSTRUCTOR = /\b(?:new TDC|TDC|new Tdc|TDC\.options|Tdc::\w+)\(/;
const OVERRIDES =
  /\b(?:count|seed|Count|SeedValue|locale|Locale)\b\s*(?::|=|\()/;
const ALL_ROWS = /\.(?:toArray|to_array|ToArray)\(\)$/;
const ROW =
  /^(\w+)(?:\[(\d+)\]|\.(?:get|getAt)\((\d+)\)|\.get_at\((\d+)\)(?:\.unwrap\(\))?)?(?:\.([A-Z]\w*)|\["(\w+)"\]|\.get\("(\w+)"\))?$/;
const LOOP = /^(?:for|foreach)\s*\(?\s*(?:[\w.<>]+\s+)?(\w+)\s+(?:of|in|:)\s/;
/** A comment that can only be a value, whatever it stands beside. */
const VALUE = /^(?:['"{[]|Some\(|\d+$)|…$/;

const runs = new Map();
function run(config) {
  if (!runs.has(config)) runs.set(config, new TDC({ configString: config }));
  return runs.get(config);
}

/** Only the call itself: `Console.WriteLine(rows[0])` and `println!("{:?}", rows[0])`. */
const unwrapped = (code) =>
  /^(?:Console\.WriteLine|System\.out\.println|console\.log|print|println!)\((?:"\{:\?\}", )?(.*)\)$/s.exec(
    code,
  )?.[1] ?? code;

/** The value of an expression over a config's rows; `undefined` when it is not one. */
function rowValue(code, names) {
  const value = unwrapped(assignment(code).value);
  if (CONSTRUCTOR.test(value)) {
    return ALL_ROWS.test(value) && names.config
      ? run(names.config).toArray()
      : undefined;
  }
  const count = /^(\w+)\.(?:count\(\)|Count)$|^len\((\w+)\)$/.exec(value);
  if (count) {
    const data = names.vars.get(count[1] ?? count[2]);
    return data && String(run(data).count());
  }
  const whole =
    /^(\w+)\.(?:toString|to_string|ToString)\(\)$|^str\((\w+)\)$/.exec(value);
  if (whole) {
    const data = names.vars.get(whole[1] ?? whole[2]);
    return data && run(data).toString();
  }
  const m = ROW.exec(value.replace(ALL_ROWS, ""));
  if (!m) return undefined;
  const field = m[5] ?? m[6] ?? m[7];
  const index = m[2] ?? m[3] ?? m[4];
  if (names.row === m[1] && names.config && field && index === undefined) {
    return run(names.config)
      .toArray()
      .map((row) => row[field]);
  }
  const data = names.vars.get(m[1]);
  if (!data) return undefined;
  if (index === undefined)
    return ALL_ROWS.test(value) ? run(data).toArray() : undefined;
  const row = run(data).getAt(Number(index));
  return field === undefined ? row : row[field];
}

// ---------------------------------------------------------------- how a value is written

const quoted = (q) => (text) => `${q}${text}${q}`;

/** One row the way this language prints it. */
function rowForm(row, lang) {
  const cells = Object.entries(row);
  if (lang === "java" || lang === "csharp") {
    return `{${cells.map(([name, value]) => `${name}=${value}`).join(", ")}}`;
  }
  if (lang === "rust") {
    cells.sort(([a], [b]) => (a < b ? -1 : 1));
    return `{${cells.map(([name, value]) => `"${name}": "${value}"`).join(", ")}}`;
  }
  if (lang === "python") {
    return `{${cells.map(([name, value]) => `'${name}': '${value}'`).join(", ")}}`;
  }
  return `{ ${cells.map(([name, value]) => `${name}: '${value}'`).join(", ")} }`;
}

/** Every way a page may write this value beside code in this language. */
function forms(value, lang) {
  if (typeof value === "string") {
    const all = [value, quoted("'")(value), quoted('"')(value)];
    return lang === "rust" ? [...all, `Some("${value}")`] : all;
  }
  if (!Array.isArray(value)) return [rowForm(value, lang)];
  const cells = value.map((cell) =>
    typeof cell === "string" ? cell : rowForm(cell, lang),
  );
  const text = typeof value[0] === "string";
  switch (lang) {
    case "java":
      return [`[${cells.join(", ")}]`];
    case "csharp":
      return [
        cells.join(", "),
        `a List<string>: ${cells.map(quoted('"')).join(", ")}`,
      ];
    case "rust":
      return [`[${(text ? cells.map(quoted('"')) : cells).join(", ")}]`];
    case "python":
      return [`[${(text ? cells.map(quoted("'")) : cells).join(", ")}]`];
    default:
      return [`[ ${(text ? cells.map(quoted("'")) : cells).join(", ")} ]`];
  }
}

/** A value and the words after it: `Price, on every run`, `119939949 — with its real …`. */
function split(claim) {
  const [, value, words = ""] =
    /^(Some\("[^"]*"\)|'[^']*'|"[^"]*"|.*?)((?:,| —) \p{Ll}.*)?$/su.exec(claim);
  return { value, words };
}

/** Is this what the page says? Text and lists may stop at a `…`. */
function says(claim, value, lang) {
  if (claim.endsWith("…") || /…['"]$/.test(claim)) {
    if (typeof value === "string") {
      const shown = claim
        .replace(/^(['"])(.*)…\1$/s, "$2")
        .replaceAll("\\n", "\n");
      return shown !== claim && shown.length > 0 && value.startsWith(shown);
    }
    const shown = claim.split(", ").slice(0, -1);
    return (
      Array.isArray(value) &&
      shown.length > 0 &&
      shown.every((v, i) => v === value[i])
    );
  }
  return forms(value, lang).some(
    (form) => form.replace(/\s+/g, " ") === split(claim).value,
  );
}

/** Is this one of the values a remark is about: the value itself, or a cell of the row? */
const holds = (value, cell) =>
  typeof value === "string"
    ? value === cell
    : Object.values(value).includes(cell);

/** The true value as the page would write it, no longer than what the page shows. */
function truthFor(claim, value, lang) {
  if (!Array.isArray(value) || !claim.endsWith("…"))
    return forms(value, lang)[0];
  return `${value.slice(0, claim.split(", ").length - 1).join(", ")}, …`;
}

/** The same claim with the true value in it, in the shape the page already uses. */
function corrected(claim, value, lang) {
  if (Array.isArray(value) && claim.endsWith("…"))
    return truthFor(claim, value, lang);
  const { value: old, words } = split(claim);
  const shape = (text) => /^(?:Some\("|a List|['"[{]?)/.exec(text)[0];
  const form = forms(value, lang).find(
    (candidate) => shape(candidate) === shape(old),
  );
  return form === undefined || old.includes("…") ? undefined : form + words;
}

// ---------------------------------------------------------------- judging a block

/** Judge one comment. Returns whether it was a value, right or wrong. */
function judge(page, statement, value, lang) {
  const { claim, line } = statement;
  if (says(claim, value, lang)) return true;
  const remark = REMARKS.map((pattern) => pattern.exec(claim)).find(
    (m) => m !== null,
  );
  if (
    remark &&
    (remark[1] === undefined || holds(value, CELL[remark[1]] ?? remark[1]))
  )
    return false;
  const next = statement.oneLine ? corrected(claim, value, lang) : undefined;
  page.wrong(line, claim, truthFor(claim, value, lang), next && [claim, next]);
  return true;
}

function checkQuick(page, block, all) {
  const { lang } = block;
  const roots = new Map();
  let seeded = false;
  for (const statement of all) {
    const code = statement.code.replace(/'([^']*)'/g, '"$1"');
    const { name, value } = assignment(code);
    const seed = SEEDED.exec(value);
    if (seed && seed[0] === value) {
      roots.set(name, pinned(seed[1], seed[2]));
      seeded = true;
      continue;
    }
    const at = /^(\w+)(?=\.)/.exec(value)?.[1];
    // Without a seed: a README draws at random, a docs page draws under its own seed.
    if (at === "tdc" && !roots.has("tdc")) {
      roots.set("tdc", { ...pinned(PAGE_SEED), pinned: !page.readme });
    }
    if (at === "tdc" && UNSEEDED.test(statement.claim)) continue;
    const root = seed ? pinned(seed[1], seed[2]) : roots.get(at);
    if (!root) {
      // `int.Parse(tdc.gen.number(…))` shows a call and claims nothing about it.
      const mentions = [...roots.keys(), "tdc"].some((r) =>
        new RegExp(`\\b${r}\\.`).test(code),
      );
      if (mentions && statement.claim !== "") {
        page.wrong(
          statement.line,
          statement.claim,
          "a call this script can read",
        );
      }
      continue;
    }
    if (NOT_INSTALLED.test(statement.claim)) continue;
    if (
      at === "tdc" &&
      !seed &&
      METHOD.test(value) &&
      !VALUE.test(statement.claim)
    )
      continue;
    if (!root.pinned) {
      if (statement.claim !== "") {
        page.wrong(
          statement.line,
          statement.claim,
          "no value: the call has no seed",
        );
      }
      continue;
    }
    const truth = drawn(
      root.root,
      value.slice(seed ? seed[0].length : at.length),
      lang,
    );
    if (truth === undefined) {
      // `tdc.gen("number", …)?.parse()` uses a value and does not say which.
      if (statement.claim !== "" || at !== "tdc") {
        page.wrong(
          statement.line,
          statement.code,
          "a call this script can read",
        );
      }
    } else if (statement.claim !== "") {
      if (judge(page, statement, truth, lang)) page.found.quick++;
    } else if (roots.has(at) && at !== "tdc") {
      page.wrong(
        statement.line,
        "(nothing beside a seeded call)",
        forms(truth, lang)[0],
      );
    }
  }
  if (seeded && !all.some((s) => s.claim !== "")) {
    page.wrong(
      block.line,
      "(a seeded block)",
      "at least one value beside its calls",
    );
  }
}

function checkRows(page, block, all, inline, onPage) {
  const names = { vars: new Map(), config: undefined, row: undefined };
  for (const statement of all) {
    const { name, value } = assignment(statement.code);
    if (CONSTRUCTOR.test(value)) {
      names.config = OVERRIDES.test(value) ? undefined : (inline ?? onPage);
      if (name !== undefined && names.config)
        names.vars.set(name, names.config);
    } else if (name !== undefined && ALL_ROWS.test(value)) {
      const from = names.vars.get(value.replace(ALL_ROWS, ""));
      if (from) names.vars.set(name, from);
    }
    const loop = LOOP.exec(statement.code);
    if (loop) names.row = loop[1];
    if (statement.claim === "") continue;
    const truth = rowValue(statement.code, names);
    if (truth !== undefined) {
      if (judge(page, statement, truth, block.lang)) page.found.rows++;
    } else if (VALUE.test(statement.claim)) {
      page.wrong(
        statement.line,
        statement.claim,
        "an expression this script can read",
      );
    }
  }
}

// ---------------------------------------------------------------- the outputs in a README

const COUNTS = /^cut -d, -f(\d+) \S+\.csv \| tail -n \+2 \| sort \| uniq -c$/;

/** What an unlabelled block under a config shows; `undefined` when no rule reads it. */
function outputOf(body, command, config) {
  const address = /^unknown address "([^"]+)"/.exec(body);
  if (address) {
    try {
      address[1]
        .split(".")
        .reduce((at, segment) => at[segment], pinned("demo").root)();
    } catch (error) {
      return error.message;
    }
    return "(the address exists)";
  }
  if (config === undefined || command === undefined) return undefined;
  const text = run(config).toString().trimEnd();
  if (/^\S.* customers\.tdc -o customers\.csv$/.test(command)) return text;
  const counts = COUNTS.exec(command);
  if (!counts) return undefined;
  const tally = new Map();
  for (const line of text.split("\n").slice(1)) {
    const cell = line.split(",")[Number(counts[1]) - 1];
    tally.set(cell, (tally.get(cell) ?? 0) + 1);
  }
  return [...tally]
    .sort(([a], [b]) => (a < b ? -1 : 1))
    .map(([cell, n]) => `${String(n).padStart(4)} ${cell}`)
    .join("\n");
}

function checkOutput(page, block, command, config) {
  const claimed = block.lines.join("\n").replace(/\n…$/, "");
  const actual = outputOf(claimed, command, config);
  if (actual === undefined) {
    page.wrong(
      block.line,
      block.lines[0] ?? "",
      "an output this script can read",
    );
    return;
  }
  page.found.output++;
  const cut = block.lines.at(-1) === "…";
  const verdict = matches(claimed, actual);
  if (verdict.ok && verdict.abridged === cut) return;
  const want = claimed.split("\n");
  const got = actual.split("\n");
  const at = want.findIndex(
    (line, i) => line.trimEnd() !== (got[i] ?? "").trimEnd(),
  );
  if (at < 0)
    page.wrong(block.line, `${want.length} lines`, `${got.length} lines`);
  else
    page.wrong(block.line + at, want[at], got[at] ?? "(nothing)", [
      want[at],
      got[at] ?? "",
    ]);
}

// ---------------------------------------------------------------- the pages

function checkPage(file, update) {
  const lines = readFileSync(file, "utf8").split("\n");
  const before = updated;
  const page = {
    readme: !/\.mdx$/.test(file),
    found: { quick: 0, rows: 0, output: 0 },
    wrong(line, written, actual, fix) {
      const at = lines[line - 1];
      if (update && fix && at.includes(fix[0])) {
        lines[line - 1] = at.replace(fix[0], () => fix[1]);
        updated++;
      } else
        problems.push({ file: relative(REPO, file), line, written, actual });
    },
  };
  let onPage; // the last whole config shown in a block of its own
  let command;
  for (const block of fences(lines.join("\n"))) {
    const body = block.lines.join("\n");
    if (block.lang === "xml" && /^\s*<tdc>[\s\S]*<\/tdc>\s*$/.test(body))
      onPage = body;
    if (block.lang === "bash") command = body.trim();
    if (block.lang === "" && page.readme)
      checkOutput(page, block, command, onPage);
    if (!LANGUAGES.has(block.lang)) {
      // A label such as `js` or `cs` would take a whole block of values out of the check.
      const at = block.lines.findIndex((line) => CALL.test(line));
      if (at >= 0 && block.lang !== "bash") {
        page.wrong(
          block.line + at,
          `a Quick API call in a \`${block.lang}\` block`,
          `one of the labels this script reads: ${[...LANGUAGES].join(", ")}`,
        );
      }
      continue;
    }

    // A config written inside the code is set aside, so what is left reads as statements.
    const inline = /<tdc>[\s\S]*<\/tdc>/
      .exec(body)?.[0]
      .replaceAll("\\${{", "${{");
    if (inline !== undefined) {
      const from = block.lines.findIndex((line) => line.includes("<tdc>"));
      const to = block.lines.findIndex((line) => line.includes("</tdc>"));
      for (let i = from; i <= to; i++) block.lines[i] = "";
      // The quotes around it open on one line and close on another; drop both ends.
      const strip = (line) => line.replace(/(?:r#"|"""|`)$/, "CONFIG");
      if (from > 0) block.lines[from - 1] = strip(block.lines[from - 1]);
      const tail = body
        .split("\n")
        [to].replace(/^[\s\S]*<\/tdc>(?:`|"#|""")?/, "");
      block.lines[to] = tail;
      if (/^\s*"""/.test(block.lines[to + 1] ?? "")) {
        block.lines[to + 1] = block.lines[to + 1].replace('"""', "");
      }
    }
    const all = statements(block);
    const code = all.map((statement) => statement.code).join("\n");
    const rows = CONSTRUCTOR.test(code);
    if (rows) checkRows(page, block, all, inline, onPage);
    // In a block that builds a config, `tdc` is often the name of that config.
    if (
      (rows
        ? /\bQuick(?:\.|::)|\btdc\.seed\(/
        : /\bQuick(?:\.|::)|\btdc\./
      ).test(code)
    ) {
      checkQuick(page, block, all);
    }
  }
  if (page.readme) {
    for (const [kind, count] of Object.entries(page.found)) {
      if (count > 0) continue;
      page.wrong(
        1,
        `(no ${kind} value found)`,
        "at least one, as every README here has",
      );
    }
  }
  if (updated > before) writeFileSync(file, lines.join("\n"));
  return page.found;
}

const update = process.argv.includes("--update");
const named = process.argv.slice(2).filter((arg) => !arg.startsWith("--"));
const files =
  named.length > 0
    ? named.map((file) => resolve(file))
    : [
        ...READMES,
        ...DOC_ROOTS.flatMap(docFiles).filter((file) => !HISTORY.test(file)),
      ];

const total = { quick: 0, rows: 0, output: 0 };
for (const file of files) {
  const found = checkPage(file, update);
  for (const kind of Object.keys(total)) total[kind] += found[kind];
}

for (const { file, line, written, actual } of problems) {
  console.error(
    `${file}:${line}\n  written: ${written}\n  true:    ${actual}\n`,
  );
}
const summary =
  `${total.quick} Quick API values, ${total.rows} row values and ${total.output} outputs ` +
  `read in ${files.length} files`;
if (problems.length > 0) {
  console.error(
    `check-readme-values: ${problems.length} wrong or unreadable; ${summary}.`,
  );
  process.exit(1);
}
console.log(
  `✓ ${summary}${updated > 0 ? `, ${updated} rewritten` : ", all true"}.`,
);
