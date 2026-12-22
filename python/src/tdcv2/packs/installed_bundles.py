"""Which files of a pack folder have the address their path says, so that the scan has nothing to
read in them.

A header may give a file any address, and in a folder a person fills by hand it often does. A bundle
``tdcv2 pack add`` unpacked never does that: it is made of the packs this build ships. The books it
keeps, ``.tdcv2-installed.json``, say which bundle owns which paths and how many files it had. A
bundle with another number of files has been added to or edited by hand, so all of it is read the
way a hand-filled folder is.
"""

from __future__ import annotations

import json
import os
from pathlib import Path

from . import locales
from .store import installed_file_path


def placed_by_path(root: Path) -> set[str]:
    """The files of a folder that need no reading to know their address."""
    bundles = _bundles(installed_file_path(root))
    owner_of = {path: n for n, (paths, _) in enumerate(bundles) for path in paths}
    if not owner_of:
        return set()
    found: dict[int, list[str]] = {}
    for file in _files_under(root):
        owner = _owner_above(file, owner_of)
        if owner is not None:
            found.setdefault(owner, []).append(file)
    return {
        file
        for owner, files in found.items()
        if len(files) == bundles[owner][1]
        for file in files
        if _is_placed(file)
    }


def _files_under(root: Path) -> list[str]:
    """Every file a bundle may have brought, whatever it is: its books count all of them."""
    files = []
    for folder, below, names in os.walk(root):
        below[:] = [name for name in below if not name.startswith(".")]
        inside = os.path.relpath(folder, root).replace(os.sep, "/")
        prefix = "" if inside == "." else inside + "/"
        files.extend(prefix + name for name in names if not name.startswith("."))
    return files


def _is_placed(file: str) -> bool:
    """Under a locale, a reserved root or a country: the places a path alone gives an address."""
    head, *rest = file.split("/")
    return len(rest) > 1 if head == "countries" else bool(rest) and locales.opens(head)


def _owner_above(file: str, owner_of: dict[str, int]) -> int | None:
    """The bundle owning a file: owned paths are files or folders, so the file, then each folder."""
    path = file
    while path:
        if path in owner_of:
            return owner_of[path]
        path = path.rpartition("/")[0]
    return None


def _bundles(books: Path) -> list[tuple[list[str], int]]:
    """The paths and the file count of each bundle the books list, or none. Broken books are the
    pack commands' to complain about; here they only mean that every file is read during the
    scan."""
    try:
        document = json.loads(books.read_text("utf-8"))
    except (OSError, ValueError):
        return []
    listed = document.get("bundles") if isinstance(document, dict) else None
    return [
        (bundle["paths"], bundle["files"])
        for bundle in (listed if isinstance(listed, list) else [])
        if isinstance(bundle, dict)
        and isinstance(bundle.get("files"), int)
        and isinstance(bundle.get("paths"), list)
        and all(isinstance(path, str) for path in bundle["paths"])
    ]
