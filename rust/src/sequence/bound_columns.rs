//! What a cell answers to on its row: move the cell to another row and it no longer fits there.
//!
//! `uniq` makes its records unique by trading values between rows. A `<switch>` answers the
//! subject of its own row, so it may only trade with rows of the same subject — and so does a
//! `<switch>` nested in a `<case>`, a `<data>` there that prints a column, and every generator
//! that reads one: `person.${{Gender}}.firstName` moved to another row is a man's name beside
//! `female`, and a number drawn around `mean="Base"` is drawn around the Base of a row it no
//! longer stands on.
//!
//! Two things are not answered by the value of a column:
//!
//! - **The row itself.** A cell of a `row=` link is one cell of a line, a walked list and a time
//!   series are a course down the file, and a counter counts the rows. Such a column answers to
//!   itself: it never changes place, and the columns beside it do the moving.
//! - **A `missing_when=`.** All that matters is whether the condition holds, so the rows where it
//!   does may trade, whatever the columns it reads say. By their values, `Id % 2 == 0` left every
//!   row with nobody to trade with, and a run that has a solution stopped.
//!
//! A `parent=` and an `if=` leave a cell blank on its row, and a blank never moves (`Filled` in
//! `uniq_blocks`). Here they only name the fellow member that decided it: that member may not leave
//! the rows where the answer is the same.

use crate::format::interpolate::names_in;
use crate::format::whitespace::Trimmed;
use crate::generators::imperfections::{parse_missing, MISSING_VALUE_NAME};
use crate::model::{Case, CasePart, Gen, Item, Mix, SequenceSpec, Source, Switch};
use crate::parser::config_builder::DEFAULT_INJECT;
use crate::stats::dist_params::expression_params;

/// Is there a column of this name?
pub type IsColumn<'a> = &'a dyn Fn(&str) -> bool;

/// What a cell, or every cell of a group, answers to.
#[derive(Clone, Debug, Default)]
pub struct RowTies {
    /// Columns, by their value on the row.
    pub columns: Vec<String>,
    /// Conditions of `missing_when=`, by their truth on the row.
    pub conditions: Vec<String>,
    /// The columns those conditions read.
    pub tested: Vec<String>,
    /// The cell belongs to its row, whatever stands beside it.
    pub own: bool,
}

impl RowTies {
    /// Everything the ties of several cells name, each once.
    pub fn merged(ties: &[Self]) -> Self {
        let once = |names: fn(&Self) -> &Vec<String>| {
            without_repeats(ties.iter().flat_map(|tie| names(tie).iter().cloned()))
        };
        Self {
            columns: once(|tie| &tie.columns),
            conditions: once(|tie| &tie.conditions),
            tested: once(|tie| &tie.tested),
            own: ties.iter().any(|tie| tie.own),
        }
    }
}

/// What a scalar column answers to, in all the places its value can come from. `moves` names the
/// columns the same `uniq` rearranges.
pub fn ties_of(
    spec: Option<&SequenceSpec>,
    inject: Option<&str>,
    is_column: IsColumn<'_>,
    moves: IsColumn<'_>,
) -> RowTies {
    let mut reads = Reads {
        inject: inject.unwrap_or(DEFAULT_INJECT),
        is_column,
        moves,
        found: Vec::new(),
    };
    reads.filled_by(spec.and_then(|spec| spec.parent.as_deref()));
    match spec.map(|spec| &spec.source) {
        Some(Source::Gen(gen)) => reads.gen(gen),
        Some(Source::Fields(fields)) => fields.iter().for_each(|field| reads.gen(&field.gen)),
        Some(Source::Items(items)) => {
            for item in items {
                match item {
                    Item::Gen(gen) => reads.gen(gen),
                    Item::Field(field) => reads.gen(&field.gen),
                    Item::Text(_) | Item::Constant { .. } => {}
                }
            }
        }
        Some(Source::Branches(branches, _)) => {
            for branch in branches {
                reads.gen(&branch.gen);
                reads.filled_by(branch.if_expr.as_deref());
            }
        }
        Some(Source::Mix(mix)) => reads.mix(mix),
        Some(Source::Switch(sw)) => reads.switch(sw),
        Some(Source::Compute(_) | Source::RowPool(_)) | None => {}
    }
    RowTies::merged(&reads.found)
}

