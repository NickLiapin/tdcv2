//! `<gen type="file" src="./products.txt"/>` — values from the user's own file.
//!
//! Two shapes. A plain list is one value per line, blanks skipped. With
//! `column=` the file is read as CSV and one column is taken from it — by header
//! name, or by 1-based position when the column is written as a number.
//!
//! This is how a run gets the real thing: the actual product catalogue, the
//! actual list of branch codes. Generated data is only as convincing as the
//! vocabulary it draws from, and no bundled pack knows one particular company's
//! part numbers.

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

use crate::engine::{invalid, EngineResult};
use crate::format::plain_text::{read_utf8, Unread};
use crate::format::whitespace::trim;
use crate::format::whitespace::Trimmed;

/// The prefix that says "look in the configured data folders, not next to the
/// config".
pub const DATA_ALIAS: &str = "@data/";

/// Values and their shares, when `weight="countColumn"` names a second column.
///
/// Without it a list is drawn uniformly, so `Smith` and `Zabrowski` turn up
/// equally often. Real distributions are never flat — the commonest surnames
/// cover a large part of a population and the tail is vanishingly rare — and
/// flattening that is the first thing anyone looking at the data notices.
///
/// The shares are honoured exactly, through the same apportionment `percent=`
/// uses: weights of 20000 and 10000 over 30000 rows give precisely 20000 and
/// 10000, not "about twice as many". A weight is a raw count, not a percentage,
/// because census and registry files publish counts and normalising them by hand
/// is a pointless invitation to arithmetic errors.
#[derive(Clone, Debug)]
pub struct Weighted {
    pub values: Vec<String>,
    /// Share of the total, in percent — what a weighted per-row pick reads.
    pub percents: Vec<f64>,
    /// The weights as exact integers, for the deck a column is dealt from: the cells themselves
    /// when they are whole counts, scaled by one common power of ten when they are decimals.
    pub weights: Vec<u64>,
}

/// A CSV read as whole rows, for `row="key"`.
///
/// Several sequences naming the same key read different columns of the *same*
/// row, so a generated city and its postcode come from one real record rather
/// than from two unrelated ones. Without it, drawing a city and a postcode
/// independently produces pairs that no validator and no human would accept.
#[derive(Clone, Debug)]
pub struct RowSource {
    pub rows: Vec<Vec<String>>,
    pub header: Vec<String>,
    pub column_index: usize,
    /// Two sequences on one key must be reading one file; this identifies which.
    pub source_key: String,
}

/// `None` when the generator is not weighted, which is the ordinary case.
pub fn load_weighted(
    attrs: &BTreeMap<String, String>,
    base_dir: Option<&str>,
    roots: &[String],
) -> EngineResult<Option<Weighted>> {
    let Some(weight_column) = trim_to_none(attrs.get("weight")) else {
        return Ok(None);
    };
    if trim_to_none(attrs.get("column")).is_none() {
        return invalid(&format!(
            "file generator: weight=\"{weight_column}\" needs a \"column\" to weight"
        ));
    }
    let path = resolve(
        attrs.get("src").map_or("", |s| s.trimmed()),
        base_dir,
        roots,
    )?;
    weighted_values_of(&read(&path)?, attrs, &path).map(Some)
}

