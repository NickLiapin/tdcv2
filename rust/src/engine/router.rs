//! Which engine a config gets.
//!
//! The three engines agree: one config, one seed, one set of bytes, whichever
//! engine renders it — that is what `fixtures/cross-language/engines.json` pins
//! down. What differs is what each engine can do at all, and at what cost in
//! memory. So routing is still part of the contract, but for a narrower reason:
//! a config sent to an engine that cannot answer its question does not fail, it
//! answers a smaller question — an exact share becomes a per-row guess — and
//! the output is wrong in every row while looking perfectly plausible.
//!
//! A config does not name an engine — it states a constraint, and the router
//! picks the fastest engine that can honour it. `mode="memory"` means the whole
//! run may be held at once; `mode="disk"` means it may not. Naming an engine
//! outright with `engine="1|2|3"` skips all of this, which is what makes it
//! useful for a benchmark and a poor default for everything else.
//!
//! The interesting decisions are the ones that route a disk-mode config back to
//! memory. Each marks something whose answer depends on the whole column — an
//! interpolated pack address, an exact share declared inside a pack, a weighted
//! draw of a linked row. Answered a row at a time they do not fail; they quietly
//! produce data that is wrong in a way nobody notices, which is the worst
//! outcome available and the reason these checks exist.

use super::{invalid, EngineResult};
use crate::generators::advanced_regex;
use crate::model::{Case, CasePart, Config, Gen, Item, SequenceSpec, Source, Switch};
use crate::packs::DataPacks;
use crate::sequence::composed::{uniq_fields, uniq_needs_column};

/// The engine a config runs on: 1 in memory, 2 streaming, 3 exact on disk.
///
/// `packs` is what the pack-driven rule reads — a generator declares its shares
/// inside its own file, so there is no way to see them without opening it.
/// `None` skips that one rule and answers from the config alone, which is what a
/// caller that has no registry to hand can honestly do.
pub fn resolve(config: &Config, packs: Option<&DataPacks>) -> EngineResult<u8> {
    Ok(explain(config, packs)?.engine)
}

/// How each engine is named next to its number.
pub fn engine_label(engine: u8) -> &'static str {
    match engine {
        1 => "in memory",
        2 => "streaming",
        _ => "exact, on disk",
    }
}

/// The engine a run uses, and why — what `check` prints.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EngineChoice {
    pub engine: u8,
    pub why: String,
    /// Engine 3 was asked for and engine 1 runs the config instead.
    pub downgraded: bool,
}

impl EngineChoice {
    fn new(engine: u8, why: impl Into<String>) -> Self {
        EngineChoice {
            engine,
            why: why.into(),
            downgraded: false,
        }
    }

    /// One line for `check`: the engine, its name, and the reason.
    pub fn describe(&self) -> String {
        let named = format!("engine {} ({})", self.engine, engine_label(self.engine));
        if self.downgraded {
            format!("runs on {named}, not engine 3: {}", self.why)
        } else {
            format!("runs on {named}: {}", self.why)
        }
    }
}

/// Whether `<env>` names an engine, by number or by `mode="stream"`.
pub fn is_forced(config: &Config) -> bool {
    trim_to_none(config.engine.as_deref()).is_some()
        || trim_to_none(config.mode.as_deref()) == Some("stream")
}

