//! Makes what a run draws from out of one pack file: a list, a weighted list, or a generator.
//!
//! Whatever is wrong with the file goes on the entry, as the sentence the config that asks for the
//! address is told, in the words the reference uses.

use std::collections::BTreeMap;
use std::path::Path;
use std::sync::Arc;

use super::header_fault::{header_fault, weighted_flag};
use super::pack_body::PackBody;
use super::pack_file::PackFile;
use super::pack_layer::{PackLayer, Placed};
use super::Entry;
use crate::distribution::deck::decimal_weights;
use crate::engine::EngineError;
use crate::format::plain_text::{read_utf8, Unread};
use crate::format::whitespace::trim;
use crate::format::whitespace::Trimmed;
use crate::generators::file;
use crate::numbers::plain_number;

pub(super) fn read(layer: &PackLayer, address: &str, placed: Placed) -> Entry {
    match contents(layer, address, placed) {
        Ok(entry) => entry,
        Err(sentence) => Entry {
            address: address.to_string(),
            unusable: Some(sentence),
            ..Entry::default()
        },
    }
}

fn contents(layer: &PackLayer, address: &str, placed: Placed) -> Result<Entry, String> {
    if let Some(sentence) = placed.unusable {
        return Err(sentence);
    }
    let path = layer.locate(&placed.file);
    let read = match placed.read {
        Some(read) => read,
        None => {
            let bytes = layer
                .source()
                .read_bytes(&placed.file)
                .ok_or_else(|| format!("cannot read data-pack file \"{path}\""))?;
            let read = PackFile::parse(bytes);
            // Its address came from its path, unread. A header that names another one would have been
            // obeyed in a folder somebody fills by hand.
            if let Some(declared) = read.key("address").filter(|declared| *declared != address) {
                return Err(format!(
                    "data-pack file \"{path}\" is found at \"{address}\" but its header says \
                     \"address: {declared}\" — in an installed pack a file sits where its address \
                     says"
                ));
            }
            read
        }
    };
    if let Some(sentence) = header_fault(&path, &read) {
        return Err(sentence);
    }
    let entry = if read.key("generator").is_some() {
        return generator(address, &path, &read);
    } else if read.key("file").is_some() {
        external(address, &path, &read)?
    } else if weighted_flag(read.key("weighted")) == Some(true) {
        weighted(address, &path, &read)?
    } else {
        Entry {
            address: address.to_string(),
            values: Arc::new(read.values),
            ..Entry::default()
        }
    };
    if entry.values.is_empty() {
        return Err(format!(
            "data-pack address \"{address}\" ({path}) has no values"
        ));
    }
    Ok(entry)
}

fn generator(address: &str, path: &str, read: &PackFile) -> Result<Entry, String> {
    let named = format!("generator \"{address}\" ({path})");
    let text = read.values.join("\n");
    if text.is_empty() {
        return Err(format!("{named} has an empty body"));
    }
    let body = PackBody::read(&text, read.key("inject"))
        .map_err(|sentence| format!("{named}: {sentence}"))?;
    Ok(Entry {
        address: address.to_string(),
        file: path.to_string(),
        generator: Some(text),
        body: Some(body),
        ..Entry::default()
    })
}

/// `file:` — the values stand in a file of their own beside the pack, a list or one column of a
/// table, with `weight:` naming the column of counts.
fn external(address: &str, path: &str, read: &PackFile) -> Result<Entry, String> {
    let beside = Path::new(path).parent().unwrap_or(Path::new(""));
    let source = file::normalize(&beside.join(read.key("file").unwrap_or("")));
    let mut attrs: BTreeMap<String, String> = ["column", "header", "delimiter"]
        .into_iter()
        .filter_map(|key| Some((key.to_string(), read.key(key)?.to_string())))
        .collect();
    // What the reader itself says is worth passing on. What the operating system says is worded by
    // the platform, and adds nothing to "unreadable".
    let unreadable = |said: String| {
        format!("data-pack file \"{path}\" references unreadable data file \"{source}\"{said}")
    };
    let content = read_utf8(&source).map_err(|e| {
        unreadable(match e {
            Unread::NotUtf8(why) => format!(": file generator: {why}"),
            Unread::Io(_) => String::new(),
        })
    })?;
    let explain = |error: EngineError| unreadable(format!(": {error}"));
    let mut entry = Entry {
        address: address.to_string(),
        ..Entry::default()
    };
    match read
        .key("weight")
        .filter(|weight| !weight.trimmed().is_empty())
    {
        None => {
            entry.values = Arc::new(file::values_of(&content, &attrs, &source).map_err(explain)?);
        }
        Some(weight) => {
            attrs.insert("weight".to_string(), weight.trimmed().to_string());
            let table = file::weighted_values_of(&content, &attrs, &source).map_err(explain)?;
            entry.values = Arc::new(table.values);
            entry.percents = Some(table.percents);
            entry.weights = Some(Arc::from(table.weights));
        }
    }
    Ok(entry)
}

/// `weighted: true` — each line is a value, a delimiter and a count.
///
/// Cut at the LAST delimiter, so a value may hold one. An empty count is refused and not taken for a
/// zero, which would delete the value without a word; a written 0 means "never drawn", and census
/// files are full of them.
fn weighted(address: &str, path: &str, read: &PackFile) -> Result<Entry, String> {
    let named = format!("weighted pack \"{address}\" ({path})");
    let delimiter = file::parse_delimiter(read.key("delimiter")).map_err(|_| {
        format!(
            "{named}: delimiter \"{}\" must be one character or an alias (comma, semicolon, tab, \
             pipe)",
            read.key("delimiter").unwrap_or("")
        )
    })?;
    let shown = match delimiter {
        '\t' => "tab".to_string(),
        other => other.to_string(),
    };
    let mut values = Vec::with_capacity(read.values.len());
    let mut counts: Vec<f64> = Vec::with_capacity(read.values.len());
    for line in &read.values {
        let Some((value, raw)) = line.rsplit_once(delimiter) else {
            return Err(format!(
                "{named}: line \"{line}\" has no \"{shown}count\" — each line of a weighted pack \
                 is \"value{shown}count\""
            ));
        };
        let (value, raw) = (trim(value), trim(raw));
        if value.is_empty() {
            continue;
        }
        if raw.is_empty() {
            return Err(format!(
                "{named}: value \"{value}\" has an empty count — write 0 to exclude it, or give a \
                 number"
            ));
        }
        let weight = plain_number(raw).unwrap_or(f64::NAN);
        if !weight.is_finite() || weight < 0.0 {
            return Err(format!(
                "{named}: count \"{raw}\" for \"{value}\" is not a non-negative number"
            ));
        }
        if weight == 0.0 {
            continue;
        }
        values.push(value.to_string());
        counts.push(weight);
    }
    if values.is_empty() {
        return Err(format!("{named} has no values with a positive count"));
    }
    let total: f64 = counts.iter().sum();
    Ok(Entry {
        address: address.to_string(),
        values: Arc::new(values),
        // Written exactly as the reference computes it: another order of these operations changes the
        // last bits of the double, which moves a bound a weighted pick compares against. The deck
        // deals the counts AS WRITTEN: a percent is a rounded quotient, and its integer form would
        // change the window a pack's shares are exact in.
        percents: Some(counts.iter().map(|count| (count / total) * 100.0).collect()),
        weights: Some(decimal_weights(&counts).into()),
        ..Entry::default()
    })
}
