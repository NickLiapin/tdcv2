"""The command line: what it accepts, what it writes, and what it exits with.

The exit code is part of the contract — a CI job branches on it — so every case asserts one. The
registry tests run against a zip on disk served over ``file://`` rather than the real one: a test
that needs the network is a test that fails on a train.
"""

from __future__ import annotations

import hashlib
import io
import json
import os
import zipfile
from pathlib import Path

import pytest

from tdcv2.cli import init as init_cmd
from tdcv2.cli import pack as pack_cmd
from tdcv2.cli.args import UsageError, parse
from tdcv2.cli.main import main

CONFIG = """<tdc>
  <env count="3" seed="cli" local="en">
    <sequence name="Id"><gen type="increment" value="1"/></sequence>
    <sequence name="Name"><gen type="template" value="person.male.firstName"/></sequence>
  </env>
  <block>
    <line><data>${{Id}},${{Name}}</data></line>
  </block>
</tdc>
"""


@pytest.fixture
def config(tmp_path: Path) -> Path:
    path = tmp_path / "run.tdc"
    path.write_text(CONFIG, encoding="utf-8")
    return path


class TestArgs:
    def test_a_bare_file_is_the_input(self) -> None:
        assert parse(["users.tdc"]).input == "users.tdc"

    @pytest.mark.parametrize(
        "argv",
        [
            ["--engine", "2", "x.tdc"],
            ["--engine=2", "x.tdc"],
            ["x.tdc", "--engine", "2"],
            ["--stream", "x.tdc"],
        ],
    )
    def test_engine_two_has_four_spellings(self, argv: list[str]) -> None:
        # `--engine=2` and `--stream` are what the TypeScript CLI accepts; a config or a script
        # written against it has to keep working here.
        assert parse(argv).engine == 2

    def test_data_path_accumulates(self) -> None:
        options = parse(["--data-path", "a", "--data-path=b", "x.tdc"])
        assert options.data_paths == ["a", "b"]

    @pytest.mark.parametrize(
        ("argv", "message"),
        [
            (["--nope", "x.tdc"], "unknown option: --nope"),
            (["--engine", "9", "x.tdc"], 'invalid --engine "9"'),
            (["--mode", "sideways", "x.tdc"], 'invalid --mode "sideways"'),
            (["--count", "-3", "x.tdc"], "non-negative"),
            (["--count", "many", "x.tdc"], "non-negative"),
            (["--jobs", "0", "x.tdc"], "positive"),
            (["--seed"], "missing value for --seed"),
            (["--seed="], "missing value for --seed"),
            (["a.tdc", "b.tdc"], "unexpected positional argument: b.tdc"),
        ],
    )
    def test_refuses_what_it_cannot_obey(self, argv: list[str], message: str) -> None:
        with pytest.raises(UsageError, match=message.replace("(", r"\(")):
            parse(argv)


class TestGenerate:
    def test_writes_to_stdout(self, config: Path, capsys) -> None:
        assert main([str(config)]) == 0
        assert capsys.readouterr().out.splitlines() == ["1,Michael", "2,Daniel", "3,Marvin"]

    def test_writes_to_a_file(self, config: Path, tmp_path: Path, capsys) -> None:
        target = tmp_path / "out.csv"
        assert main([str(config), "-o", str(target)]) == 0
        assert target.read_text().splitlines() == ["1,Michael", "2,Daniel", "3,Marvin"]
        assert capsys.readouterr().out == ""

    def test_count_overrides_the_config(self, config: Path, capsys) -> None:
        assert main([str(config), "--count", "1"]) == 0
        assert capsys.readouterr().out.strip() == "1,Michael"

    def test_seed_changes_the_data_and_nothing_else(self, config: Path, capsys) -> None:
        main([str(config), "--seed", "other"])
        first = capsys.readouterr().out
        main([str(config), "--seed", "other"])
        assert capsys.readouterr().out == first
        main([str(config)])
        assert capsys.readouterr().out != first

    def test_a_missing_file_is_an_error_not_a_crash(self, tmp_path: Path, capsys) -> None:
        assert main([str(tmp_path / "nope.tdc")]) == 1
        assert "tdcv2:" in capsys.readouterr().err

    def test_an_invalid_config_reports_its_code(self, tmp_path: Path, capsys) -> None:
        bad = tmp_path / "bad.tdc"
        bad.write_text(CONFIG.replace("person.male.firstName", "nosuch.path.at.all"))
        assert main([str(bad)]) == 1
        assert "TDC071" in capsys.readouterr().err

    def test_no_input_is_a_usage_error(self, capsys) -> None:
        assert main([]) == 2
        assert "input file is required" in capsys.readouterr().err

    def test_help_and_version_succeed(self, capsys) -> None:
        assert main(["--help"]) == 0
        assert "The Data Constructor" in capsys.readouterr().out
        assert main(["--version"]) == 0
        assert "tdcv2 " in capsys.readouterr().out

    def test_version_is_the_installed_one(self, capsys) -> None:
        # Read rather than repeated. A hand-written constant agrees with itself and
        # with nothing else: bumping pyproject.toml for a release used to leave this
        # command reporting the old number, with nothing to catch it.
        from importlib.metadata import version

        assert main(["--version"]) == 0
        assert capsys.readouterr().out.strip() == f"tdcv2 {version('tdcv2')}"


