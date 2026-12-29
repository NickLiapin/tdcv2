"""One pack folder, asked by address: which file answers, and what is wrong with the folder.

The packs this build ships are never scanned. A test holds each of them to its path, there are
thirty-three thousand, and a run asks for a handful, so an address is turned back into a path.

A folder a person fills by hand is read once, whole, before the first answer, because only the
headers say where its files belong: ``address:`` puts a file anywhere, over a shipped pack too, and
two files may claim one address. Asking the paths first and the headers only on a miss got both
wrong: the shipped pack answered for the address the user had taken over, and one of two files was
lost without a word.
"""

from __future__ import annotations

from collections.abc import Iterable
from dataclasses import dataclass, field, replace

from ..errors import Diagnostic
from . import installed_bundles, locales, pack_file
from .pack_file import PackFile
from .source import Directory, Source

#: The extensions a dotted address is tried against in a shipped folder. The reference walks a
#: folder in order, so of two files that differ by the extension it names the ``.tdc`` first.
_EXTENSIONS = (".tdc", ".txt")

_COUNTRIES = "countries/"


@dataclass(frozen=True, slots=True)
class Placed:
    """The file at an address."""

    #: Its path inside the folder.
    file: str
    #: What is in it, when the scan had to look.
    read: PackFile | None = None
    #: Why no single file answers for the address.
    unusable: str | None = None


@dataclass(slots=True)
class _Index:
    files: dict[str, Placed] = field(default_factory=dict)
    heads: set[str] = field(default_factory=set)
    problems: list[Diagnostic] = field(default_factory=list)


class PackLayer:
    __slots__ = ("_index", "_shipped", "source")

    def __init__(self, source: Source, shipped: bool) -> None:
        self.source = source
        self._shipped = shipped
        self._index: _Index | None = None

    @property
    def problems(self) -> list[Diagnostic]:
        """What the scan has to say about files nothing can reach. Empty for a shipped folder."""
        return [] if self._shipped else self._scanned().problems

    def opens(self, head: str) -> bool:
        """Does an address beginning with this segment belong to a namespace of this folder?"""
        if self._shipped:
            return self.source.has_top_level(head) or self.source.has_country(head)
        return head in self._scanned().heads

    def find(self, address: str) -> Placed | None:
        if not self._shipped:
            return self._scanned().files.get(address)
        path = address.replace(".", "/")
        files = [
            file
            for base in (_COUNTRIES + path, path)
            for file in (base + extension for extension in _EXTENSIONS)
            if _address_of(file) == address and self.source.has(file)
        ]
        if not files:
            return None
        clash = self._duplicate(address, files[0], files[1]) if len(files) > 1 else None
        return Placed(files[0], None, clash)

    def addresses(self) -> Iterable[str]:
        if self._shipped:
            return map(_address_of, self.source.list_files())
        return self._scanned().files.keys()

    def locate(self, file: str) -> str:
        """Where a file is on disk when the source can say, its relative path when it cannot."""
        return self.source.locate(file) or file

    def _scanned(self) -> _Index:
        if self._index is None:
            self._index = self._scan()
        return self._index

    def _scan(self) -> _Index:
        index = _Index()
        trusted = (
            installed_bundles.placed_by_path(self.source.root)
            if isinstance(self.source, Directory)
            else frozenset()
        )
        for file in self.source.list_files():
            read: PackFile | None = None
            address: str | None = _address_of(file)
            if file not in trusted:
                try:
                    read = pack_file.parse(self.source.read_lines(file))
                except (OSError, UnicodeDecodeError):
                    said = f'cannot read data-pack file "{self.locate(file)}"'
                    index.problems.append(self._broken(said, file))
                    continue
                address = self._place(file, _address_of(file), read, index.problems)
            if address is None:
                continue
            first = index.files.get(address)
            if first is None:
                index.files[address] = Placed(file, read)
            elif first.unusable is None:
                # Neither file answers for the address: picking one would make the other dead weight
                # its author cannot see.
                clash = self._duplicate(address, first.file, file)
                index.files[address] = replace(first, unusable=clash)
        index.heads.update(address.partition(".")[0] for address in index.files)
        return index

    def _place(
        self, file: str, path: str, read: PackFile, problems: list[Diagnostic]
    ) -> str | None:
        """The address of a file whose header has been read, or ``None`` for one that has none.

        An ``address:`` is the author's to choose and always wins. Without it the folder decides:
        any folder opens a namespace, as ``countries/`` does for the ones below it. A ``locale:`` on
        a file that stands under no locale puts it under that one, which is how somebody keeps a
        flat folder of their own lists.
        """
        declared = read.header.get("address")
        if declared is not None:
            if declared:
                return declared
            said = f'data-pack file "{self.locate(file)}" resolves to an empty address'
            problems.append(self._broken(said, file))
            return None
        if locales.opens(path.partition(".")[0]) or file.startswith(_COUNTRIES):
            return path
        locale = read.header.get("locale")
        if locale in locales.CANONICAL:
            return f"{locale}.{path}"
        if "/" in file:
            return path
        # A file with no header at all stays silent: it is probably a raw `@data` source that
        # happens to stand in a pack folder, not a pack somebody meant to publish.
        if read.has_header:
            problems.append(
                Diagnostic.warning(
                    "TDC171",
                    f'data-pack file "{self.locate(file)}" is not addressable: "{path}" does not '
                    "match where the file is, and its first segment is not a known locale. A "
                    "folder opens a namespace of its own — move the file into one, or give it an "
                    "`address:` or a `locale:` that says where it belongs.",
                    f"Data pack file: {self.locate(file)}",
                    1,
                    0,
                )
            )
        return None

    def _broken(self, message: str, file: str) -> Diagnostic:
        return Diagnostic.error("TDC170", message, f"Data pack file: {self.locate(file)}", 1, 0)

    def _duplicate(self, address: str, first: str, second: str) -> str:
        return (
            f'duplicate data-pack address "{address}" declared by both "{self.locate(first)}" and '
            f'"{self.locate(second)}" — rename or move one'
        )


def _address_of(file: str) -> str:
    """The address a path gives: folders are dotted segments, the extension is no part of it, and
    neither is the ``countries/`` grouping."""
    folder, slash, name = file.rpartition("/")
    stem, dot, _ = name.rpartition(".")
    path = folder + slash + (stem if dot and stem else name)
    return path.removeprefix(_COUNTRIES).replace("/", ".")
