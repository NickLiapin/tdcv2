#!/usr/bin/env node
/**
 * Install all five from the PUBLIC registries and run the same config in each.
 *
 * ── Why this file exists, next to `verify-artefacts.mjs` ─────────────────────
 *
 * Its sibling proves what `git archive HEAD` builds: it packs, installs and runs
 * the artefacts, and it is the gate before a tag. This one asks the other half of
 * the question — **what the registries actually serve** — and it can only be asked
 * after publishing, because until then there is nothing there to install.
 *
 * The two are not the same question. Between them sit the publish workflow, five
 * uploads, and whatever each registry does to a package on the way in. Until this
 * file, nothing in the repository ever downloaded a published TDC and ran it: the
 * gap between "it builds here" and "it works for a stranger" was closed by hope.
 *
 * ── What it runs ─────────────────────────────────────────────────────────────
 *
 * The config is the one the installation page hands a newcomer, copied verbatim,
 * and the commands are the ones that page names. Three rows from one seed — small
 * enough to read, and enough to prove the whole path: the parser, the generators,
 * the interpolation, the starter packs being present at all.
 *
 * The verdict that matters is not that five commands exited 0. It is that all five
 * printed the SAME BYTES. One seed and one engine produce one output whatever
 * language read the config, and five packages built five ways and delivered by five
 * registries either still agree or the release is not what it claims to be.
 *
 * Each package is then added to a new project as a LIBRARY, the other thing that page
 * offers, and asked for one surname from the seed `demo`. A command that runs says nothing
 * about the import: they are two packages on NuGet and two jars on Maven Central.
 *
 * `--version` is checked too, because 0.1.4 shipped a Java and a C# that answered
 * `0.1.0` — built correctly, labelled wrongly, and nothing looked.
 *
 * ── It cleans up after itself ────────────────────────────────────────────────
 *
 * Everything lands in one temporary directory — the npm project, the virtualenv,
 * the jar, `--tool-path` for the dotnet tool, `--root` for the cargo install — and
 * that directory is removed on the way out, whatever the verdict. Nothing is
 * installed globally and nothing is left behind. `--keep` holds on to it when a
 * failure needs reading.
 *
 * Cargo's download cache under `~/.cargo` is shared and is left alone; it is a
 * cache, not something this script created.
 *
 *   node scripts/verify-published.mjs             # the version in this working tree
 *   node scripts/verify-published.mjs 0.3.1       # a particular one
 *   node scripts/verify-published.mjs --only npm,pypi
 *   node scripts/verify-published.mjs --keep      # leave the directory to read
 */

import { createHash } from "node:crypto";
import {
  cpSync,
  mkdtempSync,
  mkdirSync,
  readFileSync,
  realpathSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

import { attempt, firstSteps, run, venv, WINDOWS } from "./install-probe.mjs";

const ROOT = join(dirname(fileURLToPath(import.meta.url)), "..");

/** The config `getting-started/installation` hands a newcomer, verbatim. */
const DEMO = `<tdc>
    <env count="3" seed="demo">
        <sequence name="Name">
            <gen type="text" value="Alice,Bob,Carol,David,Emma"/>
        </sequence>
        <sequence name="Age">
            <gen type="number" value="18..65"/>
        </sequence>
    </env>

    <block>
        <line>
            <data>\${{Name}}, age \${{Age}}</data>
        </line>
    </block>
</tdc>
`;

const args = process.argv.slice(2);
const keep = args.includes("--keep");
const onlyArg = args[args.indexOf("--only") + 1];
const only = args.includes("--only") ? new Set(onlyArg.split(",")) : null;
const version =
  args.find((a) => /^\d+\.\d+\.\d+/.test(a)) ??
  /"version":\s*"([^"]+)"/.exec(
    readFileSync(join(ROOT, "typescript/package.json"), "utf8"),
  )[1];

/** Write one file of a small project, with its folders. */
function put(dir, name, text) {
  mkdirSync(dirname(join(dir, name)), { recursive: true });
  writeFileSync(join(dir, name), text);
}

/**
 * One per registry: `install` answers with the command that runs a config, and `library`
 * with what a new project prints after adding the package as a dependency.
 *
 * Every install is confined to `dir`. `cargo install --root` and `dotnet tool
 * install --tool-path` are what keep those two out of the user's home, and they
 * are the reason this can be run on a laptop without leaving anything behind.
 */
