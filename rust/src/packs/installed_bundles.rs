//! Which files of a pack folder have the address their path says, so that the scan has nothing to
//! read in them.
//!
//! A header may give a file any address, and in a folder a person fills by hand it often does. A
//! bundle `tdcv2 pack add` unpacked never does that: it is made of the packs this build ships. The
//! books it keeps, `.tdcv2-installed.json`, say which bundle owns which paths and how many files it
//! had. A bundle with another number of files has been added to or edited by hand, so all of it is
//! read the way a hand-filled folder is.

use std::collections::{HashMap, HashSet};
use std::path::Path;

use super::{locales, store::INSTALLED_FILE};
use crate::json::{self, Value};

struct Bundle {
    paths: Vec<String>,
    files: usize,
}

/// The files of a folder that need no reading to know their address.
pub(super) fn placed_by_path(root: &Path) -> HashSet<String> {
    let bundles = read(&root.join(INSTALLED_FILE));
    let owner_of: HashMap<&str, usize> = bundles
        .iter()
        .enumerate()
        .flat_map(|(at, bundle)| bundle.paths.iter().map(move |path| (path.as_str(), at)))
        .collect();
    if owner_of.is_empty() {
        return HashSet::new();
    }
    let mut found: Vec<Vec<String>> = bundles.iter().map(|_| Vec::new()).collect();
    walk(root, "", &mut |file| {
        if let Some(owner) = owner_above(&file, &owner_of) {
            found[owner].push(file);
        }
    });
    bundles
        .iter()
        .zip(found)
        .filter(|(bundle, mine)| mine.len() == bundle.files)
        .flat_map(|(_, mine)| mine)
        .filter(|file| is_placed(file))
        .collect()
}

/// Every file that is not hidden, whatever its name: a bundle counts its LICENSE too.
fn walk(dir: &Path, prefix: &str, each: &mut dyn FnMut(String)) {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let name = entry.file_name().to_string_lossy().to_string();
        if name.starts_with('.') {
            continue;
        }
        let path = entry.path();
        if path.is_dir() {
            walk(&path, &format!("{prefix}{name}/"), each);
        } else {
            each(format!("{prefix}{name}"));
        }
    }
}

/// Under a locale, a reserved root or a country: the places a path alone gives an address.
fn is_placed(file: &str) -> bool {
    let parts: Vec<&str> = file.split('/').collect();
    if parts[0] == "countries" {
        parts.len() > 2
    } else {
        parts.len() > 1 && locales::opens(parts[0])
    }
}

/// The bundle owning a file: owned paths are files or folders, so the file, then each folder.
fn owner_above(file: &str, owner_of: &HashMap<&str, usize>) -> Option<usize> {
    let mut path = file;
    loop {
        if let Some(owner) = owner_of.get(path) {
            return Some(*owner);
        }
        path = &path[..path.rfind('/')?];
    }
}

/// The bundles the books list, or none. Broken books are the pack commands' to complain about; here
/// they only mean that every file is read during the scan.
fn read(books: &Path) -> Vec<Bundle> {
    let Some(document) = std::fs::read_to_string(books)
        .ok()
        .and_then(|text| json::parse(&text).ok())
    else {
        return Vec::new();
    };
    let listed = document.get("bundles").and_then(Value::as_array);
    listed
        .unwrap_or_default()
        .iter()
        .filter_map(|bundle| {
            let paths = bundle.get("paths")?.as_array()?;
            Some(Bundle {
                paths: paths
                    .iter()
                    .map(|path| path.as_str().map(str::to_string))
                    .collect::<Option<Vec<String>>>()?,
                files: usize::try_from(bundle.get("files")?.as_i64()?).ok()?,
            })
        })
        .collect()
}
