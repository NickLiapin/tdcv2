//! The body of a pack that ships a rule rather than a list, read and checked.
//!
//! Two shapes: one `<gen>` standing alone, or local sequences and a `<data>` text that joins them,
//! with an optional `<valid>`. It is written in the language of a config and read by the same
//! parser, so a pack author needs no second dialect.
//!
//! Everything a body may not say is refused here, before a run, so `check` and the run agree.
//! Whether the packs it draws from exist, and whether one of them leads back to this one, is a
//! question about other files: see [`pack_reach`](super::pack_reach).

use super::body_walk::{
    case_texts_of, column_texts_of, field_names_in, gens_of, mentions, mixes_of, names_of,
};
use crate::format::interpolate;
use crate::format::whitespace::Trimmed;
use crate::generators::advanced_regex;
use crate::model::config::{Gen, SequenceSpec};
use crate::parser::ast::{is_gen, Element, Kind};
use crate::parser::config_builder::{self, DEFAULT_INJECT};

/// One `<gen type="template">` of a body: the address as written, and its own `local=`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(super) struct Draw {
    pub address: String,
    pub local: Option<String>,
}

#[derive(Clone, Debug)]
pub struct PackBody {
    /// The lone `<gen>`, or `None` for a composed body.
    pub single: Option<Gen>,
    pub sequences: Vec<SequenceSpec>,
    pub output: String,
    /// The marker of the pack's own texts, from the `inject:` of its header. Never the config's: a
    /// pack is written without knowing who will draw from it.
    pub inject: String,
    /// The `<valid>` guard, when there is one.
    pub validate: Option<Element>,
    /// Every address the body draws from, each once.
    pub(super) draws: Vec<Draw>,
    /// The body declares a share: a `percent=`, a `missing=`, an `anomaly=`, or a weighted choice in
    /// an advanced_regex. A share is laid out over a whole column; asked for one row, every row takes
    /// the largest.
    pub declares_share: bool,
    /// That share is a choice in an advanced_regex, which engine 1 alone keeps.
    pub(super) weighted_choice: bool,
}

/// What the ENGINE reads off the calling `<gen type="template">`, or refuses on every `<gen>`.
/// Anything else on it is a parameter of the pack.
///
/// One list for the three who ask: the run, which takes the rest for parameters; the validator,
/// which calls the rest a mistake unless the pack declares it; and the check below, that a pack
/// declares no parameter nobody could set. There used to be three, and they disagreed.
pub const ENGINE_ATTRIBUTES: [&str; 25] = [
    "type",
    "value",
    "local",
    "name",
    "if",
    "comment",
    "anomaly",
    "anomaly_factor",
    "anomaly_flag",
    "missing",
    "missing_as",
    "missing_when",
    "mask",
    "case",
    "order",
    "cycle",
    // Several values in one row, and what is done with the list.
    "repeat",
    "separator",
    "distinct",
    "lengths",
    "accumulate",
    // Refused on every <gen>, with a note saying what was meant instead.
    "parent",
    "count",
    "flag",
    "phase",
];

/// Generator types a pack may use as its whole body.
///
/// A pack is a value, so its body may only be something that PRODUCES one on its own. What is
/// missing from this list is what makes it worth having: `file` would read a path relative to
/// nothing in particular, `http` would put a network call behind an address that looks like a word
/// list, and `template` alone would be another name for the pack it draws from.
const PRIMITIVE_TYPES: [&str; 6] = [
    "text",
    "number",
    "regex",
    "advanced_regex",
    "symbol",
    "date",
];

/// A counter numbers the rows of a column, and a pack knows no row: it is asked for one value at a
/// time. It printed its first number on every row, except beside a `percent=`, where it counted.
const COUNTERS: [&str; 2] = ["increment", "decrement"];

/// Whole-COLUMN declarations, which a pack body cannot honour.
///
/// A pack describes how to build ONE value and is asked for one per row. These two say something
/// about the column as a whole — which values may repeat across rows, and in what order they come
/// out — and answering that needs the row count and every other row, neither of which a pack has.
/// Worse, one pack can be drawn from by several sequences in one config, so there is no single
/// column for the pack to be speaking about.
///
/// `<distinct>` is deliberately NOT here. It reads like a sibling of `uniq=` and is not one: it
/// constrains fields against each other WITHIN one row, which is exactly what a pack can answer on
/// its own — and five shipped full-name packs rely on it to keep a person's two surnames from coming
/// out the same.
const WHOLE_COLUMN_ATTRS: [&str; 2] = ["uniq", "order"];