class TestCheck:
    def test_a_valid_config_says_so_on_stderr(self, config: Path, capsys) -> None:
        assert main(["check", str(config)]) == 0
        captured = capsys.readouterr()
        assert "is valid" in captured.err
        # Nothing on stdout: `check` is for a hook, and a hook's stdout is noise.
        assert captured.out == ""

    def test_an_invalid_config_is_reported(self, tmp_path: Path, capsys) -> None:
        bad = tmp_path / "bad.tdc"
        bad.write_text(CONFIG.replace("person.male.firstName", "nosuch.path.at.all"))
        assert main(["check", str(bad)]) == 1
        assert "TDC071" in capsys.readouterr().err

    def test_needs_exactly_one_file(self, capsys) -> None:
        assert main(["check"]) == 2


class TestInit:
    def test_writes_a_project_config(self, tmp_path: Path, capsys) -> None:
        assert init_cmd.run_init(["--yes"], tmp_path) == 0
        written = json.loads((tmp_path / "tdcv2.config.json").read_text())
        # The store is stored RELATIVE, so the file survives being checked into git.
        assert written == {"packStore": "./tdcv2-packs", "locale": "en"}
        assert (tmp_path / "tdcv2-packs").is_dir()

    def test_locale_flag_is_honoured(self, tmp_path: Path) -> None:
        assert init_cmd.run_init(["--yes", "--locale", "ru"], tmp_path) == 0
        assert json.loads((tmp_path / "tdcv2.config.json").read_text())["locale"] == "ru"

    def test_refuses_to_clobber(self, tmp_path: Path, capsys) -> None:
        init_cmd.run_init(["--yes"], tmp_path)
        assert init_cmd.run_init(["--yes"], tmp_path) == 2
        assert "already exists" in capsys.readouterr().err

    def test_force_overwrites(self, tmp_path: Path) -> None:
        init_cmd.run_init(["--yes"], tmp_path)
        assert init_cmd.run_init(["--yes", "--force", "--locale", "de"], tmp_path) == 0
        assert json.loads((tmp_path / "tdcv2.config.json").read_text())["locale"] == "de"

    def test_unknown_flag_is_a_usage_error(self, tmp_path: Path, capsys) -> None:
        assert init_cmd.run_init(["--sideways"], tmp_path) == 2
        assert "unknown option for init" in capsys.readouterr().err


def build_registry(root: Path) -> str:
    """A registry on disk, served over ``file://``. Same shape as the real one."""
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        archive.writestr("demo/packs/demo/person/lastName.txt", "Ivanov\nPetrov\n")
    data = buffer.getvalue()

    (root / "bundles").mkdir(parents=True, exist_ok=True)
    (root / "bundles" / "demo.zip").write_bytes(data)
    (root / "index.json").write_text(
        json.dumps(
            {
                "schemaVersion": 1,
                "bundles": [
                    {
                        "id": "demo",
                        "name": "Demo pack",
                        "description": "two surnames",
                        "file": "bundles/demo.zip",
                        "bytes": len(data),
                        "sha256": hashlib.sha256(data).hexdigest(),
                        "locale": "demo",
                    }
                ],
            }
        )
    )
    return root.as_uri()


