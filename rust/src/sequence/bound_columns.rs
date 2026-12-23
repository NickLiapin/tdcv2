//! The columns a cell answers to: move the cell to another row and it no longer fits there.
//!
//! `uniq` makes its records unique by trading values between rows. A `<switch>` answers the
//! subject of its own row, so it may only trade with rows of the same subject — and so does a
//! `<switch>` nested in a `<case>`, a `<data>` there that prints a column, and every generator
//! that reads one: `person.${{Gender}}.firstName` moved to another row is a man's name beside
//! `female`, and a number drawn around `mean="Base"` is drawn around the Base of a row it no
//! longer stands on.
//!
//! The conditions of `if=` are not here: a branch tests its row, and a group takes only the rows
//! where the branch gave a value.

use crate::format::interpolate::names_in;
use crate::model::{Case, CasePart, Gen, Item, Mix, SequenceSpec, Source, Switch};
use crate::parser::config_builder::DEFAULT_INJECT;
use crate::stats::dist_params::expression_params;

/// Is there a column of this name?
pub type IsColumn<'a> = &'a dyn Fn(&str) -> bool;

/// The names, in the order the spec reads them, without repeats.
pub fn bound_columns(
    spec: Option<&SequenceSpec>,
    inject: Option<&str>,
    is_column: IsColumn<'_>,
) -> Vec<String> {
    let mut reads = Reads {
        inject: inject.unwrap_or(DEFAULT_INJECT),
        is_column,
        found: Vec::new(),
    };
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
            branches.iter().for_each(|branch| reads.gen(&branch.gen));
        }
        Some(Source::Mix(mix)) => reads.mix(mix),
        Some(Source::Switch(sw)) => reads.switch(sw),
        Some(Source::Compute(_) | Source::RowPool(_)) | None => {}
    }
    without_repeats(reads.found)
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
    found: Vec<String>,
}

impl Reads<'_> {
    fn name(&mut self, name: &str) {
        if (self.is_column)(name) {
            self.found.push(name.to_string());
        }
    }

    fn gen(&mut self, gen: &Gen) {
        self.found.extend(columns_read_by(gen, self.is_column));
    }

    fn mix(&mut self, mix: &Mix) {
        // The flag says which case the row took, so the case stays beside it.
        self.name(mix.flag.as_deref().unwrap_or("").trim());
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
const EXPRESSIONS: [&str; 3] = ["expr", "filter", "missing_when"];

/// The columns one generator reads on its row, and the flag column that describes its value.
pub fn columns_read_by(gen: &Gen, is_column: IsColumn<'_>) -> Vec<String> {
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
    let flag = gen.attr_or("anomaly_flag", "").trim();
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
