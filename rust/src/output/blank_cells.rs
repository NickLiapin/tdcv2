//! Which columns can be empty on some row — asked of the config, before a row exists.
//!
//! A typed column is required or nullable, and that is written in the file's header, so it cannot
//! wait for the first blank to turn up. A blank travels: it starts where a value goes missing, a
//! `parent=` leaves a row out or a list holds an empty item, and passes through every column
//! computed from that one — a formula, a running total, a date measured from it, a branch of a
//! `<mix>`. Each construct's rule below is the one its engine follows.
//!
//! A column that only MAY be blank as far as the config can tell counts as one that can. An
//! attribute that does not read says nothing here: the engine that draws from it refuses it.

use std::cell::RefCell;
use std::collections::BTreeSet;

use crate::compute::can_be_blank as compute_blanks;
use crate::date::calendar::parse_column_offset;
use crate::expr::can_be_blank as expr_blanks;
use crate::format::interpolate::can_print_nothing;
use crate::format::transforms::{format_cell, is_case_transform};
use crate::format::whitespace::Trimmed;
use crate::generators::{advanced_regex, imperfections, number, regex, repeat};
use crate::model::{
    Case, CasePart, Gen, GroupLifetime, Item, Mix, PoolSpec, RowPoolCount, RowPoolSpec,
    SequenceSpec, Source, Switch,
};
use crate::output::column_source::{
    flag_owner, named, resolve, writes_flag, ColumnSource, MadeBy, Named, Scope, Step,
};
use crate::sequence::list_items::{list_separator, spec_holds_list};
use crate::stats::dist_params::expression_params;

pub struct BlankCells<'a> {
    pub pools: &'a [PoolSpec],
    inject: Option<&'a str>,
    /// What is being asked about now: a column that reads itself (`prev`) adds no blank of its
    /// own.
    asking: RefCell<Vec<*const u8>>,
}

impl<'a> BlankCells<'a> {
    pub fn new(pools: &'a [PoolSpec], inject: Option<&'a str>) -> Self {
        Self {
            pools,
            inject,
            asking: RefCell::new(Vec::new()),
        }
    }

    /// Can a `<data>` text print nothing at all on some row?
    pub fn template(&self, text: &str, scope: &Scope<'a>) -> bool {
        can_print_nothing(text, self.inject, &|name| self.column(name, scope))
    }

    /// Can `${{name}}` be empty on some row?
    pub fn column(&self, name: &str, scope: &Scope<'a>) -> bool {
        resolve(name, scope, self.pools).is_some_and(|source| {
            source.via.iter().any(|step| self.without_record(step)) || self.value(&source)
        })
    }

    /// The same with the way there taken as open: can ONE element of a per-row pool's list be?
    pub fn value(&self, source: &ColumnSource<'a>) -> bool {
        if source.made.is_some() {
            return false;
        }
        let Some(one) = source.named() else {
            return flag_owner(&source.name, &source.scope)
                .is_some_and(|owner| flag_can_be_blank(&source.name, &owner));
        };
        let key: *const u8 = match one.made_by {
            MadeBy::Spec(spec) => (spec as *const SequenceSpec).cast(),
            MadeBy::Field(gen) => (gen as *const Gen).cast(),
            MadeBy::Text(text) => return text.is_empty(),
        };
        if self.asking.borrow().contains(&key) {
            return false;
        }
        self.asking.borrow_mut().push(key);
        let blank = one.filtered()
            || match one.made_by {
                MadeBy::Spec(spec) => self.source(&spec.source, &source.scope),
                MadeBy::Field(gen) => self.gen(gen, &source.scope),
                MadeBy::Text(_) => false,
            };
        self.asking.borrow_mut().pop();
        blank
    }

    /// Can one element of the list a `repeat=` makes be empty?
    pub fn element(&self, source: &ColumnSource<'a>) -> bool {
        let gen = source.named().and_then(|one| one.gen());
        gen.is_some_and(|gen| self.drawn(gen, &source.scope))
    }

