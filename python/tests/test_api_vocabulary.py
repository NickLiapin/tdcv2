"""The object a finished run hands back answers to the SAME names in all five implementations.

There was no guard on this surface and it drifted: Python had no ``to_string``, Java no
``toArray``, C# neither ``GetAt`` nor ``Iterate``, Rust neither ``to_array`` nor ``get_at``.
Each was reasonable in its own language and wrong for a reader crossing between them — which
is the only way this library is ever read, because it exists to be used beside the generator.

The fixture is the vocabulary; this test asks Python to answer to it.
"""

from __future__ import annotations

import json
import re
from pathlib import Path

import pytest

from tdcv2 import TDC

FIXTURE = Path(__file__).resolve().parents[2] / "fixtures" / "cross-language" / "api.json"
DOC = json.loads(FIXTURE.read_text(encoding="utf-8"))
MEMBERS = DOC["members"]


@pytest.mark.parametrize("member", MEMBERS, ids=[m["python"] for m in MEMBERS])
def test_the_shared_name_exists(member: dict) -> None:
    tdc = TDC(config_string=DOC["config"])
    name = member["python"]
    assert hasattr(tdc, name), f"{name} — {member['concept']}"
    # A property is as good as a method here: the vocabulary is about the NAME a reader
    # reaches for, and `count` is Pythonic as a property while `to_array` is not.
    on_class = getattr(type(tdc), name, None)
    assert callable(getattr(tdc, name)) or isinstance(on_class, property)


def test_the_vocabulary_is_not_empty() -> None:
    """A fixture that says nothing would let every name above pass by saying nothing."""
    assert len(MEMBERS) > 5


RULE = DOC["everyReaderKeepsEachAssert"]

#: Each reader, read to the end -- an iterator that is never drained checks nothing.
READERS = {
    "the whole run as text": lambda tdc, index: tdc.to_string(),
    "every record, materialised": lambda tdc, index: tdc.to_array(),
    "every record, one at a time": lambda tdc, index: list(tdc.iterate()),
    "one record by position": lambda tdc, index: tdc.get_at(index),
    "the run as columns rather than rows": lambda tdc, index: tdc.to_columns(),
}


@pytest.mark.parametrize("reader", RULE["readers"], ids=[r["concept"] for r in RULE["readers"]])
def test_a_failing_each_assertion_stops_every_reader(reader: dict) -> None:
    read = READERS[reader["concept"]]
    tdc = TDC(config_string=RULE["config"])
    with pytest.raises(Exception, match=re.escape(RULE["message"])):
        read(tdc, reader.get("index", 0))


EVERY = DOC["everyColumnReachesEveryReader"]


@pytest.mark.parametrize("config", EVERY["configs"], ids=["streamed", "in memory"])
def test_every_column_reaches_every_reader(config: str) -> None:
    tdc = TDC(config_string=config)
    assert {name: list(cells) for name, cells in tdc.to_columns().items()} == EVERY["columns"]
    assert [row.to_dict() for row in tdc.to_array()] == EVERY["rows"]
    assert [row.to_dict() for row in tdc.iterate()] == EVERY["rows"]
    assert [tdc.get_at(i).to_dict() for i in range(tdc.count)] == EVERY["rows"]


def test_a_column_is_numbers_by_one_rule_in_every_language() -> None:
    rule = DOC["whatAColumnCountsAsANumber"]
    columns = TDC(config_string=rule["config"]).to_columns()
    assert {name: list(cells) for name, cells in columns.items()} == rule["columns"]


@pytest.mark.parametrize("at", [0, 1], ids=["streamed", "in memory"])
@pytest.mark.parametrize("rule", ["aNestedRowLosesNothing", "aCellWithoutAValueIsLeftOut"])
def test_a_row_read_as_an_object(rule: str, at: int) -> None:
    rows = TDC(config_string=DOC[rule]["configs"][at]).to_array()
    assert [row.nested() for row in rows] == DOC[rule]["rows"]


def test_an_exception_names_the_first_error() -> None:
    rule = DOC["anExceptionNamesTheFirstError"]
    with pytest.raises(Exception, match=re.escape(rule["message"])) as raised:
        TDC(config_string=rule["config"]).to_string()
    assert rule["notInTheMessage"] not in str(raised.value)


@pytest.mark.parametrize("engine", [1, 2, 3])
@pytest.mark.parametrize("run", DOC["columnsComeInTheOrderOfDeclaration"]["runs"])
def test_columns_come_in_the_order_of_declaration(run: dict, engine: int) -> None:
    if engine not in run["engines"]:
        pytest.skip("this engine refuses the config")
    assert list(TDC(config_string=run["config"], engine=engine).to_columns()) == run["columns"]


def test_the_project_is_the_one_of_base_dir(tmp_path: Path) -> None:
    rule = DOC["theProjectIsTheOneOfBaseDir"]
    for name, text in {**rule["files"], rule["configFile"]: rule["config"]}.items():
        (tmp_path / name).parent.mkdir(parents=True, exist_ok=True)
        (tmp_path / name).write_text(text, encoding="utf-8")
    base_dir = tmp_path / rule["baseDir"]
    assert str(TDC(config_string=rule["config"], base_dir=base_dir)) == rule["expected"]
    assert str(TDC(tmp_path / rule["configFile"], base_dir=base_dir)) == rule["expected"]


BAD = DOC["aBadOptionIsRefusedByName"]


@pytest.mark.parametrize(
    ("option", "value", "message"),
    [(case["option"], case["value"], case["message"]) for case in BAD["refused"]]
    + [
        ("count", 1.5, 'invalid count "1.5" — expected a non-negative integer'),
        ("count", "3", 'invalid count "3" — expected a non-negative integer'),
        ("count", True, 'invalid count "True" — expected a non-negative integer'),
        ("now", float("nan"), 'invalid now "nan" — expected milliseconds since the epoch'),
    ],
)
def test_a_bad_option_is_refused_by_name(option: str, value: object, message: str) -> None:
    with pytest.raises(ValueError, match=re.escape(message)):
        TDC(config_string=BAD["config"], **{option: value})


def test_a_whole_number_is_a_seed_as_its_text_is() -> None:
    config = BAD["config"].replace('type="text" value="a"', 'type="number" value="1..999"')
    assert str(TDC(config_string=config, seed=5)) == str(TDC(config_string=config, seed="5"))
