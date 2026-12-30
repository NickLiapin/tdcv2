//! Where pack files come from.
//!
//! A folder on disk, or several searched in order. That is how this
//! repository's tests read the same packs the other implementations read, and
//! how a project adds its own — a pack downloaded into a project belongs to the
//! project, not to whichever runtime happens to read it.

use std::path::{Path, PathBuf};

/// Whether a directory entry is repository noise rather than a pack.
///
/// This runs over directory names too, so it must not look at extensions — that
/// is `is_pack_file`'s job. It is the same short list `load.ts` keeps.
pub fn is_ignored_entry(name: &str) -> bool {
    if name == "_locale.json" || name.starts_with('.') {
        return true;
    }
    let stem = match name.rfind('.') {
        Some(dot) if dot > 0 => &name[..dot],
        _ => name,
    };
    matches!(
        stem.to_lowercase().as_str(),
        "readme" | "license" | "changelog"
    )
}

/// The two extensions a pack FILE can carry: `.txt` for a list or a generator
/// written in a header, `.tdc` for a generator written as a config.
///
/// This used to allow everything — the spec said a data file's extension is
/// ignored, written before a pack carried anything but data. Once
/// `DATE_LOCALE.json` arrived, fifteen locales silently grew an address
/// (`bn.DATE_LOCALE`, `hu.DATE_LOCALE`, …) whose values were the lines of the
/// JSON source: `{`, `"months": [`, `"Január",`. No diagnostic, because nothing
/// was malformed — a file was read as a list, which is what the loader was told
/// to do with any file it found. An allowlist rather than a `.json` denylist, so
/// the next metadata file to be added need not remember to come here first.
pub const PACK_FILE_EXTENSIONS: [&str; 2] = ["txt", "tdc"];

/// Whether a file name is a pack file rather than metadata sitting beside one.
pub fn is_pack_file(name: &str) -> bool {
    match name.rfind('.') {
        Some(dot) if dot > 0 => {
            let extension = name[dot + 1..].to_lowercase();
            PACK_FILE_EXTENSIONS.contains(&extension.as_str())
        }
        _ => false,
    }
}

pub trait PackSource: std::fmt::Debug {
    /// Whether a pack exists at this path, e.g. `en/person/lastName.txt`.
    fn has(&self, relative_path: &str) -> bool;

    fn read_lines(&self, relative_path: &str) -> Option<Vec<String>>;

    /// Whether a top-level folder by this name exists — `en`, `usa`, `common`.
    ///
    /// This is how a dotted address is judged absolute or relative: `usa.ssn`
    /// names a country pack directly, while `person.lastName` is relative to the
    /// active locale.
    /// Every pack file this source can serve, as relative paths.
    ///
    /// The address index is built from this: a file's header may place it at an
    /// address that has nothing to do with its path, and the only way to know is
    /// to look inside every file.
    fn list_files(&self) -> Vec<String>;

    /// Every top-level folder this source can serve — the locale and country
    /// names. Derived from the file list; a source with a cheaper way may
    /// override it.
    fn list_top_level_names(&self) -> Vec<String> {
        let mut out: Vec<String> = Vec::new();
        for path in self.list_files() {
            if let Some(first) = path.split('/').next() {
                if !first.is_empty() && !out.iter().any(|x| x == first) {
                    out.push(first.to_string());
                }
            }
        }
        out
    }

    fn has_top_level(&self, name: &str) -> bool;

    /// Whether `countries/<name>` exists.
    ///
    /// The `countries/` folder is a physical grouping, not part of an address: a
    /// pack at `countries/usa/finance/aba_routing.txt` is addressed as
    /// `usa.finance.aba_routing`. Without this, every country pack would look
    /// like a relative address and be searched for under the active locale,
    /// where it is not.
    fn has_country(&self, name: &str) -> bool;

    /// Where a file physically is, for a complaint that has to name it.
    ///
    /// A relative path is ambiguous the moment two roots are layered, and "which
    /// file did you mean" is the one thing such a message must not leave open.
    /// Packs compiled into the binary have no path at all, which is why this can
    /// answer nothing.
    fn locate(&self, _relative_path: &str) -> Option<String> {
        None
    }

    /// The folder on disk, for whoever needs more of it than its packs.
    fn folder(&self) -> Option<&Path> {
        None
    }

    /// The packs that came with this build, whose files stand where their addresses say.
    ///
    /// Never the folder `TDCV2_PACKS` names: that one is somebody's own, and its headers are read
    /// like any other's.
    fn is_shipped(&self) -> bool {
        false
    }