/// The values and shares of a table already read: what `weight=` takes, and what a pack whose
/// header names `file:`, `column:` and `weight:` takes.
pub(crate) fn weighted_values_of(
    content: &str,
    attrs: &BTreeMap<String, String>,
    path: &str,
) -> EngineResult<Weighted> {
    let weight_column = trim_to_none(attrs.get("weight")).unwrap_or_default();
    let Some(column) = trim_to_none(attrs.get("column")) else {
        return invalid("file generator: CSV column must be provided");
    };
    let delimiter = parse_delimiter(attrs.get("delimiter").map(String::as_str))?;
    let rows = non_blank_rows(content, delimiter)?;
    if rows.is_empty() {
        return invalid(&format!("file generator: CSV file at \"{path}\" is empty"));
    }

    let value_index = column_index(&rows[0], column)?;
    let weight_index = column_index(&rows[0], weight_column)?;
    if weight_index == value_index {
        return invalid(&format!(
            "file generator: weight column \"{weight_column}\" is the same column as the values"
        ));
    }

    let mut values = Vec::new();
    let mut counts: Vec<f64> = Vec::new();
    let mut total = 0.0;
    let first = usize::from(skips_header(attrs, column)?);
    for (position, row) in rows.iter().skip(first).enumerate() {
        let value = cell(row, value_index);
        // The same refusal the plain path makes, for the same reason.
        if value.is_empty() {
            return invalid(&format!(
                "file generator: column \"{column}\" is empty on value row {} — a blank cell \
                 would drop that row from the values and quietly change the proportions. Fill it \
                 in, remove the row, or point column= at a complete column",
                position + 1
            ));
        }
        let weight = parse_weight(&cell(row, weight_index), &value, weight_column)?;
        // A zero weight means never drawn, so carrying it costs memory and buys
        // nothing.
        if weight == 0.0 {
            continue;
        }
        values.push(value);
        counts.push(weight);
        total += weight;
    }

    if values.is_empty() {
        return invalid(&format!(
            "file generator: no values with a positive weight in column \"{weight_column}\""
        ));
    }
    Ok(Weighted {
        values,
        percents: counts.iter().map(|c| c / total * 100.0).collect(),
        weights: crate::distribution::deck::decimal_weights(&counts),
    })
}

/// A named column implies a header row; a numbered one only skips it when told to, because a file of
/// pure data has no header to skip.
fn skips_header(attrs: &BTreeMap<String, String>, column: &str) -> EngineResult<bool> {
    Ok(parse_header_flag(attrs.get("header"))? || !is_numbered(column))
}

pub fn load_rows(
    attrs: &BTreeMap<String, String>,
    base_dir: Option<&str>,
    roots: &[String],
) -> EngineResult<RowSource> {
    let Some(column) = trim_to_none(attrs.get("column")) else {
        return invalid("sequence: row-linked file generator requires a CSV \"column\" attribute");
    };

    let src = attrs.get("src").map_or("", |s| s.trimmed()).to_string();
    let path = resolve(&src, base_dir, roots)?;
    let delimiter = parse_delimiter(attrs.get("delimiter").map(String::as_str))?;

    let all = non_blank_rows(&read(&path)?, delimiter)?;
    if all.is_empty() {
        return invalid(&format!("file generator: CSV file at \"{src}\" is empty"));
    }

    let index = column_index(&all[0], column)?;
    let skip_header = skips_header(attrs, column)?;
    let rows: Vec<Vec<String>> = if skip_header {
        all[1..].to_vec()
    } else {
        all.clone()
    };

    if rows.is_empty() {
        return invalid(&format!(
            "file generator: CSV file at \"{src}\" has no data rows"
        ));
    }
    if !rows.iter().any(|row| !cell(row, index).is_empty()) {
        return invalid(&format!(
            "file generator: CSV column \"{column}\" at \"{src}\" has no values"
        ));
    }

    // The header is kept: `rows` may have had it stripped, so a second column
    // named later — a weight column — has to be resolved against the original.
    Ok(RowSource {
        header: all[0].clone(),
        rows,
        column_index: index,
        source_key: format!("{path}|{delimiter}|{skip_header}"),
    })
}

/// One row's cell in the linked column, trimmed and never absent.
pub fn cell_at(source: &RowSource, row_index: usize) -> String {
    source
        .rows
        .get(row_index)
        .map(|row| cell(row, source.column_index))
        .unwrap_or_default()
}