class TestPack:
    def test_without_a_config_it_says_to_run_init(self, tmp_path: Path, capsys) -> None:
        assert pack_cmd.run_pack(["list"], tmp_path) == 2
        assert "run `tdcv2 init` first" in capsys.readouterr().err

    def test_the_whole_lifecycle(self, tmp_path: Path, capsys) -> None:
        project = tmp_path / "project"
        project.mkdir()
        url = build_registry(tmp_path / "registry")
        init_cmd.run_init(["--yes"], project)
        capsys.readouterr()

        assert pack_cmd.run_pack(["list", f"--registry={url}"], project) == 0
        assert "demo" in capsys.readouterr().out

        assert pack_cmd.run_pack(["add", "demo", f"--registry={url}"], project) == 0
        capsys.readouterr()
        registered = json.loads((project / "tdcv2.config.json").read_text())
        # One entry, and it names the store itself: the bundle unpacked at its address path
        # inside it, so there is no per-bundle root to register.
        assert registered["dataPaths"] == ["./tdcv2-packs"]
        assert (project / "tdcv2-packs" / "demo" / "person" / "lastName.txt").is_file()

        assert pack_cmd.run_pack(["list", f"--registry={url}"], project) == 0
        assert "installed" in capsys.readouterr().out

        assert pack_cmd.run_pack(["remove", "demo"], project) == 0
        capsys.readouterr()
        assert json.loads((project / "tdcv2.config.json").read_text())["dataPaths"] == []
        assert not (project / "tdcv2-packs" / "demo").exists()

    def test_an_installed_pack_is_usable(self, tmp_path: Path, capsys) -> None:
        project = tmp_path / "project"
        project.mkdir()
        url = build_registry(tmp_path / "registry")
        init_cmd.run_init(["--yes"], project)
        pack_cmd.run_pack(["add", "demo", f"--registry={url}"], project)
        capsys.readouterr()

        config = project / "use.tdc"
        config.write_text(
            '<tdc><env count="2" seed="s" local="en">'
            '<sequence name="L"><gen type="template" value="demo.person.lastName"/></sequence>'
            "</env><block><line><data>${{L}}</data></line></block></tdc>"
        )
        assert main([str(config)]) == 0
        for line in capsys.readouterr().out.splitlines():
            assert line in ("Ivanov", "Petrov")

    def test_an_unknown_bundle_lists_what_there_is(self, tmp_path: Path, capsys) -> None:
        project = tmp_path / "project"
        project.mkdir()
        url = build_registry(tmp_path / "registry")
        init_cmd.run_init(["--yes"], project)
        capsys.readouterr()

        assert pack_cmd.run_pack(["add", "nosuch", f"--registry={url}"], project) == 2
        assert "Available: demo" in capsys.readouterr().err

    def test_a_tampered_archive_is_refused(self, tmp_path: Path, capsys) -> None:
        project = tmp_path / "project"
        project.mkdir()
        registry = tmp_path / "registry"
        url = build_registry(registry)
        # The bytes change, the published digest does not. Data quietly altered on the way would
        # produce a dataset nobody could tell was wrong, so it must not install.
        (registry / "bundles" / "demo.zip").write_bytes(b"not a zip at all")
        init_cmd.run_init(["--yes"], project)
        capsys.readouterr()

        assert pack_cmd.run_pack(["add", "demo", f"--registry={url}"], project) == 2
        assert "bytes" in capsys.readouterr().err
        assert not (project / "tdcv2-packs" / "demo").exists()

    def test_removing_something_absent_is_a_clean_no_op(self, tmp_path: Path, capsys) -> None:
        project = tmp_path / "project"
        project.mkdir()
        init_cmd.run_init(["--yes"], project)
        capsys.readouterr()

        # Exit 0, not 1: `remove` is asked for to reach a state, and that state already holds.
        assert pack_cmd.run_pack(["remove", "demo"], project) == 0
        assert "nothing to remove" in capsys.readouterr().err

    def test_an_unknown_subcommand_is_a_usage_error(self, tmp_path: Path, capsys) -> None:
        project = tmp_path / "project"
        project.mkdir()
        init_cmd.run_init(["--yes"], project)
        capsys.readouterr()

        assert pack_cmd.run_pack(["frobnicate"], project) == 2
        assert "unknown pack command" in capsys.readouterr().err


def test_a_reader_closing_the_pipe_ends_the_run_quietly(tmp_path: Path) -> None:
    """``tdcv2 big.tdc | head`` is how a reader peeks at a config's output.

    ``head`` closes the pipe after its lines and the next write fails with EPIPE — the ordinary
    end of the run, as it is for ``cat`` and ``seq``, and how Rust, Java and C# already ended.
    This printed "tdcv2: [Errno 32] Broken pipe" and exited 1. Only a real pipe reaches it.
    """
    import subprocess
    import sys

    config = tmp_path / "c.tdc"
    config.write_text(
        '<tdc><env count="200000" seed="pipe">'
        '<sequence name="Id"><gen type="increment" value="1"/></sequence>'
        "</env><block><line><data>${{Id}} padding to make each row longer than one byte</data>"
        "</line></block></tdc>"
    )
    code = tmp_path / "code"
    run = subprocess.run(
        [
            "sh",
            "-c",
            f"{{ '{sys.executable}' -c 'from tdcv2.cli.main import cli; cli()' '{config}'; "
            f"echo $? > '{code}'; }} | head -2 > /dev/null",
        ],
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.PIPE,
        text=True,
        check=False,
    )
    assert run.stderr == ""
    assert code.read_text().strip() == "0"


@pytest.mark.skipif(os.name != "posix" or os.geteuid() == 0, reason="permissions do not hold here")
def test_format_says_in_one_line_that_it_cannot_write(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    folder = tmp_path / "closed"
    folder.mkdir()
    path = folder / "a.tdc"
    path.write_text("<tdc><env count='1'></env><block></block></tdc>", encoding="utf-8")
    path.chmod(0o444)
    folder.chmod(0o555)
    try:
        code = main(["format", "-w", str(path)])
    finally:
        folder.chmod(0o755)
    assert code == 1
    said = capsys.readouterr().err
    assert said.startswith(f"tdcv2: format: cannot write {path}: ")
    assert said.count("\n") == 1