    fn describe(&self) -> String;
}

/// One folder of packs.
#[derive(Debug)]
pub struct DirectorySource {
    root: PathBuf,
}

impl DirectorySource {
    pub fn new(root: impl Into<PathBuf>) -> Self {
        Self { root: root.into() }
    }

    fn resolve(&self, relative_path: &str) -> PathBuf {
        let mut path = self.root.clone();
        for segment in relative_path.split('/') {
            path.push(segment);
        }
        path
    }

    /// Whether every part of a path that exists is written as the folder writes it.
    ///
    /// macOS and Windows open `lastName.txt` when asked for `lastname.txt` and Linux does not, so an
    /// address would be right on one machine and unknown on another.
    fn spelled(&self, relative_path: &str) -> bool {
        let mut folder = self.root.clone();
        relative_path.split('/').all(|part| {
            let listed = std::fs::read_dir(&folder)
                .is_ok_and(|entries| entries.flatten().any(|entry| entry.file_name() == part));
            folder.push(part);
            listed
        })
    }
}

impl PackSource for DirectorySource {
    fn has(&self, relative_path: &str) -> bool {
        self.resolve(relative_path).is_file() && self.spelled(relative_path)
    }

    fn list_top_level_names(&self) -> Vec<String> {
        // One readdir, not the whole walk `list_files` does.
        let Ok(entries) = std::fs::read_dir(&self.root) else {
            return Vec::new();
        };
        let mut out: Vec<String> = entries
            .flatten()
            .filter(|e| e.path().is_dir())
            .map(|e| e.file_name().to_string_lossy().to_string())
            .filter(|name| !is_ignored_entry(name))
            .collect();
        out.sort();
        out
    }

    fn read_lines(&self, relative_path: &str) -> Option<Vec<String>> {
        let text = std::fs::read_to_string(self.resolve(relative_path)).ok()?;
        // `lines()` drops a trailing newline and splits on \n, treating \r\n as
        // a line too — the same shape `File.ReadAllLines` gives the other four.
        Some(text.lines().map(str::to_string).collect())
    }

    fn list_files(&self) -> Vec<String> {
        fn walk(dir: &std::path::Path, prefix: &str, out: &mut Vec<String>) {
            let Ok(entries) = std::fs::read_dir(dir) else {
                return;
            };
            for entry in entries.flatten() {
                let name = entry.file_name().to_string_lossy().to_string();
                if is_ignored_entry(&name) {
                    continue;
                }
                let relative = if prefix.is_empty() {
                    name.clone()
                } else {
                    format!("{prefix}/{name}")
                };
                if entry.path().is_dir() {
                    walk(&entry.path(), &relative, out);
                } else if is_pack_file(&name) {
                    out.push(relative);
                }
            }
        }
        let mut out = Vec::new();
        walk(&self.root, "", &mut out);
        out.sort();
        out
    }

    fn has_top_level(&self, name: &str) -> bool {
        self.root.join(name).is_dir() && self.spelled(name)
    }

    fn has_country(&self, name: &str) -> bool {
        self.root.join("countries").join(name).is_dir()
            && self.spelled(&format!("countries/{name}"))
    }

    fn locate(&self, relative_path: &str) -> Option<String> {
        let path = self.resolve(relative_path);
        path.is_file()
            .then(|| crate::generators::file::normalize(&path))
    }

    fn folder(&self) -> Option<&Path> {
        Some(&self.root)
    }

    fn is_shipped(&self) -> bool {
        // Asked of the disk, so that two spellings of one folder are one folder.
        source_checkout_packs(Path::new(env!("CARGO_MANIFEST_DIR"))).is_some_and(|shipped| {
            shipped == self.root
                || matches!(
                    (shipped.canonicalize(), self.root.canonicalize()),
                    (Ok(ours), Ok(theirs)) if ours == theirs
                )
        })
    }

    fn describe(&self) -> String {
        self.root.display().to_string()
    }
}

/// The starter packs compiled into the binary.
///
/// A published crate is a tarball with nothing above it, so walking up from
/// `CARGO_MANIFEST_DIR` — which is how [`discover_root`] finds the repository's
/// `data/packs` — cannot work in `~/.cargo/registry`. Embedding is the only
/// shape that survives `cargo install`: the files are read by `include_str!` at
/// compile time, so the program needs nothing beside it at run time.
///
/// Empty in a checkout, where the real `data/packs` is on disk and reading it
/// from there is what keeps all five implementations looking at the same bytes.
/// [`is_empty`](Self::is_empty) is how a caller tells the two apart.
#[derive(Debug)]
pub struct EmbeddedSource;