/// Row indexes drawn to the exact quota of a weight column — the row-linked
/// counterpart of [`load_weighted`], so every field on the link follows the same
/// weighted rows.
pub fn weighted_rows(
    attrs: &BTreeMap<String, String>,
    source: &RowSource,
) -> EngineResult<Option<Weighted>> {
    let Some(weight_column) = trim_to_none(attrs.get("weight")) else {
        return Ok(None);
    };
    let weight_index = column_index(&source.header, weight_column)?;
    if weight_index == source.column_index {
        return invalid(&format!(
            "file generator: weight column \"{weight_column}\" is the same column as the values"
        ));
    }

    let mut indexes = Vec::new();
    let mut counts: Vec<f64> = Vec::new();
    let mut total = 0.0;
    for (i, row) in source.rows.iter().enumerate() {
        let value = cell_at(source, i);
        if value.is_empty() {
            continue;
        }
        let weight = parse_weight(&cell(row, weight_index), &value, weight_column)?;
        if weight == 0.0 {
            continue;
        }
        indexes.push(i.to_string());
        counts.push(weight);
        total += weight;
    }

    if indexes.is_empty() {
        return invalid(&format!(
            "file generator: weight column \"{weight_column}\" has no rows with a positive weight"
        ));
    }
    Ok(Some(Weighted {
        values: indexes,
        percents: counts.iter().map(|c| c / total * 100.0).collect(),
        weights: crate::distribution::deck::decimal_weights(&counts),
    }))
}

/// The file's values in file order — what `order="sequential"` reads.
pub fn load(
    attrs: &BTreeMap<String, String>,
    base_dir: Option<&str>,
    roots: &[String],
) -> EngineResult<Vec<String>> {
    let Some(src) = trim_to_none(attrs.get("src")) else {
        return invalid("file generator: \"src\" is required");
    };

    let path = resolve(src, base_dir, roots)?;
    values_of(&read(&path)?, attrs, &path)
}

/// The values of a file already read: a list, or one column of a table.
pub(crate) fn values_of(
    content: &str,
    attrs: &BTreeMap<String, String>,
    path: &str,
) -> EngineResult<Vec<String>> {
    let column = trim_to_none(attrs.get("column"));
    if attrs.contains_key("column") && column.is_none() {
        return invalid("file generator: column must not be empty");
    }
    match column {
        None => list_values(content, parse_header_flag(attrs.get("header"))?, path),
        Some(column) => csv_column(content, column, attrs, path),
    }
}

/// The path of a `src=` written as a URL. Only `file://` is one here: `file:a.txt` is a file name.
fn file_url(src: &str) -> Option<String> {
    src.starts_with("file://")
        .then(|| crate::file_url::path_of(src))
        .flatten()
}

/// Where a `src=` points, in the order the reference implementation looks.
///
/// A plain relative path means the file next to the CONFIG, not next to whatever
/// directory the program happened to be started from — otherwise the same config
/// would work from one shell and fail from another. When it is not there, the
/// configured data folders are tried, so a config can be moved without rewriting
/// every source.
///
/// `@data/x.txt` skips the config's folder entirely and names the data folders
/// outright. That is what makes a config portable between machines whose data
/// lives in different places: the path in the config stays the same and only the
/// configured data folders differ. With no data folder configured at all the
/// alias cannot mean anything, and saying so is better than reporting a missing
/// file.
pub fn resolve(src: &str, base_dir: Option<&str>, roots: &[String]) -> EngineResult<String> {
    let text = src.trimmed();

    if let Some(path) = file_url(text) {
        return Ok(path);
    }

    if let Some(alias) = text.strip_prefix(DATA_ALIAS) {
        let alias = alias.trimmed();
        if alias.is_empty() {
            return invalid("file generator: @data source path must not be empty");
        }
        if roots.is_empty() {
            return invalid(
                "file generator: \"@data/...\" needs at least one data folder — pass a data path, \
                 or name one in tdcv2.config.json",
            );
        }
        // HIGHEST priority first — see the note on `roots` below.
        let attempts: Vec<String> = roots
            .iter()
            .rev()
            .map(|root| normalize(&Path::new(root).join(alias)))
            .collect();
        return Ok(first_readable(&attempts));
    }

    if Path::new(text).is_absolute() {
        return Ok(text.to_string());
    }

    let beside = match base_dir {
        None => text.to_string(),
        Some(dir) => normalize(&Path::new(dir).join(text)),
    };
    if Path::new(&beside).is_file() || roots.is_empty() {
        return Ok(beside);
    }

    // `roots` arrives low to high — global config, project config, `--data-path` flags —
    // because that is the order the pack loader needs, where a later root shadows an
    // earlier one. A file lookup takes the FIRST readable candidate, so reading the list as
    // given hands the answer to the LOWEST priority root: `--data-path ./private-data` to
    // shadow a checked-in fixture exited 0 and generated from the checked-in file, silently.
    let mut attempts = vec![beside];
    attempts.extend(
        roots
            .iter()
            .rev()
            .map(|root| normalize(&Path::new(root).join(text))),
    );
    Ok(first_readable(&attempts))
}

