//! The date words each locale ships — `DATE_LOCALE.json` beside its name lists.
//!
//! Months (with the in-a-date form every shipped file carries), weekdays, and the `L`/`LL` layouts.
//! `LLL`/`LLLL` are taken when the file writes them and derived otherwise — `LL` plus the time, the
//! weekday in front — because a derived long form in the right language beats a fully English date.

use std::collections::BTreeSet;
use std::sync::{Mutex, OnceLock};

use super::pack_layer::PackLayer;
use crate::date::locales::{register_fault, register_pack_locale, PackDateLocale};
use crate::format::plain_text::{not_utf8, plain_text};
use crate::json::Value;

/// What is wrong with a file is kept for a date that needs its table. Said here, while the packs are
/// listed, it would stop runs that print no date at all.
pub(super) fn register(layers: &[PackLayer], described: String) {
    // Once per SOURCE IDENTITY, not per construction: tests build thousands of
    // `DataPacks` over the same folder, and re-reading seventy files each time
    // is what turned a three-minute suite into twenty-five.
    static DONE: OnceLock<Mutex<BTreeSet<String>>> = OnceLock::new();
    let done = DONE.get_or_init(|| Mutex::new(BTreeSet::new()));
    if !done.lock().expect("date-locale sources").insert(described) {
        return;
    }
    let names: BTreeSet<String> = layers
        .iter()
        .flat_map(|layer| layer.source().list_top_level_names())
        .collect();
    for name in names {
        let file = format!("{name}/DATE_LOCALE.json");
        // The last folder that ships the table wins, as it does for a pack.
        let Some(layer) = layers.iter().rev().find(|layer| layer.source().has(&file)) else {
            continue;
        };
        let Some(bytes) = layer.source().read_bytes(&file) else {
            continue;
        };
        let hash = bytes.iter().fold(1469598103934665603_u64, |hash, byte| {
            (hash ^ u64::from(*byte)).wrapping_mul(1099511628211)
        });
        match table(bytes, &layer.locate(&file)) {
            Ok(table) => register_pack_locale(&name, hash, table),
            Err(sentence) => register_fault(&name, sentence),
        }
    }
}

/// The table, or the sentence about what is wrong with the file.
fn table(bytes: Vec<u8>, path: &str) -> Result<PackDateLocale, String> {
    let text = String::from_utf8(bytes)
        .map(plain_text)
        .map_err(|_| format!("data-pack file {}", not_utf8(path)))?;
    let table = crate::json::parse(&text)
        .map_err(|_| format!("data-pack file \"{path}\" is not valid JSON"))?;
    let lacks = |what: String| format!("data-pack file \"{path}\" has no {what}");
    let layout = |key: &str| table.get("formats")?.get(key)?.as_str().map(str::to_string);
    let required =
        |key: &str| layout(key).ok_or_else(|| lacks(format!("\"{key}\" in \"formats\"")));

    let months = names(&table, "months").map_err(lacks)?;
    let months_short = names(&table, "monthsShort").map_err(lacks)?;
    let weekdays = names(&table, "weekdays").map_err(lacks)?;
    let weekdays_short = names(&table, "weekdaysShort").map_err(lacks)?;
    let months_in_date = match table.get("monthsInDate") {
        Some(_) => Some(names(&table, "monthsInDate").map_err(lacks)?),
        None => None,
    };
    let (l, ll) = (required("L")?, required("LL")?);
    let lll = layout("LLL").unwrap_or_else(|| format!("{ll} HH:mm"));
    let llll = layout("LLLL").unwrap_or_else(|| format!("dddd, {ll} HH:mm"));
    Ok(PackDateLocale {
        months,
        months_in_date,
        months_short,
        weekdays,
        weekdays_short,
        formats: [l, ll, lll, llll],
    })
}

/// A list of exactly as many names as the table needs, or what to say is missing.
fn names<const N: usize>(table: &Value, key: &str) -> Result<[String; N], String> {
    table
        .get(key)
        .and_then(Value::as_array)
        .and_then(|values| {
            let texts: Option<Vec<String>> = values
                .iter()
                .map(|value| value.as_str().map(str::to_string))
                .collect();
            texts?.try_into().ok()
        })
        .ok_or_else(|| format!("list of {N} names in \"{key}\""))
}