/// The engine a config runs on, and the reason in words.
///
/// Engine 3 asked for by name runs a config the disk route sends to engine 1 on
/// engine 1, and says so. It always did that, silently, at the last moment — the
/// lazy build refused and the in-memory engine took over — which left nothing
/// for `check` to report and, past the row count where a run splits itself into
/// threads, handed each worker a refusal it could not take over from. Deciding
/// it here, before the run, is the same answer every implementation gives.
pub fn explain(config: &Config, packs: Option<&DataPacks>) -> EngineResult<EngineChoice> {
    // `engine=` wins over `mode=` — except when the two contradict. `mode="sequential"`
    // is not a preference about speed, it is a promise that row N is computed after row
    // N-1, which only engine 1 keeps. Letting `engine="2"` override it silently produced
    // the worst possible message: a run failing with "add mode=sequential" to a config
    // that already said it.
    if config.in_order() {
        if let Some(forced) = trim_to_none(config.engine.as_deref()) {
            if forced != "1" {
                return invalid(&format!(
                    "engine=\"{forced}\" contradicts mode=\"sequential\": rows must be \
                     computed in order, and only engine 1 does that. Drop one of the two."
                ));
            }
        }
    }
    if let Some(forced) = trim_to_none(config.engine.as_deref()) {
        let engine = match forced {
            "1" => 1,
            "2" => 2,
            "3" => 3,
            other => {
                return invalid(&format!(
                    "invalid engine \"{other}\" — expected \"1\" (in-memory), \"2\" \
                     (streaming), or \"3\" (exact-on-disk)"
                ))
            }
        };
        if engine == 3 {
            let disk = disk_route(config, packs);
            if disk.engine == 1 {
                return Ok(EngineChoice {
                    downgraded: true,
                    ..disk
                });
            }
        }
        return Ok(EngineChoice::new(
            engine,
            format!("engine=\"{forced}\" on <env>"),
        ));
    }

    match trim_to_none(config.mode.as_deref()) {
        Some("memory") => return Ok(EngineChoice::new(1, "mode=\"memory\" on <env>")),
        // Rows strictly in order, so `prev()` has a previous row. Engine 2 resolves ANY
        // row in O(1) without touching the one before it — that is its design, and it is
        // what this mode cannot be built on. The cost is engine 1's: the run is held in
        // memory.
        Some("sequential") => return Ok(EngineChoice::new(1, "mode=\"sequential\" on <env>")),
        // "stream" is the old name for asking for Engine 2 outright, from before
        // mode described the constraint rather than the engine. Kept working;
        // the router is not consulted.
        Some("stream") => return Ok(EngineChoice::new(2, "mode=\"stream\" on <env>")),
        Some(other) if other != "disk" => {
            return invalid(&format!(
                "invalid mode \"{other}\" — expected \"memory\", \"disk\" or \"sequential\""
            ))
        }
        // No mode at all means disk: a config says how big its run is, not how
        // to hold it, and the engine that can stream is the right default for a
        // generator whose whole point is volume.
        _ => {}
    }
    Ok(disk_route(config, packs))
}

/// `mode="disk"`, the default: the fastest engine the config allows, and why.
fn disk_route(config: &Config, packs: Option<&DataPacks>) -> EngineChoice {
    // A compound FIELD whose template address names a field. A whole column of that shape
    // streams — each row resolves its own address and draws keyed by the row — but a field of
    // a compound is built with its record, on the in-memory engine's path.
    if let Some(name) = config
        .sequences
        .iter()
        .find(|spec| {
            fields_of(spec)
                .iter()
                .any(|gen| gen.gen_type == "template" && is_dynamic(gen.attr_or("value", "")))
        })
        .map(|spec| spec.name.clone())
    {
        return EngineChoice::new(1, format!("\"{name}\" picks its pack per row"));
    }

    // weight= with row= draws a linked record to an exact quota, which needs the
    // global total.
    if let Some(name) = gen_anywhere(config, links_weighted_row) {
        return EngineChoice::new(
            1,
            format!("\"{name}\" draws a weighted row of a file (weight= with row=)"),
        );
    }

    // A pack generator that declares its own shares used to be routed here, and for
    // a real reason: resolved a row at a time the quota was computed over a single
    // row and every row went to the largest share. The streaming builder plans such
    // a body over the COLUMN now, so the reason is gone — and keeping the rule after
    // the refusal went was worse than nothing, because the config still landed on
    // the engine that holds the whole table. Measured on a 5,000,000-row
    // `hu.person.male.fullName` column: the in-memory engine wanted 2 GB and died
    // under a 512 MB cap, while the streaming path finished it inside 512 MB.
    //
    // One shape still belongs here: a body that declares such a share AND carries
    // its own `<valid>`. Left to the streaming builder's refusal, it stopped the run
    // at the first row, on a config the in-memory engine renders.
    if let Some(name) = gen_anywhere(config, |gen| rejects_and_apportions(gen, config, packs)) {
        return EngineChoice::new(
            1,
            format!("\"{name}\" uses a pack that keeps a share and rejects values (<valid>)"),
        );
    }

    if let Some(why) = memory_uniq(config).or_else(|| pooled_uniq_group(config)) {
        return EngineChoice::new(1, why);
    }
    // A `type="http"` column streams: the session fetches it batch by batch as the
    // rows are written, so it stays out of this list — the column is never held whole.
    // A column derived from other rows — a running total, a statistic — is refused by name
    // by the streaming builder. Deciding it here keeps that refusal from
    // reaching a parallel worker, which has nothing to fall back to.
    if let Some(name) = gen_owner(config, |gen| gen.gen_type == "running") {
        return EngineChoice::new(1, format!("\"{name}\" adds up the rows before it"));
    }
    if let Some(name) = gen_owner(config, |gen| gen.gen_type == "stat") {
        return EngineChoice::new(1, format!("\"{name}\" is computed over every row"));
    }
    // A weighted choice inside an advanced_regex is a quota over the rows that REACH it, and
    // which rows those are is known only as the pattern is walked. No engine builds that a row at
    // a time. It used to be routed to engine 3, whose lazy build refused it and handed the run to
    // the in-memory engine every time: `check` named an engine that never ran, and under --jobs
    // the refusal reached workers that had nowhere to fall back to (#67).
    if let Some(owner) = gen_anywhere(config, |gen| has_weighted_choice(gen, config, packs)) {
        return EngineChoice::new(
            1,
            format!("\"{owner}\" has a weighted choice in advanced_regex"),
        );
    }
    match exact_reason(config) {
        Some(why) => EngineChoice::new(3, why),
        None => EngineChoice::new(2, "every column can be built one row at a time"),
    }
}