/// Every path [`resolve`] would look at, in the order it looks — for the refusal to name.
///
/// "Paths are relative to the config file's own folder" is advice; the paths actually tried are
/// an answer. A reader whose data path was not picked up cannot tell the two apart until the
/// message names what was searched.
pub fn attempts(src: &str, base_dir: Option<&str>, roots: &[String]) -> Vec<String> {
    let text = src.trimmed();
    if let Some(path) = file_url(text) {
        return vec![path];
    }
    if let Some(alias) = text.strip_prefix(DATA_ALIAS) {
        let alias = alias.trimmed();
        if alias.is_empty() {
            return Vec::new();
        }
        return roots
            .iter()
            .rev()
            .map(|root| normalize(&Path::new(root).join(alias)))
            .collect();
    }
    if Path::new(text).is_absolute() {
        return vec![text.to_string()];
    }
    // Absolute even without a config folder: the refusal names the file that was looked
    // for, and a bare relative path does not say where it was looked for.
    let beside = match base_dir {
        None => normalize(Path::new(text)),
        Some(dir) => normalize(&Path::new(dir).join(text)),
    };
    if Path::new(&beside).is_file() || roots.is_empty() {
        return vec![beside];
    }
    let mut out = vec![beside];
    out.extend(
        roots
            .iter()
            .rev()
            .map(|root| normalize(&Path::new(root).join(text))),
    );
    out
}

/// The refusal's note: what was searched, in the order it was searched.
pub fn format_attempts(paths: &[String]) -> String {
    if paths.is_empty() {
        return "No candidate paths were available.".to_string();
    }
    format!("Tried: {}", paths.join("; "))
}

/// Absolute, with `.` and `..` folded away — without touching the filesystem, so
/// a path that does not exist still normalises and the error names something
/// readable.
pub(crate) fn normalize(path: &Path) -> String {
    let absolute = if path.is_absolute() {
        path.to_path_buf()
    } else {
        std::env::current_dir()
            .unwrap_or_else(|_| PathBuf::from("."))
            .join(path)
    };

    let mut parts: Vec<std::ffi::OsString> = Vec::new();
    for part in absolute.components() {
        match part {
            std::path::Component::CurDir => {}
            std::path::Component::ParentDir => {
                if parts.len() > 1 {
                    parts.pop();
                }
            }
            other => parts.push(other.as_os_str().to_os_string()),
        }
    }
    let mut out = PathBuf::new();
    for part in parts {
        out.push(part);
    }
    out.to_string_lossy().to_string()
}

/// The first candidate that exists, or the first tried so the error names
/// something real.
fn first_readable(attempts: &[String]) -> String {
    attempts
        .iter()
        .find(|p| Path::new(p).is_file())
        .cloned()
        .unwrap_or_else(|| attempts[0].clone())
}

fn read(path: &str) -> EngineResult<String> {
    match read_utf8(path) {
        Ok(text) => Ok(text),
        Err(Unread::NotUtf8(why)) => invalid(&format!("file generator: {why}")),
        Err(Unread::Io(_)) => invalid(&format!("file generator: cannot read \"{path}\"")),
    }
}

fn list_values(content: &str, headed: bool, path: &str) -> EngineResult<Vec<String>> {
    let mut lines: Vec<String> = content
        .split('\n')
        .map(|line| trim(line).to_string())
        .filter(|line| !line.is_empty())
        .collect();
    if lines.is_empty() {
        return invalid(&format!("file generator: list at \"{path}\" is empty"));
    }
    if headed {
        lines.remove(0);
        if lines.is_empty() {
            return invalid(&format!(
                "file generator: list at \"{path}\" has no values under its heading"
            ));
        }
    }
    Ok(lines)
}

