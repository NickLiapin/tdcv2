//! Reads data packs off disk.
//!
//! A pack is a text file: an optional `---` header, then one value per line.
//! With `weighted: true` each line is `value,count` instead, and the counts
//! become exact proportions rather than probabilities — the same machinery
//! `percent=` uses. That is why a run of 30,000 rows from the SSA name file
//! contains precisely as many Jameses as the census says, not approximately.

pub(crate) mod body_walk;
pub mod bundled_files;
pub mod dynamic_address;
pub(crate) mod env_proxy;
mod header_fault;
mod installed_bundles;
pub mod locales;
pub mod manifest;
pub mod pack_body;
mod pack_entry;
mod pack_file;
mod pack_layer;
mod pack_reach;
pub mod param_width;
pub mod project;
pub mod registry;
pub mod source;
pub mod store;
pub mod template_paths;

use std::cell::{OnceCell, RefCell};
use std::collections::{BTreeSet, HashMap};
use std::path::Path;
use std::sync::Arc;

use source::{discover_root, DirectorySource, EmbeddedSource, PackSource};

use crate::engine::{invalid, EngineResult};
use crate::errors::Diagnostic;
use pack_body::PackBody;
use pack_layer::{head_of, PackLayer};
use pack_reach::Sought;

/// A loaded pack: a list, a weighted list, or a generator.
#[derive(Clone, Debug, Default)]
pub struct Entry {
    /// The address the file answers to, whichever way it was asked for.
    pub address: String,
    /// Shared: a pool built again on every row lays them out every time.
    pub values: Arc<Vec<String>>,
    /// The shares of a weighted pack, `None` for any other: kept for a weighted pick made one row at
    /// a time.
    pub percents: Option<Vec<f64>>,
    /// The same weights as exact integers, parallel to `values` — the line counts as written,
    /// which is what a column is dealt from. Shared rather than copied, so the deck's shape is
    /// worked out once per run and not once per row.
    pub weights: Option<Arc<[u64]>>,
    /// The text of a pack that ships a rule rather than a list, because listing every UUID is not a
    /// thing anyone can do.
    pub generator: Option<String>,
    /// The generator, read and checked; present exactly when `generator` is.
    pub body: Option<PackBody>,
    /// Why the file cannot be used: an empty list, a body that does not parse, a weight that is not a
    /// count, two files at one address. Kept beside the address instead of reported at the scan,
    /// because it is a complaint about the config that asks for the pack. A broken file nobody uses
    /// stops nobody.
    pub unusable: Option<String>,
}

impl Entry {
    pub fn weighted(&self) -> bool {
        self.percents.is_some()
    }

    pub fn is_generator(&self) -> bool {
        self.generator.is_some()
    }
}

pub struct DataPacks {
    /// The folders searched, lowest priority first.
    layers: Vec<PackLayer>,
    /// Folders searched by `src="@data/…"`, and by a relative `src=` the
    /// config's own folder does not hold. Highest priority last, as the layers
    /// are.
    data_roots: Vec<String>,
    /// What each request resolved to, and what each address holds. Reading a pack is pure, so these
    /// are an optimisation and never a behaviour. `RefCell` rather than `Mutex` because a run is
    /// single-threaded by construction — a shared PRNG could not be otherwise.
    resolved: RefCell<HashMap<(String, String), String>>,
    entries: RefCell<HashMap<String, Option<Arc<Entry>>>>,
    reach: pack_reach::Known,
    addresses: OnceCell<Vec<String>>,
}

impl std::fmt::Debug for DataPacks {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "DataPacks({})", describe(&self.layers))
    }
}

fn describe(layers: &[PackLayer]) -> String {
    let folders: Vec<String> = layers.iter().map(|l| l.source().describe()).collect();
    folders.join(", ")
}

impl DataPacks {
    /// Packs read from `sources`, lowest priority first.
    pub fn new(sources: Vec<Box<dyn PackSource + Send + Sync>>, data_roots: Vec<String>) -> Self {
        let layers: Vec<PackLayer> = sources.into_iter().map(PackLayer::new).collect();
        register_date_locales(&layers);
        Self {
            layers,
            data_roots,
            resolved: RefCell::default(),
            entries: RefCell::default(),
            reach: pack_reach::Known::default(),
            addresses: OnceCell::new(),
        }
    }

    pub fn from_root(root: &str) -> Self {
        // The pack folder is a pack SOURCE, not a `src=` data root. Registered as both, a
        // `src="x.txt"` that the config's own folder does not hold went looking inside
        // `data/packs` — so a mistyped path could quietly find a pack file, and the refusal
        // that names what it searched listed a folder the reference never looks in. Packs are
        // addressed by `template value=`; `src=` is a file path, and the two are separate.
        Self::new(vec![Box::new(DirectorySource::new(root))], Vec::new())
    }