/// Whether disk mode needs the exact engine rather than the streaming one.
///
/// Only uniqueness does, any but a counter's: it is a promise about the finished
/// columns, kept by rearranging them. Ordinary exact percentages, switch, distinct, `if=` branches
/// and parent-child — whatever the parent is — all stream. A weighted choice
/// inside a pattern is not here: engine 3 cannot build it lazily either, so the
/// disk route sends it to engine 1 before this is asked.
pub fn needs_exact(config: &Config) -> bool {
    exact_reason(config).is_some()
}

/// Why disk mode needs the exact engine, in words; `None` when it does not.
fn exact_reason(config: &Config) -> Option<String> {
    if let Some(spec) = config.sequences.iter().find(|spec| uniq_needs_column(spec)) {
        return Some(format!("uniq=\"true\" on \"{}\"", spec.name));
    }
    // A group REARRANGES the columns it covers — every column keeps its multiset, so every
    // declared share survives — and that cannot be decided a row at a time. The streaming
    // engine could only offer a different answer, and two answers from one seed is the thing
    // this whole design exists to prevent.
    config.env_uniq_groups.first().map(|group| {
        let names: Vec<String> = group.iter().map(|n| format!("\"{n}\"")).collect();
        format!("a <uniq> group over {}", names.join(", "))
    })
}

/// A `<gen type="advanced_regex">` whose pattern weights its branches —
/// `(?%{70:RU;20:US;10:DE})` — or a pack whose body draws from one.
///
/// A weighted choice is an exact share over the whole column, so it cannot be
/// answered one row at a time. Decided by parsing the pattern and counting, not
/// by searching for the opener: `(?%{` can also appear inside a character class,
/// where it is four ordinary characters.
fn has_weighted_choice(gen: &Gen, config: &Config, packs: Option<&DataPacks>) -> bool {
    let value = gen.attr_or("value", "");
    if gen.gen_type == "advanced_regex" {
        return advanced_regex::has_weighted_choice(value);
    }
    pack_of(gen, config, packs)
        .is_some_and(|(packs, locale, run)| packs.has_weighted_choice(value, locale, run))
}

/// The packs, the locale the address is read in and the run's own, for a `<gen type="template">`
/// whose address is known before the run.
fn pack_of<'p>(
    gen: &'p Gen,
    config: &'p Config,
    packs: Option<&'p DataPacks>,
) -> Option<(&'p DataPacks, &'p str, &'p str)> {
    if gen.gen_type != "template" || is_dynamic(gen.attr_or("value", "")) {
        return None;
    }
    let run = config.locale_or_default();
    Some((packs?, trim_to_none(gen.attr("local")).unwrap_or(run), run))
}

/// Any `uniq="true"` the exact engine cannot lay out, in words.
///
/// A single drawn value — alone or with literals glued to it — is taken from a pool WITHOUT
/// REPLACEMENT, and the pool and the taken-set span the whole column. A compound is laid out on
/// disk from its lists of values, so a field that is not a `text` list and a compound under a
/// `parent=` have nothing to lay out from. Both used to be named for the exact engine, whose
/// build refused them and handed the run to the in-memory one in silence.
fn memory_uniq(config: &Config) -> Option<String> {
    for spec in config
        .sequences
        .iter()
        .filter(|spec| uniq_needs_column(spec))
    {
        let on = format!("uniq=\"true\" on \"{}\"", spec.name);
        let fields = uniq_fields(spec);
        if fields.is_empty() {
            return Some(on);
        }
        if spec.parent.is_some() {
            return Some(format!("{on}, which has a parent="));
        }
        if let Some(other) = fields.iter().find(|field| field.gen.gen_type != "text") {
            return Some(format!(
                "{on}, whose field \"{}\" is not a text list",
                other.name
            ));
        }
    }
    None
}