/// How a generator cuts its file: the delimiter, and whether the first line is skipped.
///
/// What two members of a `row=` link have to agree on to be reading one record. `None` when
/// `header=`, `delimiter=` or `column=` is not a value the run accepts, which is reported on its
/// own.
pub(crate) fn csv_reading(attrs: &BTreeMap<String, String>) -> Option<(char, bool)> {
    let column = trim_to_none(attrs.get("column"));
    if column.is_none() && attrs.contains_key("column") {
        return None;
    }
    let delimiter = parse_delimiter(attrs.get("delimiter").map(String::as_str)).ok()?;
    let header = parse_header_flag(attrs.get("header")).ok()?;
    Some((delimiter, header || column.is_none_or(|c| !is_numbered(c))))
}

fn non_blank_rows(content: &str, delimiter: char) -> EngineResult<Vec<Vec<String>>> {
    Ok(parse_rows(content, delimiter)?
        .into_iter()
        .filter(|row| row.iter().any(|c| !trim(c).is_empty()))
        .collect())
}

fn cell(row: &[String], index: usize) -> String {
    row.get(index)
        .map(|c| trim(c).to_string())
        .unwrap_or_default()
}

fn csv_column(
    content: &str,
    column: &str,
    attrs: &BTreeMap<String, String>,
    path: &str,
) -> EngineResult<Vec<String>> {
    let delimiter = parse_delimiter(attrs.get("delimiter").map(String::as_str))?;
    let rows = non_blank_rows(content, delimiter)?;
    if rows.is_empty() {
        return invalid(&format!("file generator: CSV file at \"{path}\" is empty"));
    }

    let index = column_index(&rows[0], column)?;
    let skip_header = skips_header(attrs, column)?;

    let values: Vec<String> = rows
        .iter()
        .skip(usize::from(skip_header))
        .map(|row| cell(row, index))
        .collect();

    // A blank cell is REFUSED, not skipped. Dropping it takes the row out of
    // the pool, so the file's own proportions stop being the run's: measured on
    // a three-person CSV with one empty email, 60 rows produced 28 and 32 of
    // the other two and no sign of the third. The weighted path refuses the
    // same shape one column over, for the same stated reason.
    if let Some(position) = values.iter().position(String::is_empty) {
        return invalid(&format!(
            "file generator: column \"{column}\" is empty on value row {} of \"{path}\" — \
             a blank cell would drop that row from the values and quietly change the proportions. Fill it in, remove the row, or point column= at a column that is complete.",
            position + 1
        ));
    }

    if values.is_empty() {
        return invalid(&format!(
            "file generator: CSV column \"{column}\" at \"{path}\" has no values"
        ));
    }
    Ok(values)
}

fn column_index(header_row: &[String], column: &str) -> EngineResult<usize> {
    if is_numbered(column) {
        // A number no file could have is past the last column like any other.
        let index = column.parse::<usize>().unwrap_or(usize::MAX) - 1;
        // A number past the last column used to be accepted here, and every cell then read
        // as empty — so the failure arrived as the BLANK CELL error, advising "fill it in,
        // remove the row, or point column= at a column that is complete" for a column that
        // does not exist. Say what is actually wrong, and how many columns there are.
        if index >= header_row.len() {
            return invalid(&format!(
                "file generator: CSV column \"{column}\" is past the last column — the file has {}",
                header_row.len()
            ));
        }
        return Ok(index);
    }
    for (i, head) in header_row.iter().enumerate() {
        // Stripping the byte-order mark matters more than the stray spaces:
        // Excel writes one ahead of the first header cell, so without this every
        // "Save as CSV" export would fail to resolve its first column by name and
        // no other.
        if trim(&head.replace('\u{feff}', "")) == column {
            return Ok(i);
        }
    }
    invalid(&format!(
        "file generator: CSV column \"{column}\" was not found in the header row"
    ))
}

/// `^[1-9][0-9]*$`
fn is_numbered(column: &str) -> bool {
    let bytes = column.as_bytes();
    !bytes.is_empty()
        && bytes[0].is_ascii_digit()
        && bytes[0] != b'0'
        && bytes.iter().all(u8::is_ascii_digit)
}