    /// The packs found without being told where they are.
    ///
    /// A folder on disk wins — `TDCV2_PACKS`, or the repository's own
    /// `data/packs` found by walking up — because that is the copy every
    /// implementation shares and the one a contributor edits. Failing that, the
    /// starter set compiled into this binary, which is what a crate installed
    /// from the registry has: there is nothing above `~/.cargo/registry` to walk
    /// up to, and without this every `type="template"` answered "no data packs
    /// found".
    pub fn discover() -> EngineResult<DataPacks> {
        Ok(Self::new(vec![Self::discovered()?], Vec::new()))
    }

    fn discovered() -> EngineResult<Box<dyn PackSource + Send + Sync>> {
        if let Some(root) = discover_root() {
            return Ok(Box::new(DirectorySource::new(root)));
        }
        if !EmbeddedSource::is_empty() {
            return Ok(Box::new(EmbeddedSource::new()));
        }
        invalid("no data packs found; set TDCV2_PACKS to a pack folder")
    }

    /// The packs a project has, rather than the packs this build ships with.
    ///
    /// The bundled ones, then every folder `tdcv2.config.json` lists, then
    /// whatever the caller adds — layered, highest priority last. A pack the CLI
    /// downloaded lands in a folder that file names, so a config using it works
    /// here exactly as it does in the other four implementations. Without this
    /// the same config would run in one language and fail in another, which is
    /// the worst kind of portability bug: nothing is wrong with the config, only
    /// with which runtime was asked to run it.
    pub fn for_project(search_from: Option<&str>, extra_roots: &[String]) -> EngineResult<Self> {
        let mut layers = vec![Self::discovered()?];
        let mut roots = Vec::new();
        let config = project::load(search_from)?;

        for dir in config.data_paths.iter().chain(extra_roots.iter()) {
            // A root that is not there is still recorded: `@data/` reports what
            // it looked for, and a folder the config named but nobody created is
            // the most useful thing that message can say.
            if Path::new(dir).is_dir() {
                layers.push(Box::new(DirectorySource::new(dir)));
            }
            roots.push(dir.clone());
        }

        Ok(Self::new(layers, roots))
    }

    pub fn data_roots(&self) -> &[String] {
        &self.data_roots
    }

    /// The address a path is found at, asked in a locale.
    ///
    /// If the first segment names a locale, a reserved root, or a namespace some folder opens, the
    /// path is already whole. Otherwise the locale goes in front, so `person.lastName` under `ru` is
    /// a Russian surname. A regional variant answers for itself where it ships something and defers
    /// to its base language everywhere else, one step and never a chain: `zh-tw` does not walk on to
    /// `zh-cn` and hand Traditional readers Simplified data.
    pub fn resolve(&self, dotted_path: &str, locale: &str) -> String {
        let request = (dotted_path.to_string(), locale.to_string());
        if let Some(known) = self.resolved.borrow().get(&request) {
            return known.clone();
        }
        let head = head_of(dotted_path);
        let address = if locales::opens(head) || self.layers.iter().any(|l| l.opens(head)) {
            dotted_path.to_string()
        } else {
            locale_steps(locale)
                .iter()
                .map(|step| format!("{step}.{dotted_path}"))
                .find(|address| self.has(address))
                .unwrap_or_else(|| format!("{locale}.{dotted_path}"))
        };
        self.resolved.borrow_mut().insert(request, address.clone());
        address
    }

    /// Does any file answer to this whole address, usable or not?
    fn has(&self, address: &str) -> bool {
        self.layers.iter().any(|l| l.find(address).is_some())
    }

    /// What stands at a whole address, usable or not. A later folder shadows an earlier one.
    pub fn find(&self, address: &str) -> Option<Arc<Entry>> {
        if let Some(known) = self.entries.borrow().get(address) {
            return known.clone();
        }
        let entry = self.layers.iter().rev().find_map(|layer| {
            let placed = layer.find(address)?;
            Some(Arc::new(pack_entry::read(layer, address, placed)))
        });
        self.entries
            .borrow_mut()
            .insert(address.to_string(), entry.clone());
        entry
    }

    /// Whether any file answers this path, usable or not.
    ///
    /// A file that is there and broken is a complaint about the file, never about the address, so it
    /// counts as found: see [`fault`](Self::fault).
    pub fn exists(&self, dotted_path: &str, locale: &str) -> bool {
        self.find(&self.resolve(dotted_path, locale)).is_some()
    }

