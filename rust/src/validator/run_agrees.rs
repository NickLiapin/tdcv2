//! What the run refuses and `check` used to call valid.
//!
//! Every rule here was found the same way: a config passed `check`, and the run then stopped with
//! a sentence carrying no code and no line — or did not stop, and quietly dropped what was
//! written. They are kept together because they answer one question, and apart from the walk
//! because the walk is long enough.

use std::collections::BTreeSet;

use super::read_above::address_columns;
use super::{
    all_numbers, any_case_boolean, calls_prev, is_row_builtin, sequence_gens, wave_entries, Attrs,
    Validator,
};
use crate::date;
use crate::engine::memory;
use crate::errors::{closest_match, Diagnostic};
use crate::expr::{self, match_key::match_key, Expr};
use crate::format::whitespace::Trimmed;
use crate::generators::repeat;
use crate::parser::ast::{Document, Element, Kind};
use crate::parser::config_builder;
use crate::parser::lexer::Pos;

/// The TDC342 of a named engine that cannot build the config, at the attribute that named it.
pub fn named_engine_refuses(document: &Document, message: &str) -> Diagnostic {
    let env = document
        .child("tdc")
        .and_then(|tdc| tdc.child("env").or(Some(tdc)));
    let by = match env.and_then(|e| e.attr_value("engine")) {
        Some(engine) if !engine.is_empty() => "engine",
        _ => "mode",
    };
    Diagnostic::error(
        "TDC342",
        message.to_string(),
        &format!("Leave {by}= out, and the run picks an engine that can build every column."),
        env.map_or(Pos { line: 1, column: 0 }, |e| e.at(by)),
    )
}

/// `'North'` or `"North"`: the text inside. `None` for a name, an empty pair or an escape.
pub(super) fn quoted_text(text: &str) -> Option<&str> {
    let quote = text.chars().next().filter(|c| matches!(c, '\'' | '"'))?;
    let inner = text.get(1..)?.strip_suffix(quote)?;
    (!inner.is_empty() && !inner.contains([quote, '\\'])).then_some(inner)
}

/// What a walked name publishes about the walk: which element this is, the first, the last.
pub(super) fn position_names(each_name: &str) -> BTreeSet<String> {
    ["_item", "_first", "_last"]
        .iter()
        .filter(|_| !each_name.is_empty())
        .map(|position| format!("{each_name}.{position}"))
        .collect()
}

/// A compound whose drawn fields are all `type="text"` and that has no `parent=`: the one `uniq`
/// the disk engine lays out from the lists alone, in memory that does not follow the row count.
/// The router's own rule, read from the tags.
pub(super) fn laid_out_on_disk(sequence: &Element) -> bool {
    let gens = sequence_gens(sequence);
    sequence.attr("parent").is_none()
        && !gens.is_empty()
        && gens
            .iter()
            .all(|g| g.attr("name").is_some() && g.attr_value("type") == Some("text"))
}

/// Why a `uniq` column is held, for the shape at hand — and the shape that is not.
pub(super) fn why_held(in_pool: bool, on_disk: bool) -> String {
    let measured = "About 250 bytes a value, measured; a compound measures higher.";
    if in_pool {
        return format!(
            "A pool is built in memory before the first row, and a uniq column in it is held \
             whole. {measured}"
        );
    }
    if on_disk {
        return format!(
            "The in-memory engine was asked for, and it holds the whole column. {measured} \
             Without mode= and engine= this compound is laid out on disk, in memory that does \
             not follow the row count."
        );
    }
    format!(
        "Never repeating a value means remembering every one taken, so this sequence runs in \
         memory whatever mode= asks for. {measured} A compound whose fields are all \
         type=\"text\" is the exception: it is laid out on disk."
    )
}