    /// Can this row have no record at the step: outside `parent=`, or a pool with no members?
    fn without_record(&self, step: &Step<'a>) -> bool {
        step.owner.filtered()
            || step
                .pool
                .is_some_and(|pool| self.no_members(pool, &step.scope))
    }

    fn no_members(&self, pool: &RowPoolSpec, scope: &Scope<'a>) -> bool {
        // `per="Day"` on a row whose Day is blank is no group at all.
        if let Some(GroupLifetime::Per(column)) = &pool.lifetime {
            if self.column(column, scope) {
                return true;
            }
        }
        match &pool.count {
            Some(RowPoolCount::Fixed(count)) => *count < 1,
            Some(RowPoolCount::Range(lo, _)) => *lo < 1,
            Some(RowPoolCount::Column(name)) => {
                self.column(name, scope) || !at_least_one(name, scope)
            }
            None => true,
        }
    }

    fn source(&self, source: &'a Source, scope: &Scope<'a>) -> bool {
        match source {
            Source::Gen(gen) => self.gen(gen, scope),
            Source::Branches(branches, _) => {
                branches.iter().all(|branch| branch.if_expr.is_some())
                    || branches.iter().any(|branch| self.gen(&branch.gen, scope))
            }
            Source::Mix(mix) => self.mix(mix, scope),
            Source::Switch(switch) => self.switch(switch, scope),
            Source::Compute(tree) => {
                compute_blanks::can_be_blank(tree, &|name| self.column(name, scope))
            }
            // Parts written one after another are empty only when every one of them is.
            Source::Items(items) => items.iter().all(|item| match item {
                Item::Field(_) | Item::Constant { .. } => true,
                Item::Gen(gen) => self.gen(gen, scope),
                Item::Text(text) => text.is_empty(),
            }),
            Source::Fields(_) | Source::RowPool(_) => false,
        }
    }

    fn mix(&self, mix: &'a Mix, scope: &Scope<'a>) -> bool {
        mix.cases.iter().any(|case| self.case(case, scope))
    }

    fn case(&self, case: &'a Case, scope: &Scope<'a>) -> bool {
        case.parts.iter().all(|part| match part {
            CasePart::Text(text) => self.template(text, scope),
            CasePart::Gen(gen) => self.gen(gen, scope),
            CasePart::Mix(mix) => self.mix(mix, scope),
            CasePart::Switch(switch) => self.switch(switch, scope),
        })
    }

    fn switch(&self, switch: &'a Switch, scope: &Scope<'a>) -> bool {
        let unmatched = match &switch.fallback {
            Some(fallback) => self.case(fallback, scope),
            None => !answers_everything(switch, scope) || self.column(&switch.on, scope),
        };
        unmatched
            || switch
                .entries
                .iter()
                .any(|entry| self.case(&entry.value, scope))
    }

    fn gen(&self, gen: &'a Gen, scope: &Scope<'a>) -> bool {
        matches!(repeat::parse(&gen.attrs), Ok(Some(spec)) if spec.min == 0)
            || self.drawn(gen, scope)
    }

    /// One value of a generator, after `missing=`, `mask=` and `case=` had their say.
    fn drawn(&self, gen: &'a Gen, scope: &Scope<'a>) -> bool {
        if let Ok(Some(missing)) = imperfections::parse_missing(&gen.attrs) {
            if missing.probability > 0.0 && missing.token.is_empty() {
                return true;
            }
        }
        // The shortest value there is, one character: does the mask leave anything of it?
        let shortest = format_cell(gen.attr("mask"), gen.attr("case"), "x".to_string());
        shortest.is_ok_and(|text| text.is_empty()) || self.generated(gen, scope)
    }