const REGISTRIES = [
  {
    id: "npm",
    label: "npm",
    how: `npm i tdcv2@${version}`,
    async install(dir) {
      put(dir, "package.json", '{"name":"smoke","private":true}\n');
      await run("npm", ["i", "--no-audit", "--no-fund", `tdcv2@${version}`], dir);
      return ["npx", ["tdcv2"]];
    },
    async library(dir) {
      put(dir, "package.json", '{"name":"smoke","private":true}\n');
      put(
        dir,
        "smoke.mjs",
        'import { tdc } from "tdcv2";\nconsole.log(tdc.seed("demo").person.lastName());\n',
      );
      await run("npm", ["i", "--no-audit", "--no-fund", `tdcv2@${version}`], dir);
      return run("node", ["smoke.mjs"], dir);
    },
  },
  {
    id: "pypi",
    label: "PyPI",
    how: `pip install tdcv2==${version}`,
    async install(dir) {
      const { bin, python } = await venv(dir);
      await run(python, ["-m", "pip", "install", "-q", `tdcv2==${version}`]);
      return [join(bin, "tdcv2"), []];
    },
    async library(dir) {
      const { python } = await venv(dir);
      await run(python, ["-m", "pip", "install", "-q", `tdcv2==${version}`]);
      return run(python, [
        "-c",
        "from tdcv2 import tdc; print(tdc.seed('demo').person.lastName())",
      ]);
    },
  },
  {
    id: "maven",
    label: "Maven Central",
    how: `tdcv2-${version}-cli.jar from repo1`,
    async install(dir) {
      mkdirSync(dir, { recursive: true });
      const jar = join(dir, "tdcv2-cli.jar");
      const url = `https://repo1.maven.org/maven2/io/github/nickliapin/tdcv2/${version}/tdcv2-${version}-cli.jar`;
      await run("curl", ["-sSfL", "--max-time", "180", "-o", jar, url]);
      return ["java", ["-jar", jar]];
    },
    async library(dir) {
      put(dir, "settings.gradle.kts", 'rootProject.name = "smoke"\n');
      put(
        dir,
        "build.gradle.kts",
        `plugins { application }
repositories { mavenCentral() }
dependencies { implementation("io.github.nickliapin:tdcv2:${version}") }
application { mainClass.set("Smoke") }
`,
      );
      put(
        dir,
        "src/main/java/Smoke.java",
        `import io.github.nickliapin.tdc.quick.Quick;

public class Smoke {
  public static void main(String[] args) {
    System.out.println(Quick.seeded("demo").get("person.lastName"));
  }
}
`,
      );
      for (const f of ["gradle", "gradlew", "gradlew.bat"]) {
        cpSync(join(ROOT, "java", f), join(dir, f), { recursive: true });
      }
      const gradlew = WINDOWS ? ".\\gradlew" : "./gradlew";
      return run(gradlew, ["run", "-q", "--console=plain"], dir);
    },
  },
  {
    id: "nuget",
    label: "NuGet",
    how: `dotnet tool install Tdcv2.Cli --version ${version}`,
    async install(dir) {
      const where = ["--tool-path", dir, "Tdcv2.Cli", "--version", version];
      await run("dotnet", ["tool", "install", ...where]);
      return [join(dir, "tdcv2"), []];
    },
    async library(dir) {
      put(
        dir,
        "smoke.csproj",
        `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net6.0</TargetFramework>
    <RollForward>LatestMajor</RollForward>
  </PropertyGroup>
</Project>
`,
      );
      put(
        dir,
        "Smoke.cs",
        `using Tdcv2.Quick;

dynamic tdc = Quick.Tdc;
System.Console.WriteLine(tdc.seed("demo").person.lastName());
`,
      );
      await run("dotnet", ["add", "package", "Tdcv2", "--version", version], dir);
      return run("dotnet", ["run"], dir);
    },
  },
  {
    id: "crates",
    label: "crates.io",
    // Builds from source, so this is the slow one.
    how: `cargo install tdcv2 --version ${version}`,
    async install(dir) {
      await run("cargo", ["install", "tdcv2", "--version", version, "--root", dir, "--quiet"]);
      return [join(dir, "bin", "tdcv2"), []];
    },
    async library(dir) {
      put(
        dir,
        "Cargo.toml",
        `[package]
name = "smoke"
version = "0.0.0"
edition = "2021"

[dependencies]
tdcv2 = "=${version}"

[workspace]
`,
      );
      put(
        dir,
        "src/main.rs",
        `use tdcv2::quick::Quick;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    println!("{}", Quick::seeded("demo").get("person.lastName")?);
    Ok(())
}
`,
      );
      return run("cargo", ["run", "--quiet"], dir);
    },
  },
];