/// What one generator answers to. `moves` names the columns the same `uniq` rearranges.
pub fn ties_of_gen(gen: &Gen, is_column: IsColumn<'_>, moves: IsColumn<'_>) -> RowTies {
    let mut ties = RowTies {
        columns: columns_read_by(gen, is_column),
        own: belongs_to_its_row(gen),
        ..RowTies::default()
    };
    // A probability nobody can read stopped the run when the cell was drawn.
    let missing = parse_missing(&gen.attrs).ok().flatten();
    let Some(when) = missing
        .filter(|missing| missing.probability > 0.0)
        .and_then(|missing| missing.when)
    else {
        return ties;
    };
    ties.tested = columns_in(&when, is_column);
    // `_value` is the cell itself, so the truth is about the pair of them, and only the same values
    // beside it keep it. A fellow column that moves too keeps the truth by its value, unless it is
    // the only thing the condition reads: then the truth goes with it.
    let by_value = reads_own_value(Some(&when));
    if by_value {
        ties.columns.extend(ties.tested.iter().cloned());
    } else if ties.tested.iter().any(|name| *name != ties.tested[0]) {
        let held = ties.tested.iter().filter(|name| moves(name)).cloned();
        ties.columns.extend(held);
    }
    if !ties.tested.is_empty() && !by_value {
        ties.conditions.push(when);
    }
    ties
}

/// Does a `missing_when=` ask about the value that may go missing?
pub fn reads_own_value(when: Option<&str>) -> bool {
    when.is_some_and(|when| !columns_in(when, &|name| name == MISSING_VALUE_NAME).is_empty())
}

/// Is what this generator makes decided by the row it stands on?
pub fn belongs_to_its_row(gen: &Gen) -> bool {
    let gen_type = gen.gen_type.as_str();
    // The types `order="sequential"` walks, and the ones that say something about the order of the
    // rows themselves.
    let walked = matches!(gen_type, "text" | "file" | "date");
    let course = matches!(
        gen_type,
        "timeseries" | "pattern" | "increment" | "decrement"
    );
    course
        || (walked && gen.attr_or("order", "") == "sequential")
        || (gen_type == "file" && !gen.attr_or("row", "").trimmed().is_empty())
}

/// The same names, each kept at its first place.
pub fn without_repeats(names: impl IntoIterator<Item = String>) -> Vec<String> {
    let mut kept: Vec<String> = Vec::new();
    for name in names {
        if !kept.contains(&name) {
            kept.push(name);
        }
    }
    kept
}

struct Reads<'a> {
    inject: &'a str,
    is_column: IsColumn<'a>,
    moves: IsColumn<'a>,
    found: Vec<RowTies>,
}

impl Reads<'_> {
    fn name(&mut self, name: &str) {
        if (self.is_column)(name) {
            self.found.push(RowTies {
                columns: vec![name.to_string()],
                ..RowTies::default()
            });
        }
    }

    /// What `parent=` or `if=` asks before the cell gets a value.
    fn filled_by(&mut self, condition: Option<&str>) {
        let tested = columns_in(condition.unwrap_or(""), self.is_column);
        let by_value = tested.iter().any(|name| *name != tested[0]);
        let fellows: Vec<String> = tested
            .into_iter()
            .filter(|name| (self.moves)(name))
            .collect();
        // One name answers with the truth, as in `ties_of_gen`; beside another it keeps its value.
        self.found.push(RowTies {
            columns: if by_value {
                fellows.clone()
            } else {
                Vec::new()
            },
            tested: fellows,
            ..RowTies::default()
        });
    }

    fn gen(&mut self, gen: &Gen) {
        self.found
            .push(ties_of_gen(gen, self.is_column, self.moves));
    }

    fn mix(&mut self, mix: &Mix) {
        // The flag says which case the row took, so the case stays beside it.
        self.name(mix.flag.as_deref().unwrap_or("").trimmed());
        mix.cases.iter().for_each(|case| self.case(case));
    }

    fn switch(&mut self, sw: &Switch) {
        self.name(&sw.on);
        sw.entries.iter().for_each(|entry| self.case(&entry.value));
        sw.fallback.iter().for_each(|case| self.case(case));
    }

    fn case(&mut self, case: &Case) {
        for part in &case.parts {
            match part {
                CasePart::Gen(gen) => self.gen(gen),
                CasePart::Mix(mix) => self.mix(mix),
                CasePart::Switch(sw) => self.switch(sw),
                CasePart::Text(text) => {
                    for name in names_in(text, self.inject) {
                        self.name(&name);
                    }
                }
            }
        }
    }
}

