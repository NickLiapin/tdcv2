"""Reading data packs.

A pack is a text file: an optional ``---`` header, then one value per line. With ``weighted: true``
each line is ``value,count`` instead, and the counts become exact proportions rather than
probabilities — the same machinery ``percent=`` uses. That is why a run of 30,000 rows from the SSA
name file contains precisely as many Jameses as the census says, not approximately.
"""

from __future__ import annotations

import json
from pathlib import Path

from ..date import locales as date_locales
from ..errors import Diagnostic
from . import locales, pack_entry, project_config, source
from .pack_entry import Entry
from .pack_layer import PackLayer
from .pack_reach import PackReach
from .param_width import parameter_widths
from .registry import Registry
from .source import Source


class UnusablePackError(ValueError):
    """The address found a file, and the file cannot be used.

    Its own type because it is not "no such address". The address RESOLVES; reporting it as a
    misspelling sends the reader hunting for a typo that is not there, while the file it should be
    looking at sits in the folder.
    """


def base_locale(locale: str) -> str | None:
    """The base language of a regional variant — ``en-gb`` -> ``en``, ``en`` -> None.

    One step, deliberately. A variant defers to the language it is a variant OF and to nothing
    else; falling all the way back to English would hand a reader silently correct-looking output
    in the wrong language, which is the failure this project exists to prevent.
    """
    dash = locale.find("-")
    return locale[:dash] if dash > 0 else None


def locale_steps(locale: str) -> list[str]:
    """The names a locale is looked up by, in order: as written, in lower case, its base language.

    A language tag means the same in any case. The standard writes ``zh-CN`` and the pack is called
    ``zh-cn``; taken letter for letter, the standard spelling of Simplified Chinese missed its own
    pack and stepped down to ``zh``, which is Traditional.
    """
    lower = locale.lower()
    base = base_locale(lower)
    return list(dict.fromkeys([locale, lower] if base is None else [locale, lower, base]))