    /// Resolve a dotted path against a locale and load it.
    pub fn load(&self, dotted_path: &str, locale: &str) -> EngineResult<Arc<Entry>> {
        let address = self.resolve(dotted_path, locale);
        let Some(entry) = self.find(&address) else {
            return invalid(&format!(
                "unknown template path \"{dotted_path}\" (looked for {}.txt in {})",
                address.replace('.', "/"),
                describe(&self.layers)
            ));
        };
        match &entry.unusable {
            Some(sentence) => invalid(sentence),
            None => Ok(entry),
        }
    }

    /// Why the pack a path leads to cannot be used: its own file is broken, or it draws from a pack
    /// that is broken, absent, or itself.
    ///
    /// `run_locale` is the locale of the run. A `local=` on the calling `<gen>` picks the pack and is
    /// not handed on to what the pack's body draws.
    pub fn fault(&self, dotted_path: &str, locale: &str, run_locale: &str) -> Option<String> {
        pack_reach::fault(self, &self.resolve(dotted_path, locale), run_locale)
    }

    /// Whether a path leads to a GENERATOR whose value is only right across a whole column: it
    /// declares a share, or draws from a weighted list however many packs away. A plain list answers
    /// no, and so does an address with nothing behind it, which is the validator's to speak about.
    pub fn needs_whole_column(&self, dotted_path: &str, locale: &str, run_locale: &str) -> bool {
        let address = self.resolve(dotted_path, locale);
        pack_reach::generator_reaches(self, &address, run_locale, Sought::Share)
    }

    /// Whether a path leads to a generator that reaches a weighted choice in an advanced_regex.
    pub fn has_weighted_choice(&self, dotted_path: &str, locale: &str, run_locale: &str) -> bool {
        let address = self.resolve(dotted_path, locale);
        pack_reach::generator_reaches(self, &address, run_locale, Sought::Choice)
    }

    /// Whether a pack generator both keeps a share over the whole column and rejects values with a
    /// `<valid>` of its own.
    pub fn rejects_and_apportions(
        &self,
        dotted_path: &str,
        locale: &str,
        run_locale: &str,
    ) -> bool {
        self.needs_whole_column(dotted_path, locale, run_locale)
            && self
                .find(&self.resolve(dotted_path, locale))
                .is_some_and(|e| e.body.as_ref().is_some_and(|b| b.validate.is_some()))
    }

    /// The parameters a pack accepts, in the order it declares them, or `None` when nothing is known
    /// about the path.
    ///
    /// A pack's parameters ARE the names its body declares: writing `domain="example.test"` on the
    /// calling `<gen>` replaces the sequence called `domain` with that constant. A single-`<gen>`
    /// pack declares none, and a plain list of values is not a generator at all — passing anything to
    /// either is always a no-op, so both return an empty list rather than `None`.
    pub fn parameter_names(&self, dotted_path: &str, locale: &str) -> Option<Vec<String>> {
        let entry = self.load(dotted_path, locale).ok()?;
        let mut names: Vec<String> = Vec::new();
        for spec in entry.body.iter().flat_map(|body| &body.sequences) {
            if !names.contains(&spec.name) {
                names.push(spec.name.clone());
            }
        }
        Some(names)
    }

    /// How many characters each parameter's own sequence produces, where that is a FACT.
    ///
    /// A pinned parameter replaces the pack's own sequence for the run. The packs
    /// that carry a CHECK DIGIT compute it over a fixed layout, so a value of the
    /// wrong width does not shift the layout — it breaks it. See
    /// [`param_width`](crate::packs::param_width) for what counts as provable.
    pub fn parameter_widths(
        &self,
        dotted_path: &str,
        locale: &str,
    ) -> std::collections::BTreeMap<String, usize> {
        self.find(&self.resolve(dotted_path, locale))
            .and_then(|entry| {
                entry
                    .generator
                    .as_deref()
                    .map(param_width::parameter_widths)
            })
            .unwrap_or_default()
    }

    /// Every address these packs can answer to, in order.
    ///
    /// The quick API needs the whole list rather than a yes-or-no about one address: to say "did you
    /// mean" it has to compare what was typed against all of them.
    pub fn address_list(&self) -> &[String] {
        self.addresses.get_or_init(|| {
            let all: BTreeSet<String> = self.layers.iter().flat_map(PackLayer::addresses).collect();
            all.into_iter().collect()
        })
    }

    /// What is wrong with the folders themselves: a file that lands at no address.
    ///
    /// Said before a run whichever packs it uses, because the author of such a file has no other way
    /// to learn that it was read and dropped.
    pub fn header_warnings(&self) -> Vec<Diagnostic> {
        self.layers
            .iter()
            .flat_map(|layer| layer.problems().iter().cloned())
            .collect()
    }
}