    fn generated(&self, gen: &'a Gen, scope: &Scope<'a>) -> bool {
        let reads = |name: Option<&str>| self.column(name.unwrap_or("").trimmed(), scope);
        let columns = expr_blanks::Columns {
            blank: &|name| self.column(name, scope),
            list: &|name| self.holds_list(name, scope),
        };
        let value = gen.attr_or("value", "");
        match gen.gen_type.as_str() {
            "text" => value.split(',').any(|item| item.trimmed().is_empty()),
            "regex" => regex::can_be_empty(value),
            "advanced_regex" => advanced_regex::can_be_empty(value),
            "formula" => expr_blanks::can_be_blank(gen.attr_or("expr", ""), &columns),
            // A distribution whose parameter reads an empty cell has nothing to draw from.
            "number" => {
                !gen.attr_or("distribution", "").trimmed().is_empty()
                    && expression_params(&gen.attrs)
                        .into_iter()
                        .any(|name| expr_blanks::reads_blank(gen.attr_or(name, ""), &columns))
            }
            "running" => reads(gen.attr("of")),
            // A statistic of no values at all is no value; a count of them is 0.
            "stat" => gen.attr_or("op", "").trimmed() != "count" && reads(gen.attr("of")),
            "date" => {
                let plus = parse_column_offset(gen.attr("plus"));
                reads(gen.attr("of")) || reads(plus.as_ref().map(|offset| offset.column.as_str()))
            }
            // `row=` reads whatever the CSV line has there; a plain read refuses a blank cell.
            "file" => !gen.attr_or("row", "").trimmed().is_empty(),
            // The service decides what a line holds.
            "http" => true,
            _ => false,
        }
    }

    fn holds_list(&self, name: &str, scope: &Scope<'a>) -> bool {
        resolve(name, scope, self.pools).is_some_and(|source| {
            source.list
                || source.named().is_some_and(|one| match one.made_by {
                    MadeBy::Spec(spec) => spec_holds_list(spec),
                    MadeBy::Field(gen) => list_separator(gen).is_some(),
                    MadeBy::Text(_) => false,
                })
        })
    }
}

/// Is the column a count that is never 0 — a `number` whose every value is above it?
fn at_least_one(name: &str, scope: &Scope<'_>) -> bool {
    named(name, scope)
        .and_then(|one| one.gen())
        .is_some_and(|gen| {
            gen.gen_type == "number"
                && gen.attr("distribution").is_none()
                && number::every_value_above(&gen.attrs, 0)
        })
}

/// Has a `<switch>` with no `<default>` an entry for every value its subject takes?
///
/// Known for a plain list; any other subject may hold a value nobody wrote down.
fn answers_everything(switch: &Switch, scope: &Scope<'_>) -> bool {
    let subject = named(&switch.on, scope).and_then(|one| one.gen());
    let Some(gen) = subject.filter(|gen| gen.gen_type == "text") else {
        return false;
    };
    if gen.attr("mask").is_some() || gen.attr("case").is_some_and(is_case_transform) {
        return false;
    }
    let keys: BTreeSet<&str> = switch
        .entries
        .iter()
        .flat_map(|entry| entry.keys.iter().map(String::as_str))
        .collect();
    gen.attr_or("value", "")
        .split(',')
        .all(|item| keys.contains(item.trimmed()))
}

/// A flag is written for every row its column has, a row whose value went missing included.
fn flag_can_be_blank(name: &str, owner: &Named<'_>) -> bool {
    // `repeat="0..2"` may make no element at all, and then there is nothing to label.
    let labels_nothing = |gen: &Gen| {
        writes_flag(gen, name)
            && matches!(repeat::parse(&gen.attrs), Ok(Some(spec)) if spec.min == 0)
    };
    owner.filtered()
        || owner.gen().is_some_and(labels_nothing)
        || owner.branches().is_some_and(|branches| {
            branches.iter().all(|branch| branch.if_expr.is_some())
                || branches.iter().any(|branch| labels_nothing(&branch.gen))
        })
}
