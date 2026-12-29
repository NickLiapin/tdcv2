//! One pack folder, asked by address: which file answers, and what is wrong with the folder.
//!
//! The packs this build ships are never scanned. A test holds each of them to its path, there are
//! thirty-three thousand, and a run asks for a handful, so an address is turned back into a path.
//!
//! A folder a person fills by hand is read once, whole, before the first answer, because only the
//! headers say where its files belong: `address:` puts a file anywhere, over a shipped pack too, and
//! two files may claim one address. Asking the paths first and the headers only on a miss got both
//! wrong: the shipped pack answered for the address the user had taken over, and one of two files was
//! lost without a word.

use std::cell::OnceCell;
use std::collections::hash_map::Entry as Slot;
use std::collections::{HashMap, HashSet};

use super::pack_file::PackFile;
use super::source::PackSource;
use super::{installed_bundles, locales};
use crate::errors::Diagnostic;
use crate::parser::lexer::Pos;

/// The extensions a dotted address is tried against in a shipped folder. The reference walks a
/// folder in order, so of two files that differ by the extension it names the `.tdc` first.
const EXTENSIONS: [&str; 2] = [".tdc", ".txt"];

/// The file at an address.
#[derive(Clone, Debug)]
pub(super) struct Placed {
    /// Its path inside the folder.
    pub file: String,
    /// What is in it, when the scan had to look.
    pub read: Option<PackFile>,
    /// Why no single file answers for the address.
    pub unusable: Option<String>,
}

#[derive(Default)]
struct Index {
    files: HashMap<String, Placed>,
    heads: HashSet<String>,
    problems: Vec<Diagnostic>,
}

pub(super) struct PackLayer {
    source: Box<dyn PackSource + Send + Sync>,
    shipped: bool,
    index: OnceCell<Index>,
}

impl PackLayer {
    pub fn new(source: Box<dyn PackSource + Send + Sync>) -> Self {
        Self {
            shipped: source.is_shipped(),
            source,
            index: OnceCell::new(),
        }
    }

    pub fn source(&self) -> &(dyn PackSource + Send + Sync) {
        &*self.source
    }

    /// What the scan has to say about files nothing can reach. Empty for a shipped folder.
    pub fn problems(&self) -> &[Diagnostic] {
        if self.shipped {
            &[]
        } else {
            &self.index().problems
        }
    }

    /// Does an address beginning with this segment belong to a namespace of this folder?
    pub fn opens(&self, head: &str) -> bool {
        if self.shipped {
            self.source.has_top_level(head) || self.source.has_country(head)
        } else {
            self.index().heads.contains(head)
        }
    }

    pub fn find(&self, address: &str) -> Option<Placed> {
        if !self.shipped {
            return self.index().files.get(address).cloned();
        }
        let path = address.replace('.', "/");
        let mut files = [format!("countries/{path}"), path]
            .into_iter()
            .flat_map(|path| EXTENSIONS.map(|extension| format!("{path}{extension}")))
            .filter(|file| address_of(file) == address && self.source.has(file));
        let file = files.next()?;
        let unusable = files
            .next()
            .map(|second| self.duplicate(address, &file, &second));
        Some(Placed {
            file,
            read: None,
            unusable,
        })
    }

    /// Every address this folder answers to, in no particular order.
    pub fn addresses(&self) -> Vec<String> {
        if self.shipped {
            self.source
                .list_files()
                .iter()
                .map(|file| address_of(file))
                .collect()
        } else {
            self.index().files.keys().cloned().collect()
        }
    }

    /// Where a file is on disk when the source can say, and its relative path when it cannot.
    pub fn locate(&self, file: &str) -> String {
        self.source.locate(file).unwrap_or_else(|| file.to_string())
    }

    fn index(&self) -> &Index {
        self.index.get_or_init(|| self.scan())
    }

