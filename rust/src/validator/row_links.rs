//! The ways a `row=` link stops linking anything: a mixed `order=`, members reading different files,
//! and members reading one file two ways.
//!
//! `row="k"` exists to keep a record together: every generator carrying the key reads the SAME line
//! of the CSV, so `first_name` and `last_name` belong to one person. The members are free to stand
//! in different sequences and in the cases of a `<mix>` or a `<switch>`, so all of this is asked
//! once the whole `<env>` has been walked. The order used to be asked of one sequence at a time,
//! and the same link written over two of them passed.

use crate::format::whitespace::Trimmed;
use crate::generators::file;
use crate::parser::ast::Element;

/// A `<gen>` carrying a `row=`, and the table its rows are.
pub(super) struct Member {
    /// A `<pool>` by name, or `None` for the run's own rows. A pool numbers its members apart from
    /// the run's rows, so one key in both is two links.
    pub table: Option<String>,
    pub gen: Element,
}

impl Member {
    fn text(&self, name: &str) -> &str {
        self.gen.attr_value(name).unwrap_or("").trimmed()
    }
}

/// One complaint, and the attribute of `gen` it is about.
pub(super) struct Problem<'a> {
    pub code: &'static str,
    pub message: String,
    pub hint: &'static str,
    pub gen: &'a Element,
    pub attr: &'static str,
}

pub(super) fn check(members: &[Member]) -> Vec<Problem<'_>> {
    // A link is a key with more than one member, in the order the keys are met.
    let mut links: Vec<Vec<&Member>> = Vec::new();
    for member in members {
        let same = |other: &&Member| {
            other.table == member.table && other.text("row") == member.text("row")
        };
        match links.iter_mut().find(|link| link.first().is_some_and(same)) {
            Some(link) => link.push(member),
            None => links.push(vec![member]),
        }
    }
    links.retain(|link| link.len() > 1);
    let orders = links.iter().filter_map(|link| order(link));
    orders
        .chain(links.iter().flat_map(|link| source(link)))
        .collect()
}

/// `order="sequential"` on SOME members of a link.
///
/// It picks a line too — by the row's position. Two rules choosing the same line, and only one can
/// win: measured on the files guide's own users.csv, John was paired with Johnson when John is
/// Smith. Narrow on purpose: when EVERY member is sequential they agree and the records hold.
fn order<'a>(link: &[&'a Member]) -> Option<Problem<'a>> {
    let mut walking = link.iter().filter(|m| m.text("order") == "sequential");
    let first = walking.next()?;
    let walks = 1 + walking.count();
    if walks == link.len() {
        return None;
    }
    Some(Problem {
        code: "TDC282",
        message: format!(
            "order=\"sequential\" on part of the row=\"{}\" link: {walks} of {} members walk the \
             file in order and {} pick a line per record, so they stop reading the same line",
            first.text("row"),
            link.len(),
            link.len() - walks
        ),
        hint: "row= exists to keep the fields of one record together. Either give every member of \
               the link order=\"sequential\", so they walk in step, or drop it from this one.",
        gen: &first.gen,
        attr: "order",
    })
}

/// Members of one link that read DIFFERENT files, or one file two ways.
///
/// One line of one file is what a link is, so two files under one key is not a request the engine
/// can grant — and the two engines did not agree on how to fail it. The in-memory engine threw
/// `row link "k" cannot mix different file sources`: no code, no line, no file. The streaming
/// engine granted it, pairing the two files by proportion, which for a 3-row file and a 2-row file
/// gave ann/10, ann/10, ann/10, cal/20 — a join nobody asked for, printed as data. Two members
/// legitimately read different columns of one file; that is what makes it a record.
fn source<'a>(link: &[&'a Member]) -> Vec<Problem<'a>> {
    let Some((first, rest)) = link.split_first() else {
        return Vec::new();
    };
    let mut problems = Vec::new();
    for member in rest {
        if member.text("src") == first.text("src") {
            problems.extend(reading(first, member));
        } else if member.gen.attr("src").is_some() {
            problems.push(Problem {
                code: "TDC298",
                message: format!(
                    "row=\"{}\" links two different files: this one reads \"{}\" and another \
                     member reads \"{}\"",
                    member.text("row"),
                    member.text("src"),
                    first.text("src")
                ),
                hint: "A link is one LINE of one file, so there is no line that belongs to both. \
                       Point every member of the link at the same src=, or give this one its own \
                       row= key.",
                gen: &member.gen,
                attr: "src",
            });
        }
    }
    problems
}

/// Members of one link that read ONE file two ways.
///
/// `column="first_name"` always skips the heading line, and `column="2"` counts it as data unless
/// `header="true"` says otherwise — so line 3 of one is line 4 of the other, and James was printed
/// beside Smith of the next record. Two delimiters cut the same line into different cells. What is
/// compared is what the run will do, not the attributes: a named column agrees with a numbered one
/// that has `header="true"`, and `delimiter="comma"` with no delimiter at all.
fn reading<'a>(first: &Member, member: &'a Member) -> Vec<Problem<'a>> {
    let one = file::csv_reading(&first.gen.attr_map());
    let other = file::csv_reading(&member.gen.attr_map());
    let (Some(one), Some(other)) = (one, other) else {
        return Vec::new();
    };
    let intro = format!("row=\"{}\" reads one file two ways: ", member.text("row"));
    let at = |attr: &'static str| match member.gen.attr(attr) {
        Some(_) => attr,
        None => "row",
    };
    let mut problems = Vec::new();
    if one.1 != other.1 {
        let (here, there) = if other.1 {
            ("skips", "reads")
        } else {
            ("reads", "skips")
        };
        problems.push(Problem {
            code: "TDC298",
            message: format!(
                "{intro}this member {here} the first line and another member {there} it"
            ),
            hint:
                "A link is one LINE of one file, and these two count the lines differently, so a \
                   record would be made of two. A column named by its heading always skips the \
                   first line; give every numbered one in the link header=\"true\", or number \
                   them all.",
            gen: &member.gen,
            attr: at("header"),
        });
    }
    if one.0 != other.0 {
        problems.push(Problem {
            code: "TDC298",
            message: format!(
                "{intro}this member splits a line at \"{}\" and another member at \"{}\"",
                shown(other.0),
                shown(one.0)
            ),
            hint: "A link is one LINE of one file, cut into cells one way. Give every member of \
                   the link the same delimiter=.",
            gen: &member.gen,
            attr: at("delimiter"),
        });
    }
    problems
}

/// A tab is printed the way `delimiter=` writes it.
fn shown(delimiter: char) -> String {
    match delimiter {
        '\t' => "\\t".to_string(),
        other => other.to_string(),
    }
}