/// RFC 4180: quoted fields, doubled quotes inside them, and either line ending.
pub fn parse_rows(content: &str, delimiter: char) -> EngineResult<Vec<Vec<String>>> {
    let chars: Vec<char> = content.chars().collect();
    let mut rows: Vec<Vec<String>> = Vec::new();
    let mut row: Vec<String> = Vec::new();
    let mut field = String::new();
    let mut in_quotes = false;
    let mut quoted_field = false;

    let mut i = 0;
    while i < chars.len() {
        let ch = chars[i];
        if in_quotes {
            if ch == '"' {
                if chars.get(i + 1) == Some(&'"') {
                    field.push('"');
                    i += 1;
                } else {
                    in_quotes = false;
                }
            } else {
                field.push(ch);
            }
            i += 1;
            continue;
        }

        if ch == '"' && field.is_empty() && !quoted_field {
            in_quotes = true;
            quoted_field = true;
        } else if ch == delimiter {
            row.push(std::mem::take(&mut field));
            quoted_field = false;
        } else if ch == '\n' || ch == '\r' {
            if ch == '\r' && chars.get(i + 1) == Some(&'\n') {
                i += 1;
            }
            row.push(std::mem::take(&mut field));
            quoted_field = false;
            rows.push(std::mem::take(&mut row));
        } else {
            field.push(ch);
        }
        i += 1;
    }

    if in_quotes {
        return invalid("file generator: unterminated quoted CSV field");
    }
    if !field.is_empty() || !row.is_empty() || !content.ends_with('\n') {
        row.push(field);
        rows.push(row);
    }
    Ok(rows)
}

pub fn parse_delimiter(value: Option<&str>) -> EngineResult<char> {
    let Some(value) = value else {
        return Ok(',');
    };
    // A single character is taken as written, tab included, so that resolving
    // twice is harmless: trimming a real tab would leave nothing and fall back to
    // a comma.
    let mut chars = value.chars();
    if let (Some(only), None) = (chars.next(), chars.next()) {
        // One character of the basic plane: an emoji is two to the other implementations' readers.
        if only.len_utf16() == 1 {
            return Ok(only);
        }
    }

    let normalized = value.trimmed();
    if normalized.is_empty() {
        return Ok(',');
    }
    let resolved = match normalized.to_lowercase().as_str() {
        "comma" => ",".to_string(),
        "semicolon" => ";".to_string(),
        "tab" | "\\t" => "\t".to_string(),
        "pipe" => "|".to_string(),
        _ => normalized.to_string(),
    };
    let mut chars = resolved.chars();
    match (chars.next(), chars.next()) {
        (Some(only), None) if only.len_utf16() == 1 => Ok(only),
        _ => invalid("file generator: delimiter must be one character"),
    }
}

fn parse_weight(raw: &str, value: &str, weight_column: &str) -> EngineResult<f64> {
    // A blank cell must not slide through as a weight of zero, which would
    // delete the value from the run. A product vanishing from a catalogue
    // because one cell of an export was empty is discovered far too late — and
    // missing data and a deliberate zero are different statements, only one of
    // which is actionable.
    if raw.is_empty() {
        return invalid(&format!(
            "file generator: weight column \"{weight_column}\" is empty for value \"{value}\" — \
             write 0 to exclude it, or fill in the count"
        ));
    }
    match raw.parse::<f64>() {
        Ok(w) if w.is_finite() && w >= 0.0 => Ok(w),
        _ => invalid(&format!(
            "file generator: weight \"{raw}\" for value \"{value}\" is not a non-negative number"
        )),
    }
}

fn header_word(value: &str) -> Option<bool> {
    match value.trimmed().to_lowercase().as_str() {
        "true" | "1" => Some(true),
        "false" | "0" => Some(false),
        _ => None,
    }
}

/// Whether `header=` says one of the words it can say.
pub fn is_header_word(value: &str) -> bool {
    header_word(value).is_some()
}

fn parse_header_flag(value: Option<&String>) -> EngineResult<bool> {
    let Some(value) = value else {
        return Ok(false);
    };
    match header_word(value) {
        Some(flag) => Ok(flag),
        None => invalid("file generator: header must be true or false"),
    }
}

fn trim_to_none(value: Option<&String>) -> Option<&str> {
    let trimmed = value?.trimmed();
    (!trimmed.is_empty()).then_some(trimmed)
}
