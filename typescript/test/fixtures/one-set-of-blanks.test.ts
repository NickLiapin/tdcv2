import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

/**
 * A space is what JavaScript's `trim` and `\s` take for one, in all five.
 *
 * Every language has a `trim` of its own, and no two agree: Python cuts U+001F and U+0085, .NET and
 * Rust cut U+0085, Java cuts every control character, and only Java's `strip` leaves the no-break
 * space. None of the four cuts U+FEFF. Each port therefore has one function that does it as here,
 * and a call to the built-in one prints other data than the other four — on a file nobody tested.
 */

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');

interface Port {
  readonly folder: string;
  readonly extension: string;
  /** What to write instead. */
  readonly ours: string;
  readonly builtIn: RegExp;
  /** Files that read a terminal, the system or curl, and the one that defines the set. */
  readonly except: readonly string[];
}

const PORTS: readonly Port[] = [
  {
    folder: 'python/src/tdcv2',
    extension: '.py',
    ours: 'lib.text: trim, pattern',
    builtIn: /\.strip\(\)|\bstr\.strip\b|\.isspace\(|\.split\(\)|\bre\.\w+\(\s*f?r"+[^"]*\\s/,
    except: ['lib/text.py', 'cli/pack.py'],
  },
  {
    folder: 'java/src/main/java/io/github/nickliapin/tdc',
    extension: '.java',
    ours: 'format.Whitespace: trim, CLASS',
    builtIn:
      /\.trim\(\)|\.strip\(\)|\.isBlank\(\)|Character\.isWhitespace|^(?!\s*\/\/).*"[^"]*\\\\s/,
    except: ['format/Whitespace.java', 'cli/Pack.java', 'cli/PackPicker.java'],
  },
  {
    folder: 'csharp/Tdcv2',
    extension: '.cs',
    ours: 'Trimmed(), Whitespace.IsBlank, Whitespace.Pattern',
    builtIn: /\.Trim\(\)|IsNullOrWhiteSpace|char\.IsWhiteSpace\(|\b(?:new|Regex)\w*\(@"[^"]*\\s/,
    except: ['Format/Whitespace.cs'],
  },
  {
    folder: 'rust/src',
    extension: '.rs',
    ours: 'format::whitespace: Trimmed, trim, is_space',
    builtIn: /\.trim\(\)|\bstr::trim\b|\.split_whitespace\(\)|^(?!\s*\/\/).*is_whitespace/,
    except: [
      'format/whitespace.rs',
      'parser/lexer.rs',
      'cli/pack.rs',
      'cli/pack_picker.rs',
      'generators/http.rs',
      'tdc.rs',
    ],
  },
];

function sources(folder: string, extension: string): string[] {
  return readdirSync(folder, { withFileTypes: true }).flatMap((entry) => {
    const path = join(folder, entry.name);
    if (entry.isDirectory()) {
      return /^(?:generated|obj|bin|packs_data)$/.test(entry.name) ? [] : sources(path, extension);
    }
    return entry.name.endsWith(extension) ? [path] : [];
  });
}

describe('one set of blanks in all five', () => {
  it.each(PORTS)('$folder cuts them with its own function', (port) => {
    const folder = join(ROOT, port.folder);
    const files = sources(folder, port.extension);
    expect(files.length).toBeGreaterThan(50);

    const found = files.flatMap((file) => {
      const name = relative(folder, file).replaceAll('\\', '/');
      if (port.except.includes(name)) return [];
      return readFileSync(file, 'utf8')
        .split('\n')
        .flatMap((line, i) =>
          port.builtIn.test(line) ? [`${name}:${String(i + 1)}: ${line.trim()}`] : [],
        );
    });
    expect(found, `write ${port.ours}`).toEqual([]);
  });
});