/// Constructs that belong somewhere other than directly inside a `<sequence>`.
///
/// The same five the validator refuses in a config with TDC013, and refused here for the same
/// reason. A `<mix>` written inside a pack's `<sequence>` produced no value and no complaint: the
/// interpolation reached the output as it is written, which is the one outcome worse than an error,
/// because the run looks like it worked.
const MISPLACED_IN_SEQUENCE: [&str; 5] = ["mix", "switch", "case", "default", "map"];

const BUILTINS: [&str; 4] = ["_count", "_first", "_last", "_total"];

/// The names that say which row it is. `_total` is not one of them: it is the same on every row.
///
/// A pack is asked for one value at a time, so these spoke of that one value: `_count` was 1 on every
/// row, and beside a `percent=`, where the body is laid out over the column, the row's number.
const ROW_PLACES: [&str; 3] = ["_count", "_first", "_last"];

impl PackBody {
    /// The body, or the sentence saying why it cannot be used.
    pub(super) fn read(text: &str, inject: Option<&str>) -> Result<Self, String> {
        // Wrapped in a document before parsing, so a pack is written in the language of a config and
        // read by the same grammar.
        let parsed = crate::parser::parse(&format!("<tdc><env count=\"1\">{text}</env></tdc>"));
        if let Some(problem) = parsed.problems.first() {
            return Err(problem.message.clone());
        }
        let env = parsed
            .tree
            .child("tdc")
            .and_then(|tdc| tdc.child("env"))
            .ok_or("generator body did not parse")?;

        let sequences = config_builder::body_sequences(env).map_err(|e| e.message)?;
        let output = env.children.iter().find(|c| c.kind == Kind::Data);
        if sequences.is_empty() && output.is_none() {
            return Self::read_single(env);
        }

        let output = output
            .map(|data| data.text.clone())
            .ok_or("a composed generator needs a <data>…</data> output template")?;
        let inject = inject.unwrap_or(DEFAULT_INJECT);
        if let Some(fault) = fault_of(env, &sequences, &output, inject) {
            return Err(fault);
        }
        let weighted_choice = sequences.iter().flat_map(gens_of).any(has_weighted_choice);
        Ok(Self {
            single: None,
            output,
            inject: inject.to_string(),
            validate: env
                .children
                .iter()
                .find(|c| c.kind == Kind::OpenClose && c.name == "valid")
                .cloned(),
            draws: draws_of(&sequences),
            declares_share: weighted_choice || sequences.iter().any(declares_a_share),
            weighted_choice,
            sequences,
        })
    }

    fn read_single(env: &Element) -> Result<Self, String> {
        let element = env
            .children
            .iter()
            .find(|child| is_gen(child))
            .ok_or("generator body must contain a <gen> or <sequence>…</sequence> + <data>")?;
        if let Some(unread) = unread_tag(env, &SINGLE_PARTS) {
            return Err(unread);
        }
        let gen = config_builder::gen_of(element);
        if gen.gen_type.is_empty() {
            return Err("<gen> in a generator body is missing a \"type\" attribute".to_string());
        }
        if COUNTERS.contains(&gen.gen_type.as_str()) {
            return Err(counter_refusal(&gen.gen_type));
        }
        if !PRIMITIVE_TYPES.contains(&gen.gen_type.as_str()) {
            return Err(format!(
                "generator type \"{}\" is not supported as a single-<gen> body (supported: {}); \
                 to reference data, use <sequence>…</sequence> + <data>",
                gen.gen_type,
                PRIMITIVE_TYPES.join(", ")
            ));
        }
        if let Some(fault) = whole_column_of_gen(&gen) {
            return Err(fault);
        }
        let weighted_choice = has_weighted_choice(&gen);
        Ok(Self {
            declares_share: weighted_choice || shares_its_values(&gen),
            weighted_choice,
            single: Some(gen),
            sequences: Vec::new(),
            output: String::new(),
            inject: DEFAULT_INJECT.to_string(),
            validate: None,
            draws: Vec::new(),
        })
    }
}

/// Does this sequence of a body declare a share itself, wherever in it the share is written?
pub(crate) fn declares_a_share(spec: &SequenceSpec) -> bool {
    gens_of(spec)
        .into_iter()
        .any(|gen| has_weighted_choice(gen) || shares_its_values(gen))
        || mixes_of(spec)
            .into_iter()
            .any(|mix| declared(mix.percent.as_deref()))
}