/// A `<uniq>` group over references to a pool. The group rearranges which member each row takes,
/// and every row's pick has to be known for that.
fn pooled_uniq_group(config: &Config) -> Option<String> {
    let is_reference = |name: &&String| {
        config
            .sequence(name)
            .and_then(SequenceSpec::gen)
            .is_some_and(|gen| gen.gen_type == "pool")
    };
    let member = config.env_uniq_groups.iter().flatten().find(is_reference)?;
    Some(format!(
        "a <uniq> group over \"{member}\", which takes members of a pool"
    ))
}

/// A `<gen type="file">` that combines `weight=` and `row=`.
fn links_weighted_row(gen: &Gen) -> bool {
    gen.gen_type == "file"
        && trim_to_none(gen.attr("weight")).is_some()
        && trim_to_none(gen.attr("row")).is_some()
}

/// A pack whose body both rejects values with a `<valid>` of its own and has a share to keep. The
/// share is planned over the whole column and a rejected row is drawn again after it, and that
/// order has no form a row at a time.
fn rejects_and_apportions(gen: &Gen, config: &Config, packs: Option<&DataPacks>) -> bool {
    pack_of(gen, config, packs).is_some_and(|(packs, locale, run)| {
        packs.rejects_and_apportions(gen.attr_or("value", ""), locale, run)
    })
}

/// The first sequence holding a `<gen>` that passes, wherever in it the `<gen>` is written: its
/// own gen, a compound's fields and parts, an `if=` branch, and every case of a `<mix>` or a
/// `<switch>` at any depth.
///
/// Every place, because every place is built the same way — the lazy builder refuses the
/// generator wherever it meets it. Checking only the column's own gen and a compound's fields
/// left a weighted choice inside a `<mix>` case routed to engine 2, where it failed under
/// `--jobs` exactly as the top-level one did.
fn gen_anywhere(config: &Config, test: impl Fn(&Gen) -> bool) -> Option<&str> {
    fn in_switch(sw: &Switch, test: &dyn Fn(&Gen) -> bool) -> bool {
        sw.entries.iter().any(|entry| in_case(&entry.value, test))
            || sw.fallback.as_ref().is_some_and(|body| in_case(body, test))
    }
    fn in_case(body: &Case, test: &dyn Fn(&Gen) -> bool) -> bool {
        body.parts.iter().any(|part| match part {
            CasePart::Gen(gen) => test(gen),
            CasePart::Mix(mix) => mix.cases.iter().any(|body| in_case(body, test)),
            CasePart::Switch(sw) => in_switch(sw, test),
            CasePart::Text(_) => false,
        })
    }
    config
        .sequences
        .iter()
        .find(|spec| match &spec.source {
            Source::Gen(gen) => test(gen),
            Source::Fields(fields) => fields.iter().any(|f| test(&f.gen)),
            Source::Items(items) => items.iter().any(|item| match item {
                Item::Field(f) => test(&f.gen),
                Item::Gen(gen) => test(gen),
                Item::Text(_) | Item::Constant { .. } => false,
            }),
            Source::Branches(branches, _) => branches.iter().any(|b| test(&b.gen)),
            Source::Mix(mix) => mix.cases.iter().any(|body| in_case(body, &test)),
            Source::Switch(sw) => in_switch(sw, &test),
            Source::Compute(_) | Source::RowPool(_) => false,
        })
        .map(|spec| spec.name.as_str())
}

/// `common.vehicle.model.${{Brand}}` — an address not known until the row is.
fn is_dynamic(value: &str) -> bool {
    value.contains("${{")
}

/// The first sequence holding a `<gen>` — simple or a compound's field — that passes.
fn gen_owner(config: &Config, test: impl Fn(&Gen) -> bool) -> Option<String> {
    config
        .sequences
        .iter()
        .find(|spec| match &spec.source {
            Source::Gen(gen) => test(gen),
            Source::Fields(fields) => fields.iter().any(|f| test(&f.gen)),
            _ => false,
        })
        .map(|spec| spec.name.clone())
}

/// A compound's fields, or nothing — a simple sequence has none rather than an
/// empty list.
fn fields_of(spec: &SequenceSpec) -> Vec<&Gen> {
    match &spec.source {
        Source::Fields(fields) => fields.iter().map(|f| &f.gen).collect(),
        _ => Vec::new(),
    }
}

fn trim_to_none(value: Option<&str>) -> Option<&str> {
    let trimmed = value?.trim();
    (!trimmed.is_empty()).then_some(trimmed)
}
