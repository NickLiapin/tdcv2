//! What the streaming engines cannot build a row at a time in a pack, asked before the first row.
//!
//! The router asks it to pass such a config by; the streaming builder, to refuse it. Both have to
//! ask it of every pack an address with a column in it can name: which of them the rows name is
//! known once an engine is running, and by then it is too late to refuse the config or to choose
//! another engine.

use std::borrow::Cow;

use super::stream::here;
use super::{unsupported, EngineResult};
use crate::generators::advanced_regex;
use crate::model::Gen;
use crate::packs::dynamic_address::{is_dynamic_template, packs_named, pieces_of};
use crate::packs::DataPacks;

/// The locale the address of `gen` is read in: its own `local=`, or the run's.
fn locale_of<'a>(gen: &'a Gen, run_locale: &'a str) -> &'a str {
    match gen.attr("local").map(str::trim) {
        Some(local) if !local.is_empty() => local,
        _ => run_locale,
    }
}

/// The gen itself, or, when a column completes its address, one for every pack the address can
/// name.
pub(super) fn every_address<'g>(
    gen: &'g Gen,
    packs: Option<&DataPacks>,
    run_locale: &str,
) -> Vec<Cow<'g, Gen>> {
    if !is_dynamic_template(gen) {
        return vec![Cow::Borrowed(gen)];
    }
    let Some(packs) = packs else {
        return Vec::new();
    };
    let pieces = pieces_of(gen.attr_or("value", ""));
    packs_named(packs, &pieces, locale_of(gen, run_locale))
        .into_iter()
        .map(|address| Cow::Owned(with_address(gen, address)))
        .collect()
}

/// The same gen with its address written out.
pub(super) fn with_address(gen: &Gen, address: String) -> Gen {
    let mut attrs = gen.attrs.clone();
    attrs.insert("value".to_string(), address);
    Gen::new(gen.gen_type.clone(), attrs)
}

/// A `<gen type="advanced_regex">` whose pattern weights its branches —
/// `(?%{70:RU;20:US;10:DE})` — or a pack whose body draws from one.
///
/// A weighted choice is an exact share over the whole column, so it cannot be
/// answered one row at a time. Decided by parsing the pattern and counting, not
/// by searching for the opener: `(?%{` can also appear inside a character class,
/// where it is four ordinary characters.
pub(super) fn has_weighted_choice(gen: &Gen, packs: Option<&DataPacks>, run_locale: &str) -> bool {
    let value = gen.attr_or("value", "");
    match gen.gen_type.as_str() {
        "advanced_regex" => advanced_regex::has_weighted_choice(value),
        "template" => packs.is_some_and(|packs| {
            packs.has_weighted_choice(value, locale_of(gen, run_locale), run_locale)
        }),
        _ => false,
    }
}

/// A pack whose body both rejects values with a `<valid>` of its own and has a share to keep. The
/// share is planned over the whole column and a rejected row is drawn again after it, and that
/// order has no form a row at a time.
pub(super) fn rejects_and_apportions(
    gen: &Gen,
    packs: Option<&DataPacks>,
    run_locale: &str,
) -> bool {
    gen.gen_type == "template"
        && packs.is_some_and(|packs| {
            let address = gen.attr_or("value", "");
            packs.rejects_and_apportions(address, locale_of(gen, run_locale), run_locale)
        })
}

/// Refuse a template whose address can name a pack the lazy builder cannot make.
pub(super) fn refuse_if_an_address_is(
    gen: &Gen,
    stream_id: &str,
    packs: &DataPacks,
    run_locale: &str,
) -> EngineResult<()> {
    for one in every_address(gen, Some(packs), run_locale) {
        if has_weighted_choice(&one, Some(packs), run_locale) {
            return weighted_choice(stream_id);
        }
        if rejects_and_apportions(&one, Some(packs), run_locale) {
            return rejecting(one.attr_or("value", ""));
        }
    }
    Ok(())
}

/// Its shares are exact over a whole column; a per-row draw would send every row to the largest
/// branch and look plausible doing it.
pub(super) fn weighted_choice<T>(stream_id: &str) -> EngineResult<T> {
    here("advanced_regex weighted choice \"(?%{…})\"", stream_id)
}

/// A pack that keeps a share and rejects values.
pub(super) fn rejecting<T>(address: &str) -> EngineResult<T> {
    unsupported(&format!(
        "pack generator \"{address}\" has a value apportioned across the whole column — either a \
         share its body declares or a weighted list its body draws from — which the streaming \
         engines cannot do row by row. Use mode=\"memory\" or omit the engine override."
    ))
}