/// The attributes of a generator that are a share of its values.
const SHARES: [&str; 3] = ["percent", "missing", "anomaly"];

fn shares_its_values(gen: &Gen) -> bool {
    SHARES.iter().any(|name| declared(gen.attr(name)))
}

fn declared(share: Option<&str>) -> bool {
    share.is_some_and(|share| !share.trimmed().is_empty())
}

fn has_weighted_choice(gen: &Gen) -> bool {
    gen.gen_type == "advanced_regex"
        && advanced_regex::has_weighted_choice(gen.attr_or("value", ""))
}

fn draws_of(sequences: &[SequenceSpec]) -> Vec<Draw> {
    let mut draws: Vec<Draw> = Vec::new();
    for gen in sequences.iter().flat_map(gens_of) {
        let address = gen.attr_or("value", "");
        if gen.gen_type != "template" || address.is_empty() {
            continue;
        }
        let draw = Draw {
            address: address.to_string(),
            local: gen.attr("local").map(str::to_string),
        };
        if !draws.contains(&draw) {
            draws.push(draw);
        }
    }
    draws
}

/// The first thing wrong with a composed body, in the order the reference asks.
fn fault_of(
    env: &Element,
    sequences: &[SequenceSpec],
    output: &str,
    inject: &str,
) -> Option<String> {
    let tags = || env.children_named("sequence");
    let gens = || sequences.iter().flat_map(gens_of);
    interpolate::inject_fault(inject)
        .or_else(|| unread_tag(env, &COMPOSED_PARTS))
        .or_else(|| tags().find_map(misplaced_in))
        .or_else(|| tags().find_map(whole_column_of_tag))
        .or_else(|| gens().find_map(whole_column_of_gen))
        .or_else(|| tags().find_map(unreachable_parameter))
        .or_else(|| gens().find_map(disallowed))
        .or_else(|| row_place(env, sequences, output, inject))
        .or_else(|| undeclared_name(sequences, output, inject))
}

/// The tags a body is made of, and whether each may stand in it more than once.
const SINGLE_PARTS: [(&str, bool); 1] = [("gen", false)];
const COMPOSED_PARTS: [(&str, bool); 5] = [
    ("sequence", true),
    ("mix", true),
    ("switch", true),
    ("data", false),
    ("valid", false),
];

/// A tag at the top of the body that nothing reads: a second `<data>`, a `<block>`, a misspelt one.
///
/// Such a tag was dropped without a word, and so was the first of two sequences with one name: a pack
/// is read by people who did not write it, and what it leaves out they cannot see.
fn unread_tag(env: &Element, parts: &[(&str, bool)]) -> Option<String> {
    let mut seen: Vec<&str> = Vec::new();
    let mut declared: Vec<&str> = Vec::new();
    for child in &env.children {
        let tag = child.name.as_str();
        let Some((_, many)) = parts.iter().find(|(part, _)| *part == tag) else {
            return Some(format!(
                "generator body has <{tag}> at its top level, where nothing reads it. A body is \
                 one <gen>, or <sequence>, <mix> and <switch> tags with one <data> and at most one \
                 <valid>."
            ));
        };
        if !many {
            if seen.contains(&tag) {
                return Some(format!(
                    "generator body has a second <{tag}>, and only the first is read. Write one."
                ));
            }
            seen.push(tag);
            continue;
        }
        let Some(name) = child.attr_value("name").filter(|name| !name.is_empty()) else {
            continue;
        };
        if declared.contains(&name) {
            return Some(format!(
                "generator body declares \"{name}\" twice, and only the last is read. Rename one."
            ));
        }
        declared.push(name);
    }
    None
}

fn misplaced_in(sequence: &Element) -> Option<String> {
    let name = sequence
        .children
        .iter()
        .map(|child| child.name.as_str())
        .find(|name| MISPLACED_IN_SEQUENCE.contains(name))?;
    Some(format!(
        "generator has <{name}> directly inside <sequence>, which is not allowed. A <mix> or \
         <switch> is a named construct of its own — declare it beside the sequences in the pack \
         body and reach it as ${{{{Name}}}}."
    ))
}

fn whole_column_of_tag(sequence: &Element) -> Option<String> {
    whole_column("sequence", |name| sequence.attr_value(name))
}

/// The same two written on a `<gen>`, where they were accepted and did nothing.
fn whole_column_of_gen(gen: &Gen) -> Option<String> {
    whole_column("gen", |name| gen.attr(name))
}