/// The attributes that hold an expression over the columns of the row, whatever the type.
const EXPRESSIONS: [&str; 2] = ["expr", "filter"];

/// The columns one generator reads on its row, and the flag column that describes its value.
fn columns_read_by(gen: &Gen, is_column: IsColumn<'_>) -> Vec<String> {
    let attrs = &gen.attrs;
    let mut found: Vec<String> = Vec::new();
    if gen.gen_type == "template" {
        let named = names_in(gen.attr_or("value", ""), DEFAULT_INJECT);
        found.extend(named.into_iter().filter(|name| is_column(name)));
    }
    let parameters = if attrs.contains_key("distribution") {
        expression_params(attrs)
    } else {
        Vec::new()
    };
    let mut expressions: Vec<&str> = parameters.into_iter().chain(EXPRESSIONS).collect();
    // `plus="Term days"` names its column first, and `plus="3 days"` names none.
    if attrs.contains_key("of") {
        expressions.extend(["of", "plus"]);
    }
    for name in expressions {
        found.extend(columns_in(gen.attr_or(name, ""), is_column));
    }
    let flag = gen.attr_or("anomaly_flag", "").trimmed();
    if is_column(flag) {
        found.push(flag.to_string());
    }
    found
}

/// The columns an expression names: `Doctor.dept`, and `Gender` of a `Gender.Male`.
fn columns_in(expression: &str, is_column: IsColumn<'_>) -> Vec<String> {
    let mut found = Vec::new();
    for word in names(&unquoted(expression)) {
        let mut name = word.as_str();
        while !is_column(name) {
            match name.rsplit_once('.') {
                Some((head, _)) => name = head,
                None => break,
            }
        }
        if is_column(name) {
            found.push(name.to_string());
        }
    }
    found
}

/// The expression with every quoted text taken out: a word in quotes is never a column.
fn unquoted(expression: &str) -> String {
    let mut kept = String::with_capacity(expression.len());
    let mut rest = expression;
    while let Some(at) = rest.find(['"', '\'']) {
        let (before, quoted) = rest.split_at(at);
        kept.push_str(before);
        let quote = if quoted.starts_with('"') { '"' } else { '\'' };
        match quoted[1..].find(quote) {
            Some(end) => {
                kept.push(' ');
                rest = &quoted[end + 2..];
            }
            // Never closed: a character like any other.
            None => {
                kept.push(quote);
                rest = &quoted[1..];
            }
        }
    }
    kept.push_str(rest);
    kept
}

/// The names in an expression, dots and all.
fn names(expression: &str) -> Vec<String> {
    let begins = |c: char| c.is_alphabetic() || c == '_';
    let goes_on = |c: char| c.is_alphanumeric() || c == '_';
    let chars: Vec<char> = expression.chars().collect();
    let mut found = Vec::new();
    let mut at = 0;
    while at < chars.len() {
        if !begins(chars[at]) {
            at += 1;
            continue;
        }
        let start = at;
        loop {
            while at < chars.len() && goes_on(chars[at]) {
                at += 1;
            }
            let dotted =
                chars.get(at) == Some(&'.') && chars.get(at + 1).copied().is_some_and(begins);
            if !dotted {
                break;
            }
            at += 1;
        }
        found.push(chars[start..at].iter().collect());
    }
    found
}