const sha = (text) => createHash("sha256").update(text).digest("hex");
const short = (text) => text.split("\n")[0].trim().slice(0, 160);

// The real path: on macOS the temporary folder is behind a link, and `dotnet` handed one path
// while it finds the other loses the packages it restored.
const work = realpathSync(mkdtempSync(join(tmpdir(), "tdcv2-published-")));
writeFileSync(join(work, "demo.tdc"), DEMO);
/** Relative, so that a shell on the way (npx on Windows) has nothing in it to misread. */
const config = "../demo.tdc";

/** The command line out of one registry: what it printed, and what it calls itself. */
async function checkCommand(reg) {
  const cwd = join(work, reg.id);
  const [cmd, prefix] = await reg.install(cwd);
  const out = await run(cmd, [...prefix, config], cwd);
  // `npx` finds the command from a folder below the install as well.
  const steps = await firstSteps(cmd, prefix, join(cwd, "first-steps"), /^(\S+ é Ж 中\n){3}$/);
  const said = await attempt(cmd, [...prefix, "--version"], { cwd });
  const reported = short(said.output);
  return { out, digest: sha(out + steps), reported, saysVersion: reported.includes(version) };
}

const results = [];
const libraries = [];
try {
  console.log(`verifying what the registries serve for ${version}`);
  console.log(`  working in ${work}\n`);

  // Side by side: every check has a folder of its own.
  const wanted = REGISTRIES.filter((reg) => !only || only.has(reg.id));
  await Promise.all(
    wanted.flatMap((reg) => [
      checkCommand(reg).then(
        (r) => {
          console.log(`   ${reg.label}: ${reg.how} — runs, and calls itself ${r.reported}`);
          results.push({ id: reg.id, ok: true, ...r });
        },
        (e) => {
          console.log(`   ${reg.label}: ${reg.how} — FAILED\n${e.message}`);
          results.push({ id: reg.id, ok: false, why: `failed — ${short(e.message)}` });
        },
      ),
      reg.library(join(work, `${reg.id}-library`)).then(
        (out) => {
          const value = out.trim().split(/\r?\n/).at(-1);
          console.log(`   ${reg.label}: as a library — ${value}`);
          libraries.push({ id: reg.id, value });
        },
        (e) => {
          console.log(`   ${reg.label}: as a library — FAILED\n${e.message}`);
          libraries.push({ id: reg.id, value: null });
        },
      ),
    ]),
  );
} finally {
  if (keep) {
    console.log(`\n--keep: left ${work} in place`);
  } else {
    rmSync(work, { recursive: true, force: true, maxRetries: 3 });
    console.log(`\ncleaned up — ${work} removed, nothing installed outside it`);
  }
}

// ── the verdict ──────────────────────────────────────────────────────────────

const ran = results.filter((r) => r.ok);
const broken = results.filter((r) => !r.ok);
const digests = new Set(ran.map((r) => r.digest));
const mislabelled = ran.filter((r) => !r.saysVersion);

console.log("\n  registry        bytes              --version");
for (const r of results) {
  const line = r.ok
    ? `${r.digest.slice(0, 16)}   ${r.reported}${r.saysVersion ? "" : "   ← not " + version}`
    : r.why;
  console.log(`  ${r.id.padEnd(15)} ${line}`);
}

if (ran.length > 0) {
  console.log(
    digests.size === 1
      ? `\n  all ${String(ran.length)} printed the same bytes:\n` +
          ran[0].out
            .trimEnd()
            .split("\n")
            .map((l) => `      ${l}`)
            .join("\n")
      : `\n  ${String(digests.size)} DIFFERENT outputs — one seed must give one answer`,
  );
}

const values = new Set(libraries.map((l) => l.value));
const librariesAgree = values.size <= 1 && !values.has(null);
console.log(
  `\n  as a library: ${libraries.map((l) => `${l.id} ${l.value ?? "FAILED"}`).join(", ")}`,
);

const failed =
  broken.length > 0 || digests.size > 1 || mislabelled.length > 0 || !librariesAgree;
console.log(
  failed
    ? `\n${version} is NOT what the registries claim.`
    : `\n${version} installs and runs from every registry, and they agree.`,
);
process.exit(failed ? 1 : 0);