fn whole_column<'a>(tag: &str, value_of: impl Fn(&str) -> Option<&'a str>) -> Option<String> {
    let attr = WHOLE_COLUMN_ATTRS
        .into_iter()
        .find(|attr| value_of(attr).is_some_and(|value| !value.trimmed().is_empty()))?;
    let tag = match value_of("name") {
        Some(name) => format!("<{tag} name=\"{name}\">"),
        None => format!("<{tag}>"),
    };
    Some(format!(
        "generator declares {attr}= on {tag}, which a pack cannot honour: a pack builds ONE value \
         and is asked for one per row, while {attr}= is a property of the whole column. Declare it \
         on the sequence in the config that draws from this pack instead."
    ))
}

/// A pack sequence whose name the engine takes for itself, so no caller can set it.
///
/// Measured before this was added: 34 shipped packs were in that state, including
/// `common.internet.email`, whose documented `local=` chose a LOCALE instead of the address's local
/// part.
fn unreachable_parameter(sequence: &Element) -> Option<String> {
    let name = sequence
        .attr_value("name")
        .filter(|name| ENGINE_ATTRIBUTES.contains(name))?;
    Some(format!(
        "generator declares <sequence name=\"{name}\">, and \"{name}\" is read by the engine off \
         the calling <gen> before this pack runs, so no caller can ever set it. Rename the \
         sequence: a pack's parameters are its sequence names, and this one is taken."
    ))
}

fn counter_refusal(kind: &str) -> String {
    format!(
        "generator uses <gen type=\"{kind}\">, which a pack cannot honour: a pack builds ONE value \
         and is asked for one per row, while a counter numbers the rows of a column. Declare it on \
         a sequence in the config that draws from this pack instead."
    )
}

fn disallowed(gen: &Gen) -> Option<String> {
    let kind = gen.gen_type.as_str();
    if COUNTERS.contains(&kind) {
        return Some(counter_refusal(kind));
    }
    (kind != "template" && !PRIMITIVE_TYPES.contains(&kind)).then(|| {
        format!("generator uses <gen type=\"{kind}\"> which is not allowed inside a pack generator")
    })
}

fn row_place(
    env: &Element,
    sequences: &[SequenceSpec],
    output: &str,
    inject: &str,
) -> Option<String> {
    let guard = env
        .children
        .iter()
        .find(|c| c.kind == Kind::OpenClose && c.name == "valid");
    let mut texts: Vec<String> = sequences.iter().flat_map(column_texts_of).collect();
    texts.extend(guard.map(field_names_in).unwrap_or_default());
    let printed = sequences.iter().flat_map(case_texts_of).chain([output]);
    texts.extend(printed.flat_map(|text| interpolate::names_in(text, inject)));
    let read = ROW_PLACES
        .into_iter()
        .find(|name| texts.iter().any(|text| mentions(text, name)))?;
    Some(format!(
        "generator reads {read}, which a pack cannot honour: a pack builds ONE value and is asked \
         for one per row, while {read} says which row of the run it is. Read it in the config that \
         draws from this pack instead."
    ))
}

/// A reference that names no sequence of the pack.
///
/// It was printed as it is written, on every row, with exit 0. A config's own `<data>` has been
/// refused for it for long (TDC193); a pack is read by people who did not write it, so it is worse
/// there. A caller cannot supply the name either: a parameter replaces a sequence the pack declares.
fn undeclared_name(sequences: &[SequenceSpec], output: &str, inject: &str) -> Option<String> {
    let names = names_of(sequences);
    let name = sequences
        .iter()
        .flat_map(case_texts_of)
        .chain([output])
        .flat_map(|text| interpolate::names_in(text, inject))
        .find(|name| {
            !name.is_empty() && !names.known.contains(name) && !BUILTINS.contains(&name.as_str())
        })?;
    let (open, close) = interpolate::split_inject(Some(inject)).unwrap_or(("", ""));
    let shown = format!("{open}{name}{close}");
    let valueless = names.valueless.iter().find(|(owner, _)| *owner == name);
    Some(match valueless {
        Some((_, fields)) => format!(
            "<data> prints {shown}, and \"{name}\" has fields but no value of its own — it would \
             be printed literally. Its fields: {}.",
            fields
                .iter()
                .map(|field| format!("{name}.{field}"))
                .collect::<Vec<_>>()
                .join(", ")
        ),
        None => format!(
            "<data> prints {shown}, and the pack declares no sequence \"{name}\" — it would be \
             printed literally. Declare it in the pack, or give the header another inject: if the \
             text itself is wanted."
        ),
    })
}