/// The date words each locale ships — `DATE_LOCALE.json` beside its name lists.
///
/// Months (with the in-a-date form every shipped file carries), weekdays, and
/// the `L`/`LL` layouts. `LLL`/`LLLL` are taken when the file writes them and
/// derived otherwise — `LL` plus the time, the weekday in front — because a
/// derived long form in the right language beats the fully English date these
/// locales rendered before this loader existed. A file that cannot be parsed
/// registers nothing: the built-in fallback to English then stands, and the
/// validator's warning says so.
fn register_date_locales(layers: &[PackLayer]) {
    // Once per SOURCE IDENTITY, not per construction: tests build thousands of
    // `DataPacks` over the same folder, and re-reading seventy files each time
    // is what turned a three-minute suite into twenty-five.
    static DONE: std::sync::OnceLock<std::sync::Mutex<std::collections::BTreeSet<String>>> =
        std::sync::OnceLock::new();
    let done = DONE.get_or_init(|| std::sync::Mutex::new(std::collections::BTreeSet::new()));
    {
        let mut seen = done.lock().expect("date-locale sources");
        if !seen.insert(describe(layers)) {
            return;
        }
    }
    let names: BTreeSet<String> = layers
        .iter()
        .flat_map(|layer| layer.source().list_top_level_names())
        .collect();
    for name in names {
        let file = format!("{name}/DATE_LOCALE.json");
        // The last folder that ships the table wins, as it does for a pack.
        let found = layers.iter().rev().find(|layer| layer.source().has(&file));
        let Some(lines) = found.and_then(|layer| layer.source().read_lines(&file)) else {
            continue;
        };
        let content = lines.join("\n");
        let mut hash: u64 = 1469598103934665603;
        for byte in content.as_bytes() {
            hash ^= u64::from(*byte);
            hash = hash.wrapping_mul(1099511628211);
        }
        let Ok(raw) = crate::json::parse(&content) else {
            continue;
        };
        let strings = |key: &str, len: usize| -> Option<Vec<String>> {
            let values = raw.get(key)?.as_array()?;
            if values.len() != len {
                return None;
            }
            values
                .iter()
                .map(|v| v.as_str().map(str::to_string))
                .collect()
        };
        let fmt = |key: &str| -> Option<String> {
            raw.get("formats")?.get(key)?.as_str().map(str::to_string)
        };
        let (Some(months), Some(months_short), Some(weekdays), Some(weekdays_short)) = (
            strings("months", 12),
            strings("monthsShort", 12),
            strings("weekdays", 7),
            strings("weekdaysShort", 7),
        ) else {
            continue;
        };
        let (Some(l), Some(ll)) = (fmt("L"), fmt("LL")) else {
            continue;
        };
        let lll = fmt("LLL").unwrap_or_else(|| format!("{ll} HH:mm"));
        let llll = fmt("LLLL").unwrap_or_else(|| format!("dddd, {ll} HH:mm"));
        let into12 = |v: Vec<String>| -> [String; 12] {
            v.try_into()
                .unwrap_or_else(|_| unreachable!("length checked"))
        };
        let into7 =
            |v: Vec<String>| -> [String; 7] { v.try_into().unwrap_or_else(|_| unreachable!()) };
        crate::date::locales::register_pack_locale(
            &name,
            hash,
            crate::date::locales::PackDateLocale {
                months: into12(months),
                months_in_date: strings("monthsInDate", 12).map(into12),
                months_short: into12(months_short),
                weekdays: into7(weekdays),
                weekdays_short: into7(weekdays_short),
                formats: [l, ll, lll, llll],
            },
        );
    }
}

/// The base language of a regional variant — `en-gb` -> `en`, `en` -> None.
///
/// One step, deliberately. A variant defers to the language it is a variant OF and to
/// nothing else; falling all the way back to English would hand a reader silently
/// correct-looking output in the wrong language, which is the failure this project exists
/// to prevent.
pub fn base_locale(locale: &str) -> Option<&str> {
    match locale.find('-') {
        Some(dash) if dash > 0 => Some(&locale[..dash]),
        _ => None,
    }
}

/// The names a locale is looked up by, in order: as written, in lower case, and its base language.
///
/// A language tag means the same in any case. The standard writes `zh-CN` and the pack is called
/// `zh-cn`; taken letter for letter, the standard spelling of Simplified Chinese missed its own pack
/// and stepped down to `zh`, which is Traditional.
pub fn locale_steps(locale: &str) -> Vec<String> {
    let lower = locale.to_lowercase();
    let base = base_locale(&lower).map(str::to_string);
    let mut steps = vec![locale.to_string(), lower];
    steps.extend(base);
    steps.dedup();
    steps
}