class DataPacks:
    """Where a run's data comes from: the packs, and the folders a file source may name.

    The two travel together because they answer the same question and come from the same place —
    ``--data-path`` on the command line, and ``dataPaths`` in ``tdcv2.config.json``, feed both.
    Keeping the folders here is also what lets every engine and the validator reach them: they are
    already handed a ``DataPacks``, so nothing new has to be threaded through fifteen signatures.
    """

    __slots__ = ("_addresses", "_entries", "_layers", "_reach", "_resolved", "data_roots", "source")

    def __init__(self, from_source: Source | Path, data_roots: list[Path] | None = None) -> None:
        self.source: Source = (
            source.Directory(from_source) if isinstance(from_source, Path) else from_source
        )
        #: The folders behind ``source``, lowest priority first.
        self._layers = [
            PackLayer(folder, _is_shipped(folder))
            for folder in (
                self.source.sources if isinstance(self.source, source.Layered) else [self.source]
            )
        ]
        #: What each request resolved to, and what each address holds.
        self._resolved: dict[tuple[str, str], str] = {}
        self._entries: dict[str, Entry | None] = {}
        self._reach = PackReach(self)
        self._addresses: frozenset[str] | None = None
        #: Folders searched by ``src="@data/…"``, and by a relative ``src=`` the config's own
        #: folder does not hold. Highest priority last, as the layers are.
        self.data_roots: list[Path] = list(data_roots or [])
        # Dates ask for their locale words through a provider rather than a scan: this object is
        # lazy by design, and a run that renders no date in ka never reads ka/DATE_LOCALE.json.
        date_locales.set_pack_provider(self.date_locale)

    @staticmethod
    def bundled() -> DataPacks:
        """The packs a run starts from — the default, and no configuration needed.

        ``TDCV2_PACKS`` if it names a folder, then the source checkout this build came from, then
        the packs shipped inside the wheel. See :func:`tdcv2.packs.source.discover`.
        """
        return DataPacks(source.discover())

    @staticmethod
    def for_project(cwd: Path | None = None, extra_roots: list[Path] | None = None) -> DataPacks:
        """The discovered packs plus whatever ``tdcv2.config.json`` adds, searched from here upward.

        A pack downloaded into a project belongs to the project, not to whichever runtime happens
        to read it. Honouring the same config file the command-line tool writes is what keeps a
        config that uses a downloaded pack working in every implementation rather than only the one
        that fetched it.

        ``extra_roots`` are named at the call site — the command line's ``--data-path`` — and go on
        last, so they shadow both the config's roots and the bundled packs. Something typed for
        this one run should beat something written down for every run.
        """
        discovered = source.discover()
        layers: list[Source] = [discovered]
        config = project_config.load(cwd)
        layers.extend(source.Directory(d) for d in config.data_paths if d.is_dir())
        # The pack STORE is not a scan root on its own account. It is scanned when `pack add` has
        # put something in it and written it into `dataPaths` — the same as any other data path,
        # and by the entry above rather than by anything special here. A `packStore` nobody has
        # installed into is a folder the project named, not a folder of packs.
        for root in extra_roots or []:
            if root.is_dir():
                layers.append(source.Directory(root))

        roots = [*config.data_paths, *(extra_roots or [])]
        if len(layers) == 1:
            return DataPacks(discovered, roots)
        return DataPacks(source.Layered(layers), roots)

    @staticmethod
    def install(
        cwd: str | Path | None, *bundle_ids: str, registry: Registry | None = None
    ) -> DataPacks:
        """A bundle installed from the shared registry into this project, and registered.

        The one call a Python project needs to add a locale: it downloads, verifies the digest,
        unpacks into the project's pack store, and writes the path into ``tdcv2.config.json`` so
        the next run finds it — and so any other implementation working in the same project finds
        it too. The registry is shared, so this is not a Python-only mechanism reimplemented; it is
        the same catalogue, the same archives and the same store the command-line tool uses.
        """
        project = Path(cwd or Path.cwd()).resolve()
        config_path = project_config.find_project_config(project)
        config_dir = config_path.parent if config_path else project
        resolved = project_config.load(project)
        store = resolved.pack_store or config_dir / "tdcv2-packs"

        client = registry or Registry()
        index = client.index()
        for bundle_id in bundle_ids:
            client.install(index.find(bundle_id), store)
        # One entry for the store, whatever went into it: every bundle unpacks at its address
        # path inside that single folder, so there is no per-bundle root left to name.
        project_config.register(config_path or config_dir / project_config.CONFIG_NAME, [store])
        return DataPacks.for_project(project)

    def date_locale(self, name: str) -> date_locales.DateLocale | None:
        """The date words a locale ships — ``DATE_LOCALE.json`` beside its name lists — or None.

        Months (with the in-a-date form every shipped file carries), weekdays, and the ``L``/
        ``LL`` layouts. ``LLL``/``LLLL`` are taken when the file writes them and derived
        otherwise — ``LL`` plus the time, the weekday in front — because a derived long form in
        the right language beats the fully English date these locales rendered before. A file
        that cannot be parsed is said out loud: the silent version of that is exactly the years
        ``local="ka"`` printed English months with the Georgian ones sitting in the pack.
        """
        relative = f"{name}/DATE_LOCALE.json"
        if "/" in name or not self.source.has(relative):
            return None
        content = "\n".join(self.source.read_lines(relative))
        try:
            raw = json.loads(content)
        except ValueError as error:
            raise ValueError(
                f'DATE_LOCALE.json for "{name}" is not valid JSON ({error}); '
                "dates in this locale render in English until it is fixed"
            ) from error

        def strings(value: object, length: int) -> tuple[str, ...] | None:
            if (
                isinstance(value, list)
                and len(value) == length
                and all(isinstance(x, str) for x in value)
            ):
                return tuple(value)
            return None

        formats = raw.get("formats") if isinstance(raw, dict) else None
        months = strings(raw.get("months"), 12) if isinstance(raw, dict) else None
        months_short = strings(raw.get("monthsShort"), 12) if isinstance(raw, dict) else None
        weekdays = strings(raw.get("weekdays"), 7) if isinstance(raw, dict) else None
        weekdays_short = strings(raw.get("weekdaysShort"), 7) if isinstance(raw, dict) else None
        fmt_l = formats.get("L") if isinstance(formats, dict) else None
        fmt_ll = formats.get("LL") if isinstance(formats, dict) else None
        if (
            months is None
            or months_short is None
            or weekdays is None
            or weekdays_short is None
            or not isinstance(fmt_l, str)
            or not isinstance(fmt_ll, str)
        ):
            raise ValueError(
                f'DATE_LOCALE.json for "{name}" is missing a required field '
                "(months, monthsShort ×12, weekdays, weekdaysShort ×7, formats.L, formats.LL); "
                "dates in this locale render in English until it is fixed"
            )
        months_in_date = strings(raw.get("monthsInDate"), 12)
        fmt_lll = formats.get("LLL") if isinstance(formats.get("LLL"), str) else f"{fmt_ll} HH:mm"
        fmt_llll = (
            formats.get("LLLL") if isinstance(formats.get("LLLL"), str) else f"dddd, {fmt_ll} HH:mm"
        )
        return date_locales.DateLocale(
            name=name,
            months=months,
            months_short=months_short,
            weekdays=weekdays,
            weekdays_short=weekdays_short,
            formats={"L": fmt_l, "LL": fmt_ll, "LLL": fmt_lll, "LLLL": fmt_llll},
            months_in_date=months_in_date,
        )

    def resolve(self, dotted_path: str, locale: str) -> str:
        """The address a path is found at, asked in a locale.

        If the first segment names a locale, a reserved root, or a namespace some folder opens, the
        path is already whole. Otherwise the locale goes in front, so ``person.lastName`` under
        ``ru`` is a Russian surname. A regional variant answers for itself where it ships something
        and defers to its base language everywhere else, one step and never a chain: ``zh-tw`` does
        not walk on to ``zh-cn`` and hand Traditional readers Simplified data.
        """
        request = (dotted_path, locale)
        known = self._resolved.get(request)
        if known is not None:
            return known
        head = dotted_path.partition(".")[0]
        address = dotted_path
        if not locales.opens(head) and not any(layer.opens(head) for layer in self._layers):
            address = f"{locale}.{dotted_path}"
            served = (f"{step}.{dotted_path}" for step in locale_steps(locale))
            address = next(filter(self._has, served), address)
        self._resolved[request] = address
        return address

    def _has(self, address: str) -> bool:
        """Does any file answer to this whole address, usable or not?"""
        return any(layer.find(address) is not None for layer in self._layers)

    def find(self, address: str) -> Entry | None:
        """What stands at a whole address, or ``None``. A later folder shadows an earlier one."""
        if address not in self._entries:
            self._entries[address] = self._read(address)
        return self._entries[address]

    def _read(self, address: str) -> Entry | None:
        for layer in reversed(self._layers):
            placed = layer.find(address)
            if placed is not None:
                return pack_entry.read(layer, address, placed)
        return None

    def exists(self, dotted_path: str, locale: str) -> bool:
        """Whether any file answers this path, usable or not.

        A file that is there and broken is a complaint about the file, never about the address, so
        it counts as found: see :meth:`fault`.
        """
        return self.find(self.resolve(dotted_path, locale)) is not None

    def fault(self, dotted_path: str, locale: str, run_locale: str) -> str | None:
        """Why the pack a path leads to cannot be used, or ``None``: its own file is broken, or it
        draws from a pack that is broken, absent, or itself.

        ``run_locale`` is the locale of the run. A ``local=`` on the calling ``<gen>`` picks the
        pack and is not handed on to what the pack's body draws.
        """
        return self._reach.fault(self.resolve(dotted_path, locale), run_locale)

    def needs_whole_column(self, dotted_path: str, locale: str, run_locale: str) -> bool:
        """Whether a path leads to a generator whose value is only right across a whole column. See
        :meth:`PackReach.needs_whole_column`. A plain list answers no."""
        return self._reach.needs_whole_column(self.resolve(dotted_path, locale), run_locale)

    def has_weighted_choice(self, dotted_path: str, locale: str, run_locale: str) -> bool:
        """Whether a path leads to a generator that reaches a weighted choice in an
        advanced_regex."""
        return self._reach.has_weighted_choice(self.resolve(dotted_path, locale), run_locale)

    def rejects_and_apportions(self, dotted_path: str, locale: str, run_locale: str) -> bool:
        """Whether a pack generator both keeps a share over the whole column and rejects values with
        a ``<valid>`` of its own.

        An address with no pack behind it — a synthetic one, or one that does not resolve — is
        neither: the validator speaks about the second.
        """
        if not self.needs_whole_column(dotted_path, locale, run_locale):
            return False
        entry = self.find(self.resolve(dotted_path, locale))
        return entry is not None and entry.body is not None and entry.body.validate is not None

    def load(self, dotted_path: str, locale: str) -> Entry:
        """A dotted path resolved against a locale, and loaded."""
        address = self.resolve(dotted_path, locale)
        entry = self.find(address)
        if entry is None:
            looked_for = address.replace(".", "/")
            raise ValueError(
                f'unknown template path "{dotted_path}" (looked for {looked_for}.txt in '
                f"{self.source})"
            )
        if entry.unusable is not None:
            raise UnusablePackError(entry.unusable)
        return entry

    def header_warnings(self) -> list[Diagnostic]:
        """What is wrong with the folders themselves: a file that lands at no address.

        Said before a run whichever packs it uses, because the author of such a file has no other
        way to learn that it was read and dropped.
        """
        return [problem for layer in self._layers for problem in layer.problems]

    def addresses(self) -> frozenset[str]:
        """Every address these packs can answer to.

        The quick API needs the whole list rather than a yes-or-no about one address: to say "did
        you mean" it has to compare what was typed against all of them.
        """
        if self._addresses is None:
            self._addresses = frozenset(
                address for layer in self._layers for address in layer.addresses()
            )
        return self._addresses

    def parameter_names(self, dotted_path: str, locale: str) -> list[str] | None:
        """The parameters a pack accepts, in the order it declares them, or ``None`` when nothing is
        known about the path.

        A pack's parameters ARE the names its body declares: writing ``domain="example.test"`` on
        the calling ``<gen>`` replaces the sequence called ``domain`` with that constant. A
        single-``<gen>`` pack declares none, and a plain list of values is not a generator at all —
        passing anything to either is always a no-op, so both return an empty list.
        """
        entry = self.find(self.resolve(dotted_path, locale))
        if entry is None or entry.unusable is not None:
            return None
        return [] if entry.body is None else [spec.name or "" for spec in entry.body.sequences]

    def parameter_widths(self, dotted_path: str, locale: str) -> dict[str, int]:
        """How many characters each parameter's own sequence produces, where that is a FACT.

        A pinned parameter replaces the pack's own sequence for the run. The packs that carry
        a CHECK DIGIT compute it over a fixed layout, so a value of the wrong width does not
        shift the layout — it breaks it. Measured on ``usa.finance.aba_routing``, whose own
        ``prefix`` is 2 characters and ``tail`` 6: ``prefix="12345"`` aborted the run inside
        the pack's compute, and ``tail="678"`` silently wrote a six-digit number that is not
        a routing number. ``check`` passed on both.

        Only the shapes whose width can be READ OFF the body are here; everything else is
        absent and the caller must stay silent, because a refusal has to be a proof.
        """
        entry = self.find(self.resolve(dotted_path, locale))
        if entry is None or entry.generator is None:
            return {}
        return parameter_widths(entry.generator)


def _is_shipped(folder: Source) -> bool:
    """The packs that came with this build, whose files stand where their addresses say.

    Never the folder ``TDCV2_PACKS`` names: that one is somebody's own, and its headers are read
    like any other's.
    """
    if isinstance(folder, source.Directory):
        checkout = source.source_checkout_packs(Path(source.__file__))
        return checkout is not None and folder.root.resolve() == checkout
    return isinstance(folder, source.Bundled)