/// What to write instead of a word that is neither true nor false, by attribute.
fn boolean_hint(name: &str) -> &'static str {
    match name {
        "distinct" => {
            "distinct=\"true\" draws a repeat list without replacement. Omit it, or write \
             distinct=\"false\"."
        }
        "uniq" => {
            "uniq=\"true\" gives every row a value no other row has. Omit it, or write \
             uniq=\"false\"."
        }
        "cycle" => {
            "cycle=\"false\" stops the run when an order=\"sequential\" list has no value left; \
             cycle=\"true\", which is also what leaving it out means, starts the list again."
        }
        "header" => {
            "header=\"true\" skips the first row of the file. Omit it, or write \
             header=\"false\", when the first row is a value like the others."
        }
        _ => {
            "anomaly=\"true\" on a <case> marks its rows in the column flag= names. Omit it, or \
             write anomaly=\"false\"."
        }
    }
}

/// Values one row takes: `repeat=`, or one. `None` when it is not one number.
fn values_per_row(attrs: &Attrs) -> Option<i64> {
    match repeat::parse(attrs).ok()? {
        None => Some(1),
        Some(spec) => (spec.min == spec.max && spec.min > 0).then_some(i64::from(spec.min)),
    }
}

impl Validator<'_> {
    // ── words and names the run cannot use ───────────────────────────────────

    /// `<env count=>`, or `None` — said as TDC020 — when it is not a whole number.
    pub(super) fn read_env_count(&mut self, env: &Element) -> Option<i64> {
        let raw = env.attr_value("count")?.to_string();
        let digits = raw.trimmed();
        let digits = digits.strip_prefix('+').unwrap_or(digits);
        let whole = !digits.is_empty() && digits.bytes().all(|b| b.is_ascii_digit());
        if whole {
            if let Ok(count) = digits.parse::<i32>() {
                return Some(i64::from(count));
            }
        }
        self.error(
            "TDC020",
            if whole {
                format!(
                    "count \"{}\" is more rows than a run can have — the most is {}",
                    raw.trimmed(),
                    i32::MAX
                )
            } else {
                format!("invalid count \"{raw}\" — expected a non-negative integer")
            },
            "",
            env.at("count"),
        );
        None
    }

    /// TDC338 for a word `engine=` or `mode=` does not know, and for two that contradict.
    ///
    /// Both used to be read by the run alone, so `engine="4"` and `mode="fast"` were valid configs
    /// that stopped with a sentence carrying no code and no line. The run keeps its own check, for
    /// callers who render without validating.
    pub(super) fn check_env_engine(&mut self, env: &Element) {
        let engine = env.attr_value("engine").unwrap_or("").to_string();
        let mode = env.attr_value("mode").unwrap_or("").to_string();

        // Blank is the same as not written, to the run as well.
        if !matches!(
            mode.as_str(),
            "" | "memory" | "disk" | "sequential" | "stream"
        ) {
            self.error(
                "TDC338",
                format!(
                    "invalid mode \"{mode}\" — expected \"memory\", \"disk\" or \"sequential\""
                ),
                "disk is the default and picks an engine from the config. memory holds the whole \
                 run at once; sequential computes rows strictly in order, which is what prev() \
                 needs.",
                env.at("mode"),
            );
        }
        if !matches!(engine.as_str(), "" | "1" | "2" | "3") {
            self.error(
                "TDC338",
                format!(
                    "invalid engine \"{engine}\" — expected \"1\" (in-memory), \"2\" \
                     (streaming), or \"3\" (exact-on-disk)"
                ),
                "Leave engine= out and the run picks one from the config.",
                env.at("engine"),
            );
        } else if !engine.is_empty() && engine != "1" && mode == "sequential" {
            self.error(
                "TDC338",
                format!("engine=\"{engine}\" contradicts mode=\"sequential\""),
                "Rows must be computed in order, and only engine 1 does that. Drop one of the two.",
                env.at("engine"),
            );
        }
        self.sequential = mode == "sequential";
        // `engine=` is read before `mode=`, as the run reads it.
        self.in_memory = if engine.is_empty() {
            matches!(mode.as_str(), "memory" | "sequential")
        } else {
            engine == "1"
        };
    }

    /// Anything beside the one `<tdc>` a file holds.
    ///
    /// The run takes one `<tdc>` and looks no further, so a second one — two configs pasted into
    /// one file — was dropped whole, and so was an `<env>` left outside the tag, both from a file
    /// `check` called valid.
    pub(super) fn check_one_tdc(&mut self, document: &Document, tdc: &Element) {
        for node in &document.elements {
            if std::ptr::eq(node, tdc) {
                continue;
            }
            let name = &node.name;
            if name == "tdc" {
                self.error(
                    "TDC270",
                    "the file holds more than one <tdc> — only one is read, and this one is \
                     discarded whole"
                        .to_string(),
                    "Put it in a file of its own, or move its columns and lines into the other \
                     <tdc>.",
                    node.pos,
                );
            } else {
                self.error(
                    "TDC013",
                    format!("<{name}> stands outside <tdc>, where nothing reads it"),
                    &format!(
                        "A file holds one <tdc>, with everything inside it. Move <{name}> into it."
                    ),
                    node.pos,
                );
            }
        }
    }

    /// TDC289 when the attribute is written and its value is not one the run knows.
    ///
    /// `uniq="yes"` used to pass `check` and do nothing: the run looks for `true`, found another
    /// word and printed a column full of repeats, from a config that asked for none. `cycle="no"`
    /// was the mirror of it. `reads` says which words the run reads there.
    pub(super) fn check_boolean_attr(
        &mut self,
        el: &Element,
        name: &str,
        reads: fn(&str) -> bool,
    ) -> bool {
        let Some(raw) = el.attr_value(name) else {
            return true;
        };
        if reads(raw) {
            return true;
        }
        self.error(
            "TDC289",
            format!("\"{name}\" takes true or false, not \"{}\"", raw.trimmed()),
            boolean_hint(name),
            el.at(name),
        );
        false
    }

    /// `base`, `trend`, `noise`, `period` and `amplitude` are numbers.
    ///
    /// Read only where the series is drawn, so `base="x"` was a valid config that stopped the run
    /// with a sentence carrying no line. The last two hold one number per wave. Blank is left
    /// alone: every one of them has a default, and the run reads an empty attribute as absent.
    pub(super) fn check_levels(&mut self, gen: &Element, attrs: &Attrs) {
        for name in ["base", "trend", "noise", "period", "amplitude"] {
            let Some(raw) = attrs.get(name).filter(|raw| !raw.trimmed().is_empty()) else {
                continue;
            };
            let values = if matches!(name, "period" | "amplitude") {
                wave_entries(Some(raw))
            } else {
                vec![raw.trimmed().to_string()]
            };
            let negative = matches!(name, "noise" | "period")
                && values
                    .iter()
                    .any(|v| v.parse::<f64>().is_ok_and(|n| n < 0.0));
            if all_numbers(&values) && !negative {
                continue;
            }
            let wanted = if values.len() > 1 {
                "numbers separated by commas"
            } else {
                "a number"
            };
            let floor = if negative { ", zero or more" } else { "" };
            self.error(
                "TDC090",
                format!("invalid {name} \"{raw}\" — expected {wanted}{floor}"),
                "",
                gen.at(name),
            );
        }
    }

    /// The columns named inside an address: declared above, as a formula's are.
    ///
    /// A name that is no column used to pass, and then the run looked for a pack called
    /// `common.vehicle.model.${{Brand}}`. A column declared below had two answers: the streaming
    /// engine found it and the in-memory one did not.
    pub(super) fn check_address_names(&mut self, gen: &Element, address: &str) {
        let declared = self.declared_above_listing();
        for name in &address_columns(address) {
            let is_above = declared.contains(name);
            if is_above && self.name_facts.valueless_names.contains(name) {
                let prefix = format!("{name}.");
                let fields: Vec<String> = declared
                    .iter()
                    .filter(|field| field.starts_with(&prefix))
                    .map(|field| format!("${{{{{field}}}}}"))
                    .collect();
                self.error(
                    "TDC229",
                    format!(
                        "\"{name}\" in value= is a record of several fields — it has no value of \
                         its own to put in an address"
                    ),
                    &format!("Name one of its fields: {}.", fields.join(", ")),
                    gen.at("value"),
                );
                continue;
            }
            if is_above || is_row_builtin(name) {
                continue;
            }
            let hint = if declared.is_empty() {
                "An address is looked up with the values of columns that already exist, so the \
                 columns it reads have to come first."
                    .to_string()
            } else {
                Self::declared_above_note(&declared)
            };
            self.error_near(
                "TDC240",
                format!("\"{name}\" in value= is not a sequence declared above this one"),
                &hint,
                gen.at("value"),
                &closest_match(name, &declared),
            );
        }
    }

    /// `prev()` in a formula inside a `<pool>`.
    ///
    /// It reads a column one row back, and a member of a pool is not a row: the pool is a table of
    /// its own, filled before the rows or inside one. The run said `add mode="sequential" to
    /// <env>` — to a config that had it, because no mode gives a member a row before it. Asked
    /// only where the mode IS sequential: without it the ordinary answer is already the right one,
    /// and one mistake is worth one message. Inside a branch or a record TDC295 has the whole
    /// story.
    pub(super) fn check_prev_in_pool(
        &mut self,
        gen: &Element,
        attrs: &Attrs,
        gen_type: Option<&str>,
        place: &str,
    ) {
        if gen_type != Some("formula")
            || place != "sequence"
            || !self.sequential
            || self.expr_scope.is_none()
            || !expr::parse(attrs.get("expr").map_or("", String::as_str))
                .is_ok_and(|parsed| calls_prev(&parsed))
        {
            return;
        }
        self.error(
            "TDC331",
            "prev() cannot be read inside a <pool> — a member of a pool has no row before it"
                .to_string(),
            "Compute the lookback in a <sequence> of <env>, outside the pool, where \
             mode=\"sequential\" gives every row the one before it.",
            gen.at("expr"),
        );
    }

    /// Nothing goes inside an `<assert>`: the condition and the message are attributes.
    pub(super) fn check_assert_body(&mut self, assertion: &Element) {
        for child in &assertion.children {
            self.error(
                "TDC010",
                format!("unknown child of <assert>: \"<{}>\"", child.name),
                "<assert> holds nothing: its condition goes in that= or each=, its message in \
                 says=.",
                child.pos,
            );
        }
    }

    /// `Gender == 'Mal'` — TDC216 with the word in quotes, on either side.
    ///
    /// Quotes settle that a word is meant and not a column, so nothing has to be declared or not:
    /// only the values are asked. They are compared as the operator compares them — `==` reads
    /// `'01'` and `1` as one number, `===` does not. An empty pair of quotes asks whether the cell
    /// is blank, which `missing=` may make it.
    pub(super) fn check_quoted_value(&mut self, op: &str, left: &Expr, right: &Expr, at: Pos) {
        let (Expr::Name(column), Expr::Str(word)) = (match left {
            Expr::Name(_) => (left, right),
            _ => (right, left),
        }) else {
            return;
        };
        let Some(values) = self.name_facts.finite_values.get(column) else {
            return;
        };
        let held = if op.len() == 3 {
            values.contains(word)
        } else {
            let key = match_key(word);
            values.iter().any(|v| match_key(v) == key)
        };
        if word.is_empty() || held {
            return;
        }
        let rows = if matches!(op, "==" | "===") {
            "no"
        } else {
            "every"
        };
        let near = closest_match(word, values);
        let hint = format!("\"{column}\" produces: {}.", values.join(", "));
        self.warn_near(
            "TDC216",
            format!(
                "\"{column}\" never produces \"{word}\", so this branch is taken on {rows} row"
            ),
            &hint,
            at,
            &near,
        );
    }

    // ── more rows than there are values ──────────────────────────────────────
    //
    // Two constructs promise that nothing comes twice and can be counted before the run: a list
    // walked with cycle="false", and a <uniq> group. A count past what they hold stopped the run —
    // after three rows of two hundred thousand, or before the first — from a config `check` had
    // called valid. Both are asked with the engine's own arithmetic, and only where the answer is
    // certain: a file, a pack or a branch taken on some rows is left to the run.

    /// TDC340: `cycle="false"` over a list with fewer values than the column has rows — `size` of
    /// them, or members of the pool the sequence stands in.
    pub(super) fn check_walk_is_long_enough(
        &mut self,
        sequence: &Element,
        size: i64,
        in_pool: bool,
    ) {
        let gens = sequence_gens(sequence);
        // A parent or a condition gives the column some of the rows, and which ones is the run's
        // to say.
        if sequence.attr("parent").is_some() || gens.iter().any(|g| g.attr("if").is_some()) {
            return;
        }
        for gen in gens {
            let attrs = gen.attr_map();
            let is = |name: &str, word: &str| attrs.get(name).is_some_and(|v| v == word);
            if !is("order", "sequential") || !is("cycle", "false") {
                continue;
            }
            let (Some(values), Some(each)) = (self.walk_length(&attrs), values_per_row(&attrs))
            else {
                continue;
            };
            if values >= size.saturating_mul(each) {
                continue;
            }
            let whole = values / each;
            let plural = if values == 1 { "" } else { "s" };
            let row = if in_pool { "member" } else { "row" };
            let source = if is("type", "date") { "range" } else { "list" };
            self.error(
                "TDC340",
                format!(
                    "cycle=\"false\" ends the walk after {values} value{plural}, so {row} {} of \
                     {size} has none",
                    whole + 1
                ),
                &format!(
                    "Ask for {whole} with count=, lengthen the {source}, or drop cycle=\"false\" \
                     and the walk starts again from the first value."
                ),
                gen.at("cycle"),
            );
        }
    }

    /// The number of values the walk holds, or `None` where only the run can tell.
    fn walk_length(&self, attrs: &Attrs) -> Option<i64> {
        match attrs.get("type").map(String::as_str) {
            Some("text") => attrs
                .get("value")
                .filter(|listed| !listed.trimmed().is_empty())
                .map(|listed| listed.split(',').count() as i64),
            // A range that does not read is another check's to report, and one with no end never
            // runs out.
            Some("date") => date::gen::date_axis(attrs, Some(&self.locale), crate::tdc::now())
                .ok()
                .and_then(|axis| axis.size),
            _ => None,
        }
    }

    /// TDC341: a `<uniq>` group whose members cannot make `count` different rows.
    pub(super) fn check_uniq_groups_fit(&mut self, document: &Document, env: &Element) {
        let groups: Vec<&Element> = env
            .children
            .iter()
            .filter(|c| c.kind == Kind::OpenClose && c.name == "uniq")
            .collect();
        if groups.is_empty() {
            return;
        }
        let Ok(config) = config_builder::build(document, None) else {
            return;
        };
        for group in groups {
            let members: Vec<String> = group
                .children
                .iter()
                .filter(|c| {
                    c.kind == Kind::OpenClose
                        && matches!(c.name.as_str(), "sequence" | "mix" | "switch")
                })
                .filter_map(|c| c.attr_value("name").map(str::to_string))
                .collect();
            let rows = usize::try_from(self.rows).unwrap_or(0);
            if let Some(message) = memory::uniq_group_shortfall(&config, &members, rows) {
                self.error("TDC341", message, "", group.pos);
            }
        }
    }

    /// Every `if=` of a line or a group that walks a name: the positions it may not read —
    /// `Orders._last` in the `if=` of `<line each="Orders">` — unless something around it walks the
    /// same name and publishes them.
    ///
    /// They count the elements the condition keeps, so they are not there yet when it is asked. For
    /// a pool nothing of that name was declared and the condition was refused; a list IS a
    /// sequence, so `Orders._last` read as "is this order the word _last", which is never true, and
    /// the line vanished without a word.
    pub(super) fn withheld_positions(
        each_name: &str,
        published: &BTreeSet<String>,
    ) -> BTreeSet<String> {
        &position_names(each_name) - published
    }

    /// TDC215 for one of those positions, read where it is not there yet.
    pub(super) fn withheld_position(&mut self, path: &str, root: &str, at: Pos) {
        self.error(
            "TDC215",
            format!(
                "\"{path}\" cannot be read here — it counts the elements this if= lets through"
            ),
            &format!(
                "Read it in the <data> of the line, or in the if= of a <line> inside \
                 <group each=\"{root}\">."
            ),
            at,
        );
    }

    /// Whether every `<case>` of a `<mix>` says true or false in `anomaly=`.
    pub(super) fn anomalies_are_words(&mut self, cases: &[&Element]) -> bool {
        let bad = cases
            .iter()
            .filter(|c| !self.check_boolean_attr(c, "anomaly", any_case_boolean))
            .count();
        bad == 0
    }
}