impl EmbeddedSource {
    pub fn new() -> Self {
        Self
    }

    /// Whether anything was embedded — false in a checkout.
    ///
    /// Clippy sees a `const` empty slice and calls this always true, which it is
    /// — in a CHECKOUT. `bundle-packs.mjs add` rewrites the table before the
    /// crate is packaged, and in the published crate the same expression is
    /// always false. That is the one fact about this file worth keeping.
    #[allow(clippy::const_is_empty)]
    pub fn is_empty() -> bool {
        super::bundled_files::FILES.is_empty()
    }

    fn find(relative_path: &str) -> Option<&'static str> {
        super::bundled_files::FILES
            .iter()
            .find(|(path, _)| *path == relative_path)
            .map(|(_, text)| *text)
    }
}

impl Default for EmbeddedSource {
    fn default() -> Self {
        Self::new()
    }
}

impl PackSource for EmbeddedSource {
    fn has(&self, relative_path: &str) -> bool {
        Self::find(relative_path).is_some()
    }

    fn list_top_level_names(&self) -> Vec<String> {
        // Computed once: the embedded list never changes, and a DataPacks is
        // constructed often.
        static NAMES: std::sync::OnceLock<Vec<String>> = std::sync::OnceLock::new();
        NAMES
            .get_or_init(|| {
                let mut out: Vec<String> = Vec::new();
                for (path, _) in super::bundled_files::FILES {
                    if let Some(first) = path.split('/').next() {
                        if !first.is_empty() && !out.iter().any(|x| x == first) {
                            out.push(first.to_string());
                        }
                    }
                }
                out
            })
            .clone()
    }

    fn read_lines(&self, relative_path: &str) -> Option<Vec<String>> {
        // Split the same way DirectorySource does, so an embedded pack and a
        // pack on disk give the identical list of values — including the
        // trailing-newline and \r\n rules the other four implementations follow.
        Some(
            Self::find(relative_path)?
                .lines()
                .map(str::to_string)
                .collect(),
        )
    }

    fn list_files(&self) -> Vec<String> {
        let mut out: Vec<String> = super::bundled_files::FILES
            .iter()
            .map(|(path, _)| (*path).to_string())
            .collect();
        out.sort();
        out
    }

    fn has_top_level(&self, name: &str) -> bool {
        let prefix = format!("{name}/");
        super::bundled_files::FILES
            .iter()
            .any(|(path, _)| path.starts_with(&prefix))
    }

    fn has_country(&self, name: &str) -> bool {
        let prefix = format!("countries/{name}/");
        super::bundled_files::FILES
            .iter()
            .any(|(path, _)| path.starts_with(&prefix))
    }

    fn is_shipped(&self) -> bool {
        true
    }

    fn describe(&self) -> String {
        format!(
            "the {} packs built into this binary",
            super::bundled_files::FILES.len()
        )
    }
}

/// Where a run's packs come from before any config or command line adds to them:
/// `TDCV2_PACKS` if it names a folder, then the source checkout this build came
/// from. `None` leaves the starter set compiled into the binary to answer.
///
/// The same two questions, in the same order, in all five implementations.
pub fn discover_root() -> Option<PathBuf> {
    if let Ok(from_env) = std::env::var("TDCV2_PACKS") {
        let path = PathBuf::from(&from_env);
        if path.is_dir() {
            return Some(path);
        }
    }

    source_checkout_packs(Path::new(env!("CARGO_MANIFEST_DIR")))
}

/// `<repo>/data/packs`, if this build came from a TDC source checkout.
///
/// In a checkout that folder is the copy every implementation reads and the one a
/// contributor edits, so finding it is what keeps all five seeing the same data
/// rather than five copies free to drift.
///
/// Walking up for a bare `data/packs` is not enough: the name is ordinary enough
/// that an unrelated folder above an installed crate could answer, and then the
/// same config would read different data depending on where the user happened to
/// install it. A directory only counts when it ALSO holds
/// `fixtures/cross-language` — the folder holding the contract all five
/// implementations are tested against, which exists in this repository and
/// nowhere else.
pub fn source_checkout_packs(start_from: &Path) -> Option<PathBuf> {
    let mut dir: Option<&Path> = Some(start_from);
    while let Some(current) = dir {
        if current.join("fixtures").join("cross-language").is_dir() {
            let candidate = current.join("data").join("packs");
            if candidate.is_dir() {
                return Some(candidate);
            }
        }
        dir = current.parent();
    }
    None
}