    fn scan(&self) -> Index {
        let trusted = self
            .source
            .folder()
            .map(installed_bundles::placed_by_path)
            .unwrap_or_default();
        let mut index = Index::default();
        for file in self.source.list_files() {
            let path = address_of(&file);
            let (address, read) = if trusted.contains(&file) {
                (path, None)
            } else {
                let Some(lines) = self.source.read_lines(&file) else {
                    index.problems.push(self.broken(
                        format!("cannot read data-pack file \"{}\"", self.locate(&file)),
                        &file,
                    ));
                    continue;
                };
                let read = PackFile::parse(&lines);
                match self.place(&file, path, &read) {
                    Ok(address) => (address, Some(read)),
                    Err(problem) => {
                        index.problems.extend(problem);
                        continue;
                    }
                }
            };
            match index.files.entry(address) {
                Slot::Vacant(free) => {
                    free.insert(Placed {
                        file,
                        read,
                        unusable: None,
                    });
                }
                // Neither file answers for the address: picking one would make the other dead weight
                // its author cannot see.
                Slot::Occupied(mut taken) if taken.get().unusable.is_none() => {
                    let sentence = self.duplicate(taken.key(), &taken.get().file, &file);
                    taken.get_mut().unusable = Some(sentence);
                }
                Slot::Occupied(_) => {}
            }
        }
        index.heads = index
            .files
            .keys()
            .map(|address| head_of(address).to_string())
            .collect();
        index
    }

    /// The address of a file whose header has been read, or what to say about one that has none —
    /// which for a file with no header is nothing: it is probably a raw `@data` source that happens
    /// to stand in a pack folder, not a pack somebody meant to publish.
    ///
    /// An `address:` is the author's to choose and always wins. Without it the folder decides: any
    /// folder opens a namespace, as `countries/` does for the ones below it. A `locale:` on a file
    /// that stands under no locale puts it under that one, which is how somebody keeps a flat folder
    /// of their own lists.
    fn place(
        &self,
        file: &str,
        path: String,
        read: &PackFile,
    ) -> Result<String, Option<Diagnostic>> {
        if let Some(declared) = read.key("address") {
            if !declared.is_empty() {
                return Ok(declared.to_string());
            }
            return Err(Some(self.broken(
                format!(
                    "data-pack file \"{}\" resolves to an empty address",
                    self.locate(file)
                ),
                file,
            )));
        }
        if locales::opens(head_of(&path)) || file.starts_with("countries/") {
            return Ok(path);
        }
        if let Some(locale) = read.key("locale").filter(|l| locales::is_canonical(l)) {
            return Ok(format!("{locale}.{path}"));
        }
        if file.contains('/') {
            return Ok(path);
        }
        Err(read.has_header.then(|| {
            Diagnostic::warning(
                "TDC171",
                format!(
                    "data-pack file \"{}\" is not addressable: \"{path}\" does not match where \
                     the file is, and its first segment is not a known locale. A folder opens a \
                     namespace of its own — move the file into one, or give it an `address:` or a \
                     `locale:` that says where it belongs.",
                    self.locate(file)
                ),
                &format!("Data pack file: {}", self.locate(file)),
                Pos { line: 1, column: 0 },
            )
        }))
    }

    fn broken(&self, message: String, file: &str) -> Diagnostic {
        Diagnostic::error(
            "TDC170",
            message,
            &format!("Data pack file: {}", self.locate(file)),
            Pos { line: 1, column: 0 },
        )
    }

    fn duplicate(&self, address: &str, first: &str, second: &str) -> String {
        format!(
            "duplicate data-pack address \"{address}\" declared by both \"{}\" and \"{}\" — \
             rename or move one",
            self.locate(first),
            self.locate(second)
        )
    }
}

/// The first segment of an address.
pub(super) fn head_of(address: &str) -> &str {
    address.split('.').next().unwrap_or("")
}

/// The address a path gives: folders are dotted segments, the extension is no part of it, and
/// neither is the `countries/` grouping.
fn address_of(file: &str) -> String {
    let name = file.rfind('/').map_or(0, |slash| slash + 1);
    let end = file[name..]
        .rfind('.')
        .filter(|&dot| dot > 0)
        .map_or(file.len(), |dot| name + dot);
    let address = file[..end].replace('/', ".");
    match address.strip_prefix("countries.") {
        Some(rest) => rest.to_string(),
        None => address,
    }
}
