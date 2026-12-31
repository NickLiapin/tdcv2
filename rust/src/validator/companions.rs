//! An attribute that says something about another one, written without that other one.
//!
//! `missing_as="N/A"` is what an empty cell prints, and with no `missing=` no cell is empty;
//! `oldest="30"` bounds the age of a birthday, and no birthday is drawn beside `from=` and `to=`.
//! Each of these was accepted by `check` and read by nobody, so the column came out as if it had
//! not been written. They are refused with the attribute they wait for.

use super::Attrs;
use crate::format::whitespace::Trimmed;

struct Companion {
    /// The one type the rule is about; every type when it is left out.
    gen_type: Option<&'static str>,
    /// Whether the attribute it waits for is there.
    holds: fn(&Attrs) -> bool,
    why: &'static str,
    hint: &'static str,
}

/// Where the values of a generator come from, for the types that do not read `value=`.
fn value_comes_from(gen_type: &str) -> Option<&'static str> {
    Some(match gen_type {
        "file" => "The values are the lines of the file src= names.",
        "formula" => "The value is what expr= computes.",
        "http" => "The values are what the service at src= answers.",
        "pattern" => "The shape is drawn by points=, src=, or upper= and lower=.",
        "running" => "The total is built from the column of= names.",
        "stat" => "The statistic is taken over the column of= names.",
        "timeseries" => "The series is built from base=, trend=, period=, amplitude= and noise=.",
        _ => return None,
    })
}

fn companion(name: &str) -> Option<Companion> {
    Some(match name {
        "missing_as" => Companion {
            gen_type: None,
            holds: |attrs| written(attrs, "missing"),
            why: "has no missing= on the same <gen> — no cell is left empty",
            hint: "missing_as= is what an empty cell prints. Add missing=\"0.1\" to empty one \
                   cell in ten, or remove missing_as=.",
        },
        "anomaly_factor" => Companion {
            gen_type: None,
            holds: |attrs| written(attrs, "anomaly"),
            why: "has no anomaly= on the same <gen> — no value becomes an outlier",
            hint: "anomaly_factor= is how far an outlier is pushed. Add anomaly=\"0.05\" to push \
                   one value in twenty, or remove anomaly_factor=.",
        },
        "oldest" | "youngest" => Companion {
            gen_type: Some("date"),
            // Beside `of=` TDC264 refuses both ages with the rest of what bounds a draw.
            holds: |attrs| text(attrs, "value") == "birth" || written(attrs, "of"),
            why: "has no value=\"birth\" on the same <gen> — no birthday is drawn",
            hint: "oldest= and youngest= bound the age in value=\"birth\". The bounds of any \
                   other date are from= and to=.",
        },
        "precision" => Companion {
            gen_type: Some("date"),
            holds: is_drawn_date,
            why: "has nothing to round — this date is not drawn from a range",
            hint: "precision= is the step of a date drawn from a range. One fixed date is printed \
                   as it is, and a range walked by order=\"sequential\" moves by step=.",
        },
        "decimals" => Companion {
            gen_type: Some("file"),
            holds: |attrs| text(attrs, "read") == "quantile",
            why:
                "has no read=\"quantile\" on the same <gen> — a line is printed as the file has it",
            hint: "decimals= rounds the numbers read=\"quantile\" computes between the lines of \
                   the file. Add read=\"quantile\", or remove decimals=.",
        },
        "delimiter" => Companion {
            gen_type: Some("file"),
            holds: |attrs| written(attrs, "column"),
            why: "has no column= on the same <gen> — every line is one whole value",
            hint: "delimiter= splits a line of a CSV file into columns. Add column= to read one \
                   of them, or remove delimiter=.",
        },
        "period" => Companion {
            gen_type: Some("timeseries"),
            holds: |attrs| written(attrs, "amplitude") || !has_wave(attrs, "period"),
            why: "has no amplitude= on the same <gen> — the wave has no height",
            hint: "Add amplitude= (how far the wave rises above the level), or remove period=.",
        },
        "amplitude" => Companion {
            gen_type: Some("timeseries"),
            // Beside `peak_at=` TDC253 already asks for the period.
            holds: |attrs| {
                written(attrs, "period")
                    || written(attrs, "peak_at")
                    || !has_wave(attrs, "amplitude")
            },
            why: "has no period= on the same <gen> — the wave has no length",
            hint: "Add period= (the length of one season, in rows), or remove amplitude=.",
        },
        _ => return None,
    })
}

fn text<'a>(attrs: &'a Attrs, name: &str) -> &'a str {
    attrs.get(name).map_or("", |raw| raw.trimmed())
}

fn written(attrs: &Attrs, name: &str) -> bool {
    !text(attrs, name).is_empty()
}

/// A date the run draws: not one fixed day or moment, and not a range it walks.
fn is_drawn_date(attrs: &Attrs) -> bool {
    if text(attrs, "order") == "sequential" {
        return false;
    }
    let value = text(attrs, "value");
    value.is_empty()
        || value == "birth"
        || value.contains("..")
        || ["from", "to", "range"]
            .iter()
            .any(|name| attrs.contains_key(*name))
}

/// Blank reads as absent, and `0` on its own says "no wave" outright.
fn has_wave(attrs: &Attrs, name: &str) -> bool {
    text(attrs, name)
        .split(',')
        .any(|entry| !matches!(entry.trimmed(), "" | "0"))
}

/// Why nobody reads `name` on a `<gen>` of this type, message and hint, or `None` when somebody
/// does.
pub(super) fn unread(
    name: &str,
    gen_type: Option<&str>,
    attrs: &Attrs,
) -> Option<(String, &'static str)> {
    if name == "value" {
        let gen_type = gen_type?;
        let source = value_comes_from(gen_type)?;
        let message = format!("a type=\"{gen_type}\" generator does not read value=");
        return Some((message, source));
    }
    let rule = companion(name)?;
    if (rule.gen_type.is_some() && rule.gen_type != gen_type) || (rule.holds)(attrs) {
        return None;
    }
    let raw = attrs.get(name).map_or("", String::as_str);
    Some((format!("{name}=\"{raw}\" {}", rule.why), rule.hint))
}
