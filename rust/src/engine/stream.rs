//! The streaming engine: a row is computed from its own index, and nothing else
//! is kept.
//!
//! The in-memory engine materialises every column before writing a byte, so a
//! run costs memory proportional to its size. That is the right trade for a
//! thousand rows and impossible for a billion. Here each value is a function of
//! the row number, so memory is proportional to the width of one row and a file
//! of any length costs the same.
//!
//! Two things make that possible: draws keyed by `seed | stream | index` instead
//! of taken in order ([`crate::prng`]), and decks ([`crate::distribution::deck`]).
//! A deck is what keeps an exact `percent=` exact — a fixed window of cards holding
//! each share exactly, shuffled per window by a bijection nobody has to
//! materialise, so row `i` reads its card from `i` alone and never from the run's
//! length. The same trick carries everything that divides a column into shares.
//!
//! Columns here are DATA rather than closures. The reference builds a closure
//! per column that captures the engine; a Rust closure cannot borrow the engine
//! it is stored in, so a column says what it is and the engine evaluates it. The
//! shape of the computation is the same, and a column that reads another column
//! — a `<compute>`, an `if=` — simply calls back into the engine.
//!
//! What this engine will not do, it refuses by name rather than approximating. A
//! weighted choice inside `advanced_regex`, a percent-weighted `uniq`, a running
//! total: each needs the whole column at once, and answering from one row would
//! produce data that looks right and is not. Those configs belong to another
//! engine, and the router sends them there.

use std::borrow::Cow;
use std::cell::{Cell as Slot, RefCell};
use std::collections::{BTreeMap, HashMap};
use std::sync::Arc;

use super::dealt_parts::{parts_of_cell, tells_parts, KnownFirmness};
use super::distinct_shares::{self, keeping_pick, JointDecks, Stands};
use super::drawn_values::{drawn_gen, drawn_name, GroupsToSettle};
use super::dynamic_template::ByAddress;
use super::group_members::{has_flag, uniq_tag, unless_blank, Stance};
use super::held_elements::{Dealt, Held, HeldAt, HeldColumn};
use super::memory::{self, Env, Neighbours};
use super::pack_generator;
use super::pack_redraw::{self, Again, Body, Redraws};
use super::per_row::Stream;
use super::redraw::Cell;
use super::repeat_shares::LengthGroups;
use super::row_pool;
use super::stream_domain::{
    dealt_partition, domain_of, parent_of, Domain, LaidDeck, ParentCapable, ParentQuestion,
    Partition,
};
use super::stream_partitions::{
    branch_domain, conditional_partition, nested_switch_partition, switch_partition,
};
use super::stream_refusals;
use super::switch_branches::bodies;
use super::{invalid, unsupported, EngineError, EngineResult, RowSource};
use crate::compute;
use crate::date::{self, kept};
use crate::distribution::deck;
use crate::engine::exact_uniq;
use crate::expr::evaluate;
use crate::expr::match_key::match_key;
use crate::format::interpolate::{self, Lookup};
use crate::format::transforms;
use crate::format::whitespace::{self, Trimmed};
use crate::generators::date_offset::{self, Instant, NO_DATE};
use crate::generators::{file, formula, imperfections, number, quantile, repeat};
use crate::model::{
    Branch, Case, CasePart, Config, ConstantField, Field, Gen, Item, Line, Mix, RowPoolSpec,
    SequenceSpec, Source, Switch,
};
use crate::numbers;
use crate::packs::dynamic_address::is_dynamic_template;
use crate::packs::DataPacks;
use crate::parser::ast::Element;
use crate::pattern::PatternGen;
use crate::prng::seekable;
use crate::sequence::cell_notes::DealtPart;
use crate::sequence::composed::{composes_own_value, named_fields, uniq_fields, uniq_needs_column};
use crate::sequence::distinct_repair::{
    cell_gens, redraw_until_fresh_at, repeats_on_row, settle_row, Firmness, Keep, MissingText,
    RowCell,
};
use crate::sequence::instants;
use crate::sequence::list_items::{items_of_cell, list_separator, sole_item, sole_part, Separator};
use crate::sequence::pool::{self, PoolTable};
use crate::sequence::row_link_scope;
use crate::sequence::settled_cells::{source_rows, Drawn};
use crate::sequence::uniq_blocks::{Filled, GroupTies, RowKey, RowReader};
use crate::sequence::uniq_redraw::{redrawn_cell_at, Kept, UniqCells};
use crate::stats::timeseries;

// ── the pieces a column is made of ───────────────────────────────────────────

/// The per-row passes an inline-built value still needs: outliers, blanks,
/// formatting.
#[derive(Clone, Debug)]
struct Modifier {
    stream: String,
    element_draws: usize,
    anomaly: Option<imperfections::Anomaly>,
    missing: Option<imperfections::Missing>,
    mask: Option<String>,
    case: Option<String>,
}

/// A LISTED column — a `text` list, a weighted or plain pack, a weighted or plain file — dealt
/// from a deck, resolved one row at a time.
///
/// Row `i` is dealt the card at its population index; nothing about the run's length enters it,
/// so the first N rows of a longer run are the rows of a run of N. It is also the one column that
/// is both a value and a parent: its deck says which rows a `parent=` child or a `<switch>`
/// branch takes, and how many of them came before (see [`ParentCapable`]).
#[derive(Clone, Debug)]
struct Quota {
    /// Needed by `distinct`, whose per-row draw comes off a `#dist` sub-stream of this id —
    /// the same one the in-memory engine uses, which is what makes the two agree.
    stream_id: String,
    values: Arc<Vec<String>>,
    /// The deck's integer weights, which a `distinct` row also draws by, exactly as the
    /// in-memory engine does.
    weights: Arc<[u64]>,
    deck: std::rc::Rc<LaidDeck>,
    domain: Domain,
    repeat: Option<repeat::Spec>,
    /// The lengths of a repeating column, dealt in windows of their own.
    deal: Option<std::rc::Rc<repeat::Deal>>,
    modifier: Option<Modifier>,
}

/// Draw one of `candidates` for `row`, on the reference's own stream.
///
/// Attempt 0 is the plain stream, so a reference in no group produces exactly
/// what it always did. A repair draw is a NEW stream named for the attempt.
/// Both names are part of the cross-language contract.
fn draw_pool_member(
    seed: &str,
    reference: &str,
    candidates: &[usize],
    row: i32,
    attempt: usize,
) -> usize {
    let stream = if attempt == 0 {
        pool::ref_stream(reference)
    } else {
        format!("{}#ed{attempt}", pool::ref_stream(reference))
    };
    let slot = seekable::next_int(seed, &stream, row, candidates.len() as i32) as usize;
    candidates.get(slot).copied().unwrap_or(0)
}

/// Everything one reference needs to answer "which member for this row".
///
/// Cloned into a group so a sibling can be replayed without going back to the
/// config: the group asks each reference before it what it took, and that is a
/// question about the pick, not about any column.
#[derive(Clone)]
struct PoolRefParams {
    name: String,
    table: std::rc::Rc<PoolTable>,
    filter: String,
    equality: Option<(String, String)>,
    buckets: Option<std::rc::Rc<BTreeMap<String, Vec<usize>>>>,
    /// The rows the reference covers: every one, or the ones its `parent=` names.
    domain: Domain,
}

/// Where the cells of a column that can hold a list are cut, answered one row at a time — the
/// streaming form of [`list_items::Cuts`](crate::sequence::list_items::Cuts).
///
/// Kept beside the column and never inside it: only a list function asks, so every other read of
/// the column costs what it did.
#[derive(Clone, Debug)]
enum Cut {
    /// One `<gen>` made every row.
    Same(Separator),
    /// The branch or the case a row took says; `None` for one that makes a single value.
    Parts {
        rows: std::rc::Rc<Partition>,
        parts: Vec<Option<Cut>>,
    },
    /// A member of an env-level `<distinct>`: a row drawn again is joined as its new draw is.
    Distinct {
        group: std::rc::Rc<DistinctGroup>,
        at: usize,
        before: Box<Cut>,
    },
    /// A member of an env-level `<uniq>`: a row holds the cell of row `from[row]`, and a cell drawn
    /// again is joined as its new draw is.
    Uniq {
        group: std::rc::Rc<UniqGroup>,
        at: usize,
        before: Box<Cut>,
        from: std::rc::Rc<HashMap<usize, usize>>,
    },
}

impl Cut {
    fn of_gen(gen: &Gen) -> Option<Self> {
        list_separator(gen).map(Self::Same)
    }

    /// `None` when no part makes a list, so the column holds none at all.
    fn of_parts(rows: &std::rc::Rc<Partition>, parts: Vec<Option<Self>>) -> Option<Self> {
        let rows = rows.clone();
        parts
            .iter()
            .any(Option::is_some)
            .then_some(Self::Parts { rows, parts })
    }
}

#[derive(Clone, Debug)]
enum Column {
    Count,
    First,
    Last,
    Total,
    /// One field of the member a `<gen type="pool">` hands this row.
    ///
    /// A pool is small and computed before the run starts, so it never threatens
    /// bounded memory: what streams is the two thousand patients, not the thirty
    /// doctors. And because the member pick is seekable by row, row 900,000 gets
    /// its doctor without the 899,999 before it existing.
    PoolField {
        table: std::rc::Rc<PoolTable>,
        reference: String,
        field: String,
        filter: String,
        /// `field == Column` bucketed once, so a row costs a map lookup.
        equality: Option<(String, String)>,
        buckets: Option<std::rc::Rc<BTreeMap<String, Vec<usize>>>>,
        domain: Domain,
    },
    /// `read="quantile" sample="exact"` — the row's point on the sorted sample comes
    /// from a scatter over the WHOLE run, so it cannot go down the generic per-row path
    /// (which is handed a count of one and would give every row the median).
    ///
    /// The DRAWN form needs no variant: it is one uniform per row, and the generic path
    /// answers it identically.
    QuantileSweep {
        domain: Domain,
        source: std::rc::Rc<quantile::Source>,
        decimals: usize,
        /// The key its strata are dealt with.
        key: u32,
        stream: String,
        modifier: Option<Modifier>,
    },
    /// `order="sequential"` — row r takes element r mod N, so it needs no draw.
    Sequential {
        domain: Domain,
        list: Vec<String>,
        cycle: bool,
        /// A fixed `repeat="N"`: the row walks N values instead of one, element
        /// k of row r taking source index `r * N + k`. `None` is one value per
        /// row. Only a fixed repeat reaches here — a ranged one has no stride,
        /// and the validator refuses it.
        walk: Option<crate::generators::repeat::Spec>,
        /// Applied to each element of a walked row on its own, as on any repeating column.
        modifier: Option<Modifier>,
    },
    /// The `anomaly_flag` beside a walked repeat: a list of labels parallel to the row's
    /// elements, decided off the same `#anom`/`#miss` draws the value's modifier takes (see
    /// `element_labels`). A single keyed flag could not say which element spiked.
    WalkFlag {
        domain: Domain,
        list: Vec<String>,
        cycle: bool,
        walk: repeat::Spec,
        modifier: Option<Modifier>,
    },
    /// The same rule over a date range. The axis is arithmetic rather than a
    /// list, which is what lets this stay seekable and bounded however long the
    /// range is.
    WalkedDate {
        domain: Domain,
        axis: std::rc::Rc<date::gen::Axis>,
        cycle: bool,
        modifier: Option<Modifier>,
    },
    Counter {
        domain: Domain,
        /// The generator's own attributes, so the streaming answer comes from the same
        /// code the in-memory one does — including a fractional `value=`/`step=`.
        attrs: BTreeMap<String, String>,
        up: bool,
        modifier: Option<Modifier>,
    },
    Timeseries {
        domain: Domain,
        spec: timeseries::Spec,
        stream: String,
        modifier: Option<Modifier>,
    },
    Pattern {
        domain: Domain,
        drawing: Box<PatternGen>,
        stream: String,
        modifier: Option<Modifier>,
    },
    Quota(Box<Quota>),
    /// The `anomaly_flag` beside an exactly-apportioned column that REPEATS: a list of labels
    /// parallel to its elements. Without `repeat=` the column takes the keyed `AnomalyFlag`.
    ///
    /// This path used to publish no flag at all, so a declared
    /// `anomaly_flag="Bad"` registered nothing and `${{Bad}}` reached the output
    /// as its own literal text — a column of `${{Bad}}` in the data, from a
    /// config the in-memory engine renders correctly. The value and the anomaly
    /// draw are both functions of the row here, so the flag is computable one row
    /// at a time like everything else on this engine.
    QuotaFlag(Box<Quota>),
    /// `length="2,10-12" percent="85,15"` — the group is a quota, the digits are
    /// still the row's own draw.
    LengthGroups {
        domain: Domain,
        gen: Gen,
        choices: Vec<number::LengthChoice>,
        deck: std::rc::Rc<LaidDeck>,
        stream: String,
        modifier: Option<Modifier>,
    },
    /// With `repeat`, each element of the cell is an independent draw on a
    /// stream of its own.
    Repeated {
        domain: Domain,
        gen: Gen,
        separator: String,
        /// `accumulate=`, or `None`. Never applied to the flag list below: a
        /// running total of true/false would mean nothing.
        accumulate: Option<String>,
        deal: std::rc::Rc<repeat::Deal>,
        stream: String,
        /// `distinct="true"`: the row's values are drawn without replacement. A drawn
        /// generator has no pool to draw down, so this is bounded rejection sampling.
        distinct: bool,
        /// What `missing=` prints in an element, which never collides under `distinct`.
        missed: MissingText,
        /// A number whose length group is dealt over the elements.
        groups: Option<LengthGroups>,
        /// The flag column rather than the value column: a parallel LIST of
        /// booleans, because one boolean could not say which element spiked.
        flags: bool,
    },
    /// With `repeat`, a pack whose body keeps a share: each element reads the body at its slot, so
    /// the share holds over the elements.
    RepeatedBody {
        domain: Domain,
        /// The body with nothing applied, one cell per slot.
        body: Box<Column>,
        spec: repeat::Spec,
        deal: std::rc::Rc<repeat::Deal>,
        modifier: Option<Modifier>,
        redraws: Redraws,
        /// The labels of the elements rather than the elements.
        flags: bool,
    },
    /// `row="key"` — one record of a CSV, the same one for every field on the key.
    LinkedFile {
        domain: Domain,
        source: Box<file::RowSource>,
        stream: String,
        /// Every field of the link stands in one group of rows, so it is counted over that group.
        by_group: bool,
        modifier: Option<Modifier>,
    },
    /// A template whose address a column completes: the rows of each address are a column of their
    /// own, built when a row first names it.
    ByAddress(std::rc::Rc<ByAddress<Built>>),
    /// The `anomaly_flag` beside it: the flag of the address the row reads, `false` from one that
    /// keeps none — the row IS covered, and "no outlier" is the truth about it.
    AddressFlag(std::rc::Rc<ByAddress<Built>>),
    /// Everything else: an independent draw from a generator private to the row.
    Plain {
        domain: Domain,
        gen: Gen,
        stream: String,
    },
    AnomalyFlag {
        domain: Domain,
        gen: Gen,
        stream: String,
        probability: f64,
        /// The column with its modifiers stripped, so the flag can ask what the generator
        /// produced BEFORE `anomaly=`/`missing=` touched it. A spike replaces a NUMBER, so a
        /// selected word is left exactly as it was, and once `missing=` has blanked a cell a
        /// word and a spiked number look alike.
        ///
        /// Present exactly when THIS engine applied the modifiers — on the column's keyed
        /// `#anom` and `#miss` streams — so the flag is decided off those same draws. `None` is
        /// a value drawn whole by the one-row build, whose flag that build decides.
        raw: Option<Box<Column>>,
        /// How much a spike multiplies by, so the flag can tell whether the spike changed
        /// the printed value at all — `0` times anything is still `0`, and a factor of 1
        /// moves nothing — and work out what the row would hold going INTO the blanking
        /// pass, which is what `missing_when="_value …"` asks about.
        factor: f64,
        /// `missing=` as written, or `None` when nothing can go missing. A blanked cell
        /// has no spike to label, and `missing_when=` narrows which cells those are.
        missing: Option<imperfections::Missing>,
    },
    /// `<compute>`, named so that a row it cannot compute says which column it was.
    Compute {
        name: String,
        domain: Domain,
        tree: Box<Element>,
    },
    /// `<gen type="formula">` — arithmetic over this row's other columns.
    ///
    /// Lazy like `Compute`, and for the same reason: it reads siblings and draws nothing,
    /// so the row it belongs to is the only row it needs.
    Formula {
        /// The rows its `parent=` names; every row without one.
        domain: Domain,
        expr: String,
        decimals: Option<usize>,
    },
    /// A composed sequence's own value: its parts, concatenated per row.
    Composed {
        parts: Vec<Part>,
        /// A named field that draws, when no unnamed part does.
        ///
        /// Only read then. It answers the one question the literals cannot —
        /// whether this row is inside the parent's filter — so the ordinary
        /// path costs nothing.
        witness: Option<Box<Column>>,
    },
    /// A pack body planned over the whole column: its own sequences as columns of
    /// their own, and the text they are assembled into.
    ///
    /// The body's columns are OWNED data, which is what makes this possible at
    /// all — a nested engine cannot be kept alive beside its parent here, but the
    /// columns it built can be taken from it and evaluated by this one.
    PackBody {
        /// The rows the column covers: the body is read at each one's population index.
        domain: Domain,
        columns: Overlay,
        output: String,
        inject: std::rc::Rc<str>,
        /// The one column the body prints with nothing around it: its dates are this one's.
        printed: Option<String>,
        /// The seed the nested engine BUILT these columns with. Carried because they are
        /// evaluated by the outer engine, which has a different one — see `scopes`.
        seed: std::rc::Rc<str>,
        /// The naming `<gen>`'s own `missing=`/`anomaly=`/`mask=`/`case=`, applied to the
        /// assembled value under the OUTER seed, as for any column this engine lays out.
        modifier: Option<Modifier>,
        redraws: Redraws,
    },
    /// A column of a pack's body whose cells are drawn again ([`pack_redraw`]).
    DrawnAgain(Box<DrawnAgain>),
    /// A pattern with a weighted choice, or the `anomaly_flag` beside it.
    Choices {
        walk: std::rc::Rc<Choices>,
        flag: bool,
    },
    /// A literal piece of a `<case>` body.
    Text(String),
    /// A `<data>` inside a `<case>` that holds `${{…}}`: resolved per row against
    /// the row's own columns, the way the in-memory engine resolves it.
    CaseText(String),
    /// One column of an exact-uniq arrangement: its quota walk, plus whatever
    /// the collision repair moved.
    ExactUniq(Box<exact_uniq::Resolver>),
    /// A column an env-level `<uniq>` settled: the column as it was drawn, plus the cells the
    /// group drew again and the handful of rows it moved.
    ///
    /// A wrapper rather than a rebuild, because the members of an env-level
    /// group are ordinary sequences built by every other path in this engine —
    /// the group changes a few hundred values, not how a column is made.
    EnvUniq {
        group: std::rc::Rc<UniqGroup>,
        at: usize,
        overrides: std::rc::Rc<BTreeMap<i32, String>>,
        /// The row each moved cell came from, for a column that keeps something beside its text;
        /// a row not here holds its own.
        from: std::rc::Rc<HashMap<usize, usize>>,
    },
    /// A value the whole domain shares — an empty `<mix>`, and its flag.
    Constant {
        domain: Domain,
        text: String,
    },
    /// `<mix percent="80,20">` — several ways to build one value, in stated proportions — or a
    /// `<switch>`: the row's part of `rows` decides which body it takes.
    Cases {
        rows: std::rc::Rc<Partition>,
        cases: Vec<Vec<Column>>,
    },
    /// The `flag=` beside a `<mix>`: whether the case the row was dealt declared itself
    /// anomalous. It reads the SAME deal the value does, so the two cannot disagree on any row —
    /// that is the point of a ground-truth column.
    MixFlag {
        rows: std::rc::Rc<Partition>,
        anomaly: Vec<bool>,
    },
    /// `<gen if="…">` branches: the first one whose condition holds produces the row.
    Branches {
        rows: std::rc::Rc<Partition>,
        branches: Vec<Column>,
    },
    /// The `anomaly_flag` beside `if=` branches: the flag of the branch that produced the row,
    /// `false` from a branch that declares none by this name — the row IS covered, and "no
    /// outlier" is the truth about it.
    BranchFlag {
        rows: std::rc::Rc<Partition>,
        flags: Vec<Option<Column>>,
    },
    /// A member of a `<distinct>` group, repaired against the others.
    Distinct {
        group: std::rc::Rc<DistinctGroup>,
        at: usize,
    },
    /// One field of a per-row pool: the members of the row's table, joined with a comma.
    ///
    /// The table is built when a row first asks and kept until another row does, so the fields
    /// a row reads come from one build of it and nothing is held for any other row.
    RowPoolField {
        pool: std::rc::Rc<row_pool::Access>,
        field: String,
    },
    /// `Name._length` — how many members the row's table holds.
    RowPoolLength {
        pool: std::rc::Rc<row_pool::Access>,
    },
    /// `Name._renewed` of a pool shared by a group of rows — whether this row starts a group.
    RowPoolRenewed {
        pool: std::rc::Rc<row_pool::Access>,
    },
    /// One field of the member a `<gen type="pool">` takes out of the row's GROUP table.
    ///
    /// The fields of one reference share `pick`, so a row's fields come from one draw and a
    /// filter's buckets are worked out once per table.
    GroupPoolField {
        pool: std::rc::Rc<row_pool::Access>,
        reference: String,
        field: String,
        filter: String,
        pick: std::rc::Rc<GroupPick>,
        domain: Domain,
    },
    /// `<gen type="date" of="…">` — a date measured from row `i` of another column and nothing
    /// else, so it is answered a row at a time like a formula.
    DateOffset(Box<Offset>),
}

/// A date offset, as the streaming engines measure it: row by row, with the same keyed draw the
/// in-memory engine makes.
#[derive(Clone, Debug)]
struct Offset {
    /// The column the messages name.
    name: String,
    /// The stream a ranged `plus=` draws from: the column's own name, or a branch's stream.
    stream: String,
    gen: Gen,
    /// The rows it covers: a branch's, the ones a `parent=` names, or every one.
    domain: Domain,
    /// The redraw the distance is drawn again for ([`pack_redraw`]).
    again: Option<std::rc::Rc<str>>,
    /// The last row measured and where it landed, so the text and the instant a later offset
    /// reads cost one measurement between them.
    last: RefCell<Option<(i32, Option<date::PlainDateTime>)>>,
}

/// A column of a pack's body, and what it takes to draw its cells again.
#[derive(Clone, Debug)]
struct DrawnAgain {
    /// The column as it was drawn first.
    was: Column,
    /// Its generator, which leaves no cell blank.
    gen: Gen,
    missed: MissingText,
    /// Does a `missing_when=` say which cells may be blank?
    conditional: bool,
    looseness: Firmness,
    /// The stream the new draws are made on.
    stream: String,
    from: Firmness,
}

/// A pattern with a weighted choice, whose branches are dealt to the rows one after another.
///
/// Only the body of a pack built to draw a cell of it again has one: the streaming engines refuse
/// the pattern, whose row 900,000,000 takes the walk of every row before it.
#[derive(Debug)]
struct Choices {
    gen: Gen,
    stream: String,
    domain: Domain,
    held: std::rc::Rc<HeldColumn>,
    /// The lengths, when it is a list.
    deal: Option<repeat::Deal>,
    /// The first row the walk has not looked at.
    next: Slot<i32>,
}

/// The columns of a pack's body.
#[derive(Clone, Debug)]
pub(super) struct BodyColumns(Overlay);

/// Columns that stand before the run's own while something is being read, with where their lists
/// are cut.
#[derive(Debug)]
struct Shelf {
    columns: BTreeMap<String, Column>,
    lists: BTreeMap<String, Cut>,
}

type Overlay = std::rc::Rc<Shelf>;

/// What the names of the value being read mean, when they are not all the run's columns.
enum Scope {
    /// A pack body: its values are drawn with its own seed, and its names are its own sequences.
    Body {
        seed: std::rc::Rc<str>,
        /// The marker its texts name a sequence with.
        inject: std::rc::Rc<str>,
        columns: Overlay,
    },
    /// A member of an env-level group: its fellow members as they were drawn, and every other
    /// column as it is. A repaired cell is worked out from all the members of its row, so a
    /// member that read a repaired one would wait for itself.
    Fellows(Overlay),
}

/// What one reference to a group pool keeps between reads: the filter's equality and buckets
/// for the last table it met, and the member the last row took.
#[derive(Debug, Default)]
struct GroupPick {
    #[allow(clippy::type_complexity)]
    picker: RefCell<
        Option<(
            std::rc::Rc<PoolTable>,
            Option<(String, String)>,
            Option<std::rc::Rc<BTreeMap<String, Vec<usize>>>>,
        )>,
    >,
    last: RefCell<Option<(i32, Option<(std::rc::Rc<PoolTable>, usize)>)>>,
}

/// One piece of a composed value: a literal, or a column drawn per row.
#[derive(Clone, Debug)]
enum Part {
    Text(String),
    Column(Box<Column>),
}

/// The generator of a value that has text around it: a member of a group has no more than one.
fn only_column(parts: &[Part]) -> Option<&Column> {
    parts.iter().find_map(|part| match part {
        Part::Column(column) => Some(&**column),
        Part::Text(_) => None,
    })
}

/// One member of a `<distinct>` or a `<uniq>` group: the column it would have had, and what it is
/// drawn from again when it collides.
#[derive(Clone, Debug)]
struct GroupMember {
    /// The column's name in the run — `Name`, or `Name.field` — and the one the refusal gives.
    column: String,
    name: String,
    base: Box<Column>,
    /// What `missing=` prints in its cell, which never collides in a `<distinct>`.
    missed: MissingText,
    /// How firmly its cell stands when another member holds its text.
    stands: Stands,
    /// Does its cell have parts to tell apart?
    in_parts: bool,
    known: KnownFirmness,
    /// A named field is a sequence of its one generator here, so both kinds of group redraw a
    /// member through the same code — the in-memory engine's own.
    spec: std::rc::Rc<SequenceSpec>,
}

/// One member's cell in a settled row.
#[derive(Debug)]
enum Repaired {
    /// The value it had; `None` on a row its `parent=` leaves out.
    Kept(Option<String>),
    Redrawn(Drawn),
}

impl Repaired {
    fn value(&self) -> Option<&str> {
        match self {
            Repaired::Kept(value) => value.as_deref(),
            Repaired::Redrawn(drawn) => Some(&drawn.value),
        }
    }
}

/// The `<distinct>` groups of one compound column, or one env-level group.
#[derive(Debug)]
struct DistinctGroup {
    members: Vec<GroupMember>,
    /// The groups, as positions in `members`.
    groups: Vec<Vec<usize>>,
    /// What the streams of the redraws are called: `d` for the fields of a record, `ed` for
    /// sequences.
    tag: &'static str,
    /// The first half of the complaint, which differs between a compound's
    /// group and an env-level one.
    complaint: String,
    /// The members of an env-level group as they were drawn — see [`Scope::Fellows`].
    drawn: Option<Overlay>,
    /// The last row settled: its members are asked for one after another.
    last: RefCell<Option<(i32, std::rc::Rc<Vec<Repaired>>)>>,
}

/// An env-level `<uniq>` group once its records are settled.
#[derive(Debug)]
struct UniqGroup {
    members: Vec<GroupMember>,
    /// Each row some cell of which was drawn again, with the attempt.
    redrawn: HashMap<usize, usize>,
    /// The members as they were drawn — see [`Scope::Fellows`].
    drawn: Overlay,
}

/// The cells of a `<uniq>` group, by row.
struct UniqRows<'a, 'e> {
    engine: &'a StreamEngine<'e>,
    members: &'a [GroupMember],
    /// The last cell each member was asked for: a cell is drawn again many times.
    last: RefCell<Vec<Option<LastCell<'a>>>>,
}

type LastCell<'a> = (usize, std::rc::Rc<Stance<'a>>);

impl<'a, 'e> UniqRows<'a, 'e> {
    fn of(engine: &'a StreamEngine<'e>, members: &'a [GroupMember]) -> Self {
        Self {
            engine,
            members,
            last: RefCell::new(members.iter().map(|_| None).collect()),
        }
    }

    fn on_row(&self, m: usize, row: usize) -> EngineResult<std::rc::Rc<Stance<'a>>> {
        if let Some((held, stance)) = &self.last.borrow()[m] {
            if *held == row {
                return Ok(stance.clone());
            }
        }
        let stance = self.engine.stance_of(&self.members[m], row as i32)?;
        let stance = std::rc::Rc::new(stance);
        self.last.borrow_mut()[m] = Some((row, stance.clone()));
        Ok(stance)
    }
}

impl UniqCells for UniqRows<'_, '_> {
    fn at(&self, m: usize, row: usize) -> EngineResult<String> {
        let value = self.engine.value_of(&self.members[m].base, row as i32)?;
        Ok(value.unwrap_or_default())
    }

    fn free(&self, m: usize, row: usize) -> EngineResult<bool> {
        let member = &self.members[m];
        let value = self.at(m, row)?;
        if value.is_empty()
            || member.missed.is(&value)
            || cell_gens(&member.spec).into_iter().any(has_flag)
        {
            return Ok(false);
        }
        Ok(self.on_row(m, row)?.firmness == Firmness::Drawn)
    }

    fn kept(&self, m: usize, row: usize) -> EngineResult<Kept> {
        Ok(self.on_row(m, row)?.kept())
    }

    fn redraw(&self, m: usize, row: usize, attempt: usize) -> EngineResult<Option<Drawn>> {
        let (member, stance, tag) = (&self.members[m], self.on_row(m, row)?, uniq_tag(attempt));
        let drawn = self
            .engine
            .redraw(member, &stance, &tag, Keep::Dealt, row as i32)?;
        Ok(unless_blank(drawn, &member.missed))
    }
}

// ── the engine ───────────────────────────────────────────────────────────────

pub struct StreamEngine<'a> {
    env: Env<'a>,
    /// What this run says about itself while it is still going, if anyone asked.
    on_progress: crate::engine::Watch<'a>,
    seed: std::rc::Rc<str>,
    /// The seed a value is drawn with RIGHT NOW, when it is not the run's own.
    ///
    /// A pack body is built by a nested engine with its own seed — `{run seed}|{column}` — but
    /// the columns it produced are handed back to THIS engine to evaluate, because a nested
    /// engine cannot be kept alive beside its parent here. So everything the body decided at
    /// BUILD time was keyed correctly and everything it drew at VALUE time was keyed by the
    /// outer seed, which is no seed of the body's at all. Measured: a `<mix>` inside a pack body
    /// gave the same six values whatever the column was called, and the same six a plain config
    /// gives — the body seed reached nothing. A stack rather than one slot, because a pack body
    /// may draw from a pack whose body is one too.
    ///
    /// What a name means travels with it: inside a body it is one of the body's sequences, never
    /// the run's.
    scopes: std::cell::RefCell<Vec<Scope>>,
    /// The row each column last answered by name, and what it answered.
    ///
    /// A row asks for one column more than once — `if="Hash == ''"` and the line both read
    /// `Hash` — and each read drew it from scratch. Every column is a function of the row alone,
    /// so the second read on the same row takes the kept answer. Only while no pack body is
    /// being evaluated: inside one the same name is drawn under the body's seed, and that is
    /// not the answer the run itself would give.
    last_read: std::cell::RefCell<HashMap<String, (i32, Option<String>)>>,
    /// For each column an `http` sends as `in=`, its recent rows: row `i` in slot `i % len`. A
    /// batch reads its input rows ahead of the line, and without this each was drawn again when
    /// the line reached it. See [`http_column::input_windows`].
    input_rings: HashMap<String, std::cell::RefCell<Vec<(i32, Option<String>)>>>,
    count: i32,
    columns: BTreeMap<String, Column>,
    order: Vec<String>,
    /// The columns dealt from a list, whose deck numbers the rows of a child, a branch or a case.
    parents: BTreeMap<String, ParentCapable>,
    /// The columns whose draw is kept beside their cells, under [`drawn_name`].
    drawn: std::collections::BTreeSet<String>,
    /// The env-level groups the build has not passed yet.
    groups: GroupsToSettle,
    sequence_names: Vec<String>,
    /// Whether a `uniq` sequence is built to its exact shares and verified, or
    /// given uniform combinations.
    ///
    /// The one setting that separates engine 3 from engine 2. Everything else
    /// about them is the same code, which is the point: an engine chosen for its
    /// memory behaviour must not answer differently from the one that was not.
    exact_uniq: bool,
    /// Every pool, computed before anything streams.
    pool_tables: BTreeMap<String, std::rc::Rc<PoolTable>>,
    /// The per-row pools, by name — what an `each` over one walks, and what a list function
    /// reads a field's members from.
    row_pools: BTreeMap<String, std::rc::Rc<row_pool::Access>>,
    /// Where the columns that can hold a list are cut, for the list functions. A pool's fields are
    /// not here: their elements come from the table.
    lists: BTreeMap<String, Cut>,
    /// For a reference inside a config-level `<distinct>`, the whole group in
    /// declaration order — including itself.
    ///
    /// A record has no value of its own to compare, so the group keeps its
    /// promise by IDENTITY: no two of its references hand one row the same
    /// member. Replayed per row rather than materialised, because a pick is a
    /// pure function of the row and bounded memory is the whole point here.
    pool_groups: BTreeMap<String, std::rc::Rc<Vec<PoolRefParams>>>,
    /// Set when the body of a pack is built to draw a cell of it again ([`pack_redraw`]).
    again: RefCell<Option<Again>>,
    /// Set with it, and for the columns it leaves alone too: a weighted choice in a pattern, which
    /// this engine refuses, is walked from the first row on.
    walks_choices: bool,
    /// The loosest generator that made the cell of such a body being read.
    met: Slot<Firmness>,
    /// The first failure a lookup swallowed, waiting to be re-raised.
    ///
    /// Interpolation and the expression layer cannot return a `Result` — they
    /// answer a name with a string — so a cell that fails inside one is recorded
    /// here and raised by the caller that CAN report it. Not every error can be
    /// raised while the columns are built: `cycle="false"` running off the end of
    /// a list is a property of the row, not of the column.
    failure: RefCell<Option<EngineError>>,
}

/// The one refusal sentence, worded as the reference words it.
///
/// `feature` names what was asked for and `name` the sequence that asked; a
/// refusal the reference words its own way goes through [`unsupported`] with
/// that wording instead of through here.
pub(super) fn here<T>(feature: &str, name: &str) -> EngineResult<T> {
    unsupported(&format!(
        "stream mode: {feature} (\"{name}\") is not supported yet — use mode=\"disk\" instead \
         (the router then picks an engine that can), or remove it."
    ))
}

pub fn render(config: &Config, now_millis: i64) -> EngineResult<String> {
    render_in(config, now_millis, None)
}

/// The same, resolving a relative `src=` against the config file's own folder.
pub fn render_in(config: &Config, now_millis: i64, base_dir: Option<&str>) -> EngineResult<String> {
    let packs = DataPacks::discover()?;
    render_in_packs(config, &packs, now_millis, base_dir)
}

/// The same, over packs the caller already holds.
///
/// The caller's packs carry the PROJECT's layers — `tdcv2.config.json` and
/// `--data-path` — and rediscovering here silently dropped them: a generator
/// pack in the user's own folder came back "unknown template path (looked for
/// …)" naming only the bundled root, from engine 2 alone.
pub fn render_in_packs(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
) -> EngineResult<String> {
    let engine = StreamEngine::build(config, packs, now_millis, base_dir)?;
    engine.text_result()
}

/// The run, written into a sink as it is produced, holding one row rather than
/// the whole output.
///
/// This is the entry point a file-bound run wants. `render` above builds the
/// output as one String, which is right for a caller that asked for a String and
/// wrong for one that is about to hand the bytes straight to a file: at two
/// million rows that String, its copy and the materialised cells behind it cost
/// a gigabyte to produce seventy megabytes.
pub fn write_in<W: std::fmt::Write>(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
    out: &mut W,
    on_progress: crate::engine::Watch<'_>,
) -> EngineResult<()> {
    let engine = StreamEngine::build_with(config, packs, now_millis, base_dir, false, on_progress)?;
    engine.write_result(out)
}

/// `std::fmt::Write` reports failure without saying why — the trait has no room
/// for an error. A sink that writes to a file needs somewhere to keep the real
/// cause, so it stores one and this turns the bare failure back into it.
fn write_all<W: std::fmt::Write>(out: &mut W, text: &str) -> EngineResult<()> {
    match out.write_str(text) {
        Ok(()) => Ok(()),
        Err(_) => crate::engine::invalid("cannot write the output"),
    }
}

/// The run as addressable records, computed on demand.
pub fn rows(config: &Config, now_millis: i64) -> EngineResult<StreamRows> {
    let packs = DataPacks::discover()?;
    rows_in(config, &packs, now_millis, None)
}

/// The same, over packs the caller already holds.
pub fn rows_in(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
) -> EngineResult<StreamRows> {
    rows_in_watched(config, packs, now_millis, base_dir, None)
}

/// The same, reporting what it is doing as it goes.
pub fn rows_in_watched(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
    on_progress: crate::engine::Watch<'_>,
) -> EngineResult<StreamRows> {
    let engine =
        StreamEngine::build_to_read_again(config, packs, now_millis, base_dir, false, on_progress)?;
    StreamRows::of(&engine)
}

/// The same again, with `uniq` built exactly rather than uniformly — engine 3.
pub fn rows_exact(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
) -> EngineResult<StreamRows> {
    rows_exact_watched(config, packs, now_millis, base_dir, None)
}

/// The same, reporting what it is doing as it goes.
pub fn rows_exact_watched(
    config: &Config,
    packs: &DataPacks,
    now_millis: i64,
    base_dir: Option<&str>,
    on_progress: crate::engine::Watch<'_>,
) -> EngineResult<StreamRows> {
    let engine =
        StreamEngine::build_to_read_again(config, packs, now_millis, base_dir, true, on_progress)?;
    StreamRows::of(&engine)
}

/// A materialised view, for callers that want [`RowSource`].
///
/// Materialised on purpose: the trait hands out `&str` borrowed from the source,
/// and a value computed on demand has nowhere to live. Streaming callers use
/// [`render`], which is the path that keeps memory flat.
pub struct StreamRows {
    count: usize,
    sequence_names: Vec<String>,
    values: BTreeMap<String, Vec<Option<String>>>,
    /// The elements of every column that can hold a list, kept beside its joined text.
    items: BTreeMap<String, Vec<Vec<String>>>,
    text: String,
}

impl StreamRows {
    fn of(engine: &StreamEngine) -> EngineResult<Self> {
        let mut values = BTreeMap::new();
        let mut items = BTreeMap::new();
        for name in &engine.order {
            let column = &engine.columns[name];
            let mut cells = Vec::with_capacity(engine.count.max(0) as usize);
            for row in 0..engine.count {
                cells.push(engine.value_of(column, row)?);
            }
            values.insert(name.clone(), cells);
            let mut lists = Vec::new();
            for row in 0..engine.count {
                // A column that can hold a list answers on every row, so the first row settles it.
                match engine.elements_at(name, row)? {
                    Some(elements) => lists.push(elements),
                    None => break,
                }
            }
            if !lists.is_empty() {
                items.insert(name.clone(), lists);
            }
        }
        Ok(Self {
            count: engine.count.max(0) as usize,
            sequence_names: engine.sequence_names.clone(),
            values,
            items,
            text: engine.text_result()?,
        })
    }
}

impl RowSource for StreamRows {
    fn count(&self) -> usize {
        self.count
    }

    fn sequence_names(&self) -> &[String] {
        &self.sequence_names
    }

    fn value(&self, column: &str, row: usize) -> Option<&str> {
        self.values.get(column)?.get(row)?.as_deref()
    }

    fn text(&self) -> String {
        self.text.clone()
    }

    fn items(&self, column: &str, row: usize) -> Option<Vec<String>> {
        self.items.get(column)?.get(row).cloned()
    }
}

/// Every sequence of the run by its name.
fn specs_by_name(config: &Config) -> BTreeMap<&str, &SequenceSpec> {
    config
        .sequences
        .iter()
        .map(|s| (s.name.as_str(), s))
        .collect()
}

impl<'a> StreamEngine<'a> {
    pub fn build(
        config: &'a Config,
        packs: &'a DataPacks,
        now_millis: i64,
        base_dir: Option<&'a str>,
    ) -> EngineResult<StreamEngine<'a>> {
        Self::build_with(config, packs, now_millis, base_dir, false, None)
    }

    /// The same, with `exact_uniq` deciding how a `uniq="true"` sequence is
    /// built — which is the whole of engine 3.
    pub fn build_with(
        config: &'a Config,
        packs: &'a DataPacks,
        now_millis: i64,
        base_dir: Option<&'a str>,
        exact_uniq: bool,
        on_progress: crate::engine::Watch<'a>,
    ) -> EngineResult<StreamEngine<'a>> {
        Self::start(config, packs, now_millis, base_dir, exact_uniq, on_progress)?.built()
    }

    /// The same, for a reader that goes over the columns more than once: [`StreamRows`] holds the
    /// records and the text. Every answer of a web service is kept, so that it is asked once and
    /// the two agree.
    fn build_to_read_again(
        config: &'a Config,
        packs: &'a DataPacks,
        now_millis: i64,
        base_dir: Option<&'a str>,
        exact_uniq: bool,
        on_progress: crate::engine::Watch<'a>,
    ) -> EngineResult<StreamEngine<'a>> {
        let mut engine = Self::start(config, packs, now_millis, base_dir, exact_uniq, on_progress)?;
        engine.env.http = crate::generators::http_column::HttpSession::keeping(true);
        engine.built()
    }

    /// The engine with its columns built and the run's checks made.
    fn built(mut self) -> EngineResult<StreamEngine<'a>> {
        let config = self.env.config;
        let engine = &mut self;
        engine.build_columns()?;
        // Env-level <uniq> comes last, for the same reason <distinct> comes
        // second-to-last: the constraint is about a tuple, so every member has
        // to exist before it can be looked at.
        for group in &config.env_uniq_groups {
            engine.apply_env_uniq(group, &specs_by_name(config))?;
        }
        for name in super::http_uniq::sequences(config) {
            if engine.columns.contains_key(&name) {
                super::http_uniq::check(
                    &name,
                    &|row| Ok(engine.value_at(&name, row as i32)?.unwrap_or_default()),
                    config.count.max(0) as usize,
                )?;
            }
        }
        // The same check the in-memory engine makes, on the same finished run:
        // an assertion that only held on one engine would be a check that
        // depends on how the file was produced.
        crate::sequence::assertions::check(
            &config.asserts,
            &config.sequences,
            &|name, row| engine.value_at(name, row as i32),
            &|name, row| engine.elements_at(name, row as i32),
            &|name| engine.columns.contains_key(name),
            config.count.max(0) as usize,
        )?;
        engine.sequence_names = engine
            .order
            .iter()
            .filter(|n| !n.starts_with('_'))
            .cloned()
            .collect();
        Ok(self)
    }

    /// Build the columns and stop there: no row is read, and no service is asked.
    ///
    /// What `check` asks of a config that names this engine. A column this engine cannot build is
    /// refused here, in the words the run would have used. Finding the tuples of a `<uniq>` group
    /// that repeat is a pass over every row, which is the run's to make.
    pub fn build_only(
        config: &'a Config,
        packs: &'a DataPacks,
        now_millis: i64,
        base_dir: Option<&'a str>,
    ) -> EngineResult<()> {
        Self::start(config, packs, now_millis, base_dir, false, None)?.build_columns()
    }

    /// The engine with its pools and none of its columns.
    fn start(
        config: &'a Config,
        packs: &'a DataPacks,
        now_millis: i64,
        base_dir: Option<&'a str>,
        exact_uniq: bool,
        on_progress: crate::engine::Watch<'a>,
    ) -> EngineResult<StreamEngine<'a>> {
        Ok(StreamEngine {
            env: Env::new(config, packs, now_millis, base_dir),
            on_progress,
            seed: std::rc::Rc::from(config.seed.as_str()),
            scopes: std::cell::RefCell::new(Vec::new()),
            last_read: std::cell::RefCell::new(HashMap::new()),
            input_rings: crate::generators::http_column::input_windows(
                config,
                config.count.max(0) as usize,
            )
            .into_iter()
            .map(|(name, window)| (name, std::cell::RefCell::new(vec![(-1, None); window])))
            .collect(),
            count: config.count,
            columns: BTreeMap::new(),
            order: Vec::new(),
            parents: BTreeMap::new(),
            drawn: std::collections::BTreeSet::new(),
            groups: GroupsToSettle::of(config),
            sequence_names: Vec::new(),
            exact_uniq,
            // Pools are computed before anything streams — small, and off a
            // derived seed, so bounded memory is untouched and no other column
            // moves.
            pool_groups: BTreeMap::new(),
            row_pools: BTreeMap::new(),
            lists: BTreeMap::new(),
            pool_tables: super::memory::build_pool_tables(&Env::new(
                config, packs, now_millis, base_dir,
            ))?
            .into_iter()
            .map(|(k, v)| (k, std::rc::Rc::new(v)))
            .collect(),
            again: RefCell::new(None),
            walks_choices: false,
            met: Slot::new(Firmness::Fixed),
            failure: RefCell::new(None),
        })
    }

    /// The columns of a pack's body, built over the run.
    fn body_columns(
        config: &Config,
        env: &Env,
        again: Option<Again>,
        walks_choices: bool,
    ) -> EngineResult<Overlay> {
        let mut inner = StreamEngine::for_body(config, env)?;
        inner.again = RefCell::new(again);
        inner.walks_choices = walks_choices;
        inner.build_columns()?;
        Ok(std::rc::Rc::new(Shelf {
            columns: inner.columns,
            lists: inner.lists,
        }))
    }

    /// The columns of a pack's body with generators of it drawn again.
    pub(super) fn body_again(
        config: &Config,
        env: &Env,
        again: Again,
    ) -> EngineResult<BodyColumns> {
        Self::body_columns(config, env, Some(again), true).map(BodyColumns)
    }

    /// The engine that reads such columns, which has none of its own.
    pub(super) fn for_body<'b>(
        config: &'b Config,
        env: &Env<'b>,
    ) -> EngineResult<StreamEngine<'b>> {
        StreamEngine::start(config, env.packs, env.now_millis, env.base_dir, false, None)
    }

    /// The text of a body at a place, with the date it prints, and how loose the loosest generator
    /// is that made them.
    pub(super) fn cell_of_body(
        &self,
        body: &Body,
        columns: &BodyColumns,
        place: usize,
    ) -> EngineResult<(Drawn, Firmness)> {
        self.met.set(Firmness::Fixed);
        let row = place as i32;
        let (inject, seed) = (std::rc::Rc::from(body.inject.as_str()), self.seed.clone());
        let value = self.pack_text(&columns.0, &body.output, &inject, &seed, row)?;
        let instant = match interpolate::sole_reference(&body.output, Some(&body.inject)) {
            Some(name) => {
                let scope = self.scope_of_body(body, columns);
                self.within(scope, || self.instant_at(&name, row))?
            }
            None => None,
        };
        let cell = Drawn {
            value,
            separator: None,
            instant,
        };
        self.settled(Ok((cell, self.met.get())))
    }

    /// Does the `<valid>` of a pack take the row its body has at a place?
    pub(super) fn body_passes(
        &self,
        guard: &Element,
        body: &Body,
        columns: &BodyColumns,
        place: usize,
    ) -> EngineResult<bool> {
        let row = StreamFields {
            engine: self,
            row: place as i32,
        };
        let scope = self.scope_of_body(body, columns);
        let passes = self.within(scope, || compute::evaluate_predicate(guard, &row));
        let passes = passes.map_err(|e| EngineError::Invalid(e.message))?;
        self.settled(Ok(passes))
    }

    fn scope_of_body(&self, body: &Body, columns: &BodyColumns) -> Scope {
        Scope::Body {
            seed: self.seed.clone(),
            inject: std::rc::Rc::from(body.inject.as_str()),
            columns: columns.0.clone(),
        }
    }

    fn put(&mut self, name: &str, column: Column) {
        if self.columns.insert(name.to_string(), column).is_none() {
            self.order.push(name.to_string());
            return;
        }
        // A group replaced a member's column, after its repair read it row by row: what those
        // reads kept is not what this column answers.
        self.last_read.borrow_mut().clear();
        for ring in self.input_rings.values() {
            ring.borrow_mut().fill((-1, None));
        }
    }

    /// Keep where a column is cut, for the ones that can hold a list.
    fn keep_cut(&mut self, name: &str, cut: Option<Cut>) {
        if let Some(cut) = cut {
            self.lists.insert(name.to_string(), cut);
        }
    }

    fn build_columns(&mut self) -> EngineResult<()> {
        self.put("_count", Column::Count);
        self.put("_first", Column::First);
        self.put("_last", Column::Last);
        self.put("_total", Column::Total);

        let config = self.env.config;
        let by_name = specs_by_name(config);
        let specs: Vec<&SequenceSpec> = config.sequences.iter().collect();
        let joint = distinct_shares::joint_decks_of(&specs, &self.env)?;
        self.env.joint_decks.replace(joint);

        let redraw = self.again.take();
        // A sequence that decides which rows the others stand on is not drawn again with them.
        let firm = match &redraw {
            Some(_) => pack_redraw::row_deciders(&config.sequences),
            None => std::collections::BTreeSet::new(),
        };
        for (index, spec) in config.sequences.iter().enumerate() {
            let redraw = redraw.as_ref().filter(|_| !firm.contains(&index));
            self.again.replace(redraw.cloned());
            // A column declared below a `<distinct>` or `<uniq>` group reads the values the
            // group left behind, so the deck a member was dealt from no longer says which row
            // holds which value.
            for name in self.groups.settled_above(index) {
                self.parents.remove(&name);
                self.drawn.remove(&name);
            }
            // A per-row pool: its fields and its length, each built from the row's own table
            // when a row asks.
            if let Source::RowPool(row_pool_spec) = &spec.source {
                self.build_row_pool(row_pool_spec, config)?;
                continue;
            }
            // An http column's uniq is a check of its answers, not an arrangement, and a counter
            // never repeats: neither needs anything the row does not have.
            if uniq_needs_column(spec) {
                self.build_uniq(spec)?;
                continue;
            }
            // A column that takes part in a `<uniq>` group is dealt whole-run over its rows, as
            // the in-memory engine deals it — see `Domain::whole_run`.
            let uniq_member = config
                .env_uniq_groups
                .iter()
                .any(|g| g.contains(&spec.name));
            // A reference to a <pool>.
            if let Source::Gen(gen) = &spec.source {
                if gen.gen_type == "pool" {
                    // A `<uniq>` over references compares the picks of every row,
                    // and gives a row that repeats another combination: it needs
                    // all of them at once. `<distinct>` is settled
                    // per row and streams fine; this one goes to memory, the
                    // same way a running total does.
                    if uniq_member {
                        return here("a pool reference inside a config-level <uniq>", &spec.name);
                    }
                    self.build_pool_reference(spec, gen, config)?;
                    continue;
                }
                // A running total is the one construct that genuinely cannot be
                // answered from a row index: row 900,000,000 IS the sum of
                // everything before it. That is not a gap in the streaming
                // builder, it is what "running" means — so it is refused by name
                // and the router hands the config to the in-memory engine.
                if gen.gen_type == "running" {
                    return unsupported(&format!(
                        "a running total (\"{}\") is the accumulation of every row before it, \
                         so it cannot be computed one row at a time; the in-memory engine \
                         handles it (run without a forced streaming engine)",
                        spec.name
                    ));
                }
                // Arithmetic over the columns beside it. Unlike the two refusals below,
                // a formula reads only its OWN row, so the streaming engine answers it
                // lazily exactly as it answers a `<compute>`.
                if gen.gen_type == "formula" {
                    // A formula reads only its own row, so its parent is a question about
                    // that row, and its rows are never counted.
                    let domain = self.asked_domain(spec);
                    self.put(
                        &spec.name,
                        Column::Formula {
                            domain,
                            expr: formula::expression_of(&gen.attrs)?,
                            decimals: formula::decimals_of(&gen.attrs)?,
                        },
                    );
                    continue;
                }
                // A statistic over the whole run is the stronger form of the
                // same thing: it is not knowable from the rows SO FAR either,
                // because the rows after this one are part of the answer.
                if gen.gen_type == "stat" {
                    return unsupported(&format!(
                        "a statistic (\"{}\") is computed over every row of the run, including \
                         the ones after this one, so it cannot be computed one row at a time; \
                         the in-memory engine handles it (run without a forced streaming engine)",
                        spec.name
                    ));
                }

                // A date measured from another date needs only the SAME row of its source,
                // so it streams for the same reason a formula does: see `offset_landed`.
                if date_offset::is_offset(&gen.gen_type, &gen.attrs) {
                    let domain = self.asked_domain(spec);
                    // A distance drawn from a range is drawn again; a fixed one is what it is.
                    let ranged = pack_redraw::offset_looseness(gen) == Firmness::Drawn;
                    let again = redraw.filter(|_| ranged).map(|r| r.stream.clone());
                    self.put(
                        &spec.name,
                        Column::DateOffset(Box::new(Offset {
                            name: spec.name.clone(),
                            stream: spec.name.clone(),
                            gen: gen.clone(),
                            domain,
                            again,
                            last: RefCell::new(None),
                        })),
                    );
                    continue;
                }
            }

            match &spec.source {
                Source::Compute(tree) => {
                    // Derived from other columns and nothing else, so it
                    // resolves per row for free.
                    let domain = self.asked_domain(spec);
                    self.put(
                        &spec.name,
                        Column::Compute {
                            name: spec.name.clone(),
                            domain,
                            tree: tree.clone(),
                        },
                    );
                }
                Source::Mix(mix) => {
                    // "#switch" is what the reference keys a top-level mix by —
                    // the construct was named that before it was named <mix>,
                    // and the stream id is part of the seed contract.
                    let domain = self.column_domain(spec, uniq_member)?;
                    let (built, cut) =
                        self.build_mix(&format!("{}#switch", spec.name), mix, domain)?;
                    self.put(&spec.name, built.column);
                    self.keep_cut(&spec.name, cut);
                    if let (Some(name), Some(flag)) = (built.flag_name, built.flag) {
                        self.put(&name, flag);
                    }
                }
                Source::Switch(sw) => {
                    let rows = switch_partition(sw, &self.parents, self.count);
                    let (column, cut) = self.switch_cases(&spec.name, sw, rows, uniq_member)?;
                    self.put(&spec.name, column);
                    self.keep_cut(&spec.name, cut);
                }
                Source::Branches(branches, constants) => {
                    self.build_branches(spec, branches, constants, uniq_member)?;
                }
                Source::Items(items) => {
                    // The body in declaration order, each part on a stream of
                    // its own so the row stays a function of its index. Parts
                    // are numbered among the UNNAMED ones, so adding a literal
                    // between two gens moves nothing.
                    let domain = self.column_domain(spec, uniq_member)?;
                    let mut parts: Vec<Part> = Vec::new();
                    let mut unnamed = 0usize;
                    let mut witness: Option<Box<Column>> = None;
                    let mut field_parents: Vec<(String, ParentCapable)> = Vec::new();
                    for item in items {
                        match item {
                            Item::Text(text) => parts.push(Part::Text(text.clone())),
                            Item::Constant { name, text } => {
                                self.put(
                                    &format!("{}.{name}", spec.name),
                                    Column::Constant {
                                        domain: domain.clone(),
                                        text: text.clone(),
                                    },
                                );
                            }
                            Item::Field(field) => {
                                let stream = format!("{}.{}", spec.name, field.name);
                                let built = self.build_gen(&stream, &field.gen, domain.clone())?;
                                if witness.is_none() {
                                    witness = Some(Box::new(built.column.clone()));
                                }
                                if let Some(parent) = built.parent {
                                    field_parents.push((stream.clone(), parent));
                                }
                                self.put(&stream, built.column);
                                self.keep_cut(&stream, Cut::of_gen(&field.gen));
                            }
                            Item::Gen(gen) => {
                                let stream = format!("{}#p{unnamed}", spec.name);
                                unnamed += 1;
                                parts.push(Part::Column(Box::new(
                                    self.build_gen(&stream, gen, domain.clone())?.column,
                                )));
                            }
                        }
                    }
                    let fields: Vec<&Field> = named_fields(items).collect();
                    self.apply_distinct(spec, &fields)?;
                    self.advertise_fields(spec, field_parents);
                    if composes_own_value(items) {
                        // The witness is kept only when nothing unnamed draws;
                        // otherwise the unnamed parts already answer for the row.
                        // With nothing drawn at all — a parameter of a pack pinned to
                        // its text — the rows are the sequence's own.
                        let nothing_drawn = || {
                            Box::new(Column::Constant {
                                domain: domain.clone(),
                                text: String::new(),
                            })
                        };
                        let witness = (unnamed == 0).then(|| witness.unwrap_or_else(nothing_drawn));
                        self.put(&spec.name, Column::Composed { parts, witness });
                        self.keep_cut(&spec.name, sole_item(items).and_then(Cut::of_gen));
                    }
                }

                Source::Fields(fields) => {
                    let domain = self.column_domain(spec, uniq_member)?;
                    let mut field_parents: Vec<(String, ParentCapable)> = Vec::new();
                    for field in fields {
                        // A field's column, and — for a listed value — the parent a
                        // `<switch on="P.g">` or an `if=` branch is numbered by (see
                        // `advertise_fields`). The fields of a compound are parts of one
                        // thing: a `parent=` or an `anomaly_flag=` pointing at one is not
                        // something the reference offers.
                        let name = format!("{}.{}", spec.name, field.name);
                        let built = self.build_gen(&name, &field.gen, domain.clone())?;
                        if let Some(parent) = built.parent {
                            field_parents.push((name.clone(), parent));
                        }
                        self.put(&name, built.column);
                        self.keep_cut(&name, Cut::of_gen(&field.gen));
                    }
                    self.apply_distinct(spec, &fields.iter().collect::<Vec<_>>())?;
                    self.advertise_fields(spec, field_parents);
                }
                Source::Gen(gen) => {
                    let domain = self.column_domain(spec, uniq_member)?;
                    let drawn = match drawn_gen(spec, &config.sequences) {
                        Some(gen) => Some(self.build_gen(&spec.name, &gen, domain.clone())?.column),
                        None => None,
                    };
                    let built = self.build_gen(&spec.name, gen, domain)?;
                    self.put(&spec.name, built.column);
                    self.keep_cut(&spec.name, Cut::of_gen(gen));
                    if let Some(parent) = built.parent {
                        self.parents.insert(spec.name.clone(), parent);
                    }
                    if let Some(drawn) = drawn {
                        self.keep_drawn(&spec.name, drawn);
                    }
                    if let (Some(name), Some(flag)) = (built.flag_name, built.flag) {
                        self.put(&name, flag);
                    }
                }
                // Registered at the top of the loop: it never reaches here.
                Source::RowPool(_) => {}
            }
        }

        for group in &config.env_distinct_groups {
            self.apply_env_distinct(group, &by_name)?;
        }

        Ok(())
    }

    /// `<pool per="row">`: `Name.<field>` and `Name._length`, read from the row's own table.
    ///
    /// A member that measures a date from a column of its row reads that column's instant
    /// through [`StreamEngine::instant_at`], as a whole-column offset does.
    fn build_row_pool(&mut self, spec: &RowPoolSpec, config: &Config) -> EngineResult<()> {
        let tables: BTreeMap<String, PoolTable> = self
            .pool_tables
            .iter()
            .map(|(name, table)| (name.clone(), table.as_ref().clone()))
            .collect();
        let drawn = self.drawn.iter().map(|name| drawn_name(name));
        let above = self.order.iter().cloned().chain(drawn).collect();
        let access = std::rc::Rc::new(row_pool::Access::new(spec, config, tables, above));
        let name = access.name().to_string();
        for field in &access.fields {
            self.put(
                &format!("{name}.{field}"),
                Column::RowPoolField {
                    pool: access.clone(),
                    field: field.clone(),
                },
            );
        }
        self.put(
            &format!("{name}._length"),
            Column::RowPoolLength {
                pool: access.clone(),
            },
        );
        if access.is_group() {
            self.put(
                &format!("{name}._renewed"),
                Column::RowPoolRenewed {
                    pool: access.clone(),
                },
            );
        }
        self.row_pools.insert(name, access);
        Ok(())
    }

    /// The member a reference to a group pool takes on `row`, out of the row's group table —
    /// the ordinary pick, `filter=` and all. `None` for a row with no group or an empty table.
    fn group_member(
        &self,
        pool: &row_pool::Access,
        reference: &str,
        filter: &str,
        pick: &GroupPick,
        row: i32,
    ) -> EngineResult<Option<(std::rc::Rc<PoolTable>, usize)>> {
        if let Some((seen, member)) = pick.last.borrow().as_ref() {
            if *seen == row {
                return Ok(member.clone());
            }
        }
        let table = self.row_pool_table(pool, row)?;
        let member = if table.count < 1 {
            None
        } else {
            let fresh = !pick
                .picker
                .borrow()
                .as_ref()
                .is_some_and(|(seen, _, _)| std::rc::Rc::ptr_eq(seen, &table));
            if fresh {
                let known = |name: &str| self.columns.contains_key(name);
                let equality = if filter.is_empty() {
                    None
                } else {
                    pool::parse_equality_filter(filter, &table, &known)
                };
                let buckets = equality
                    .as_ref()
                    .map(|(field, _)| std::rc::Rc::new(pool::bucket_by_field(&table, field)));
                *pick.picker.borrow_mut() = Some((table.clone(), equality, buckets));
            }
            let (equality, buckets) = match pick.picker.borrow().as_ref() {
                Some((_, equality, buckets)) => (equality.clone(), buckets.clone()),
                None => (None, None),
            };
            let m = self.pool_member_alone(&table, reference, filter, &equality, &buckets, row)?;
            Some((table, m))
        };
        *pick.last.borrow_mut() = Some((row, member.clone()));
        Ok(member)
    }

    /// Row `row`'s table of a per-row pool, its members reading the row's columns lazily.
    fn row_pool_table(
        &self,
        pool: &row_pool::Access,
        row: i32,
    ) -> EngineResult<std::rc::Rc<PoolTable>> {
        let reach = row_pool::Reach {
            packs: self.env.packs,
            now_millis: self.env.now_millis,
            base_dir: self.env.base_dir,
            seed: &self.seed,
        };
        pool.table_at(row.max(0) as usize, &reach, &LiveRows { engine: self })
    }

    /// Row `row`'s elements of a column that can hold a list, or `None` for any other.
    ///
    /// A failure is recorded and raised by the caller that can report it, as a lookup's is.
    fn list_at(&self, name: &str, row: i32) -> Option<Vec<String>> {
        match self.elements_at(name, row) {
            Ok(elements) => elements,
            Err(e) => {
                self.remember(e);
                Some(Vec::new())
            }
        }
    }

    /// The same, with the failure.
    ///
    /// A per-row pool's field is its members' values, and a reference's field is what its member
    /// holds; any other column's cell is cut where the generator that made the row joined it.
    fn elements_at(&self, name: &str, row: i32) -> EngineResult<Option<Vec<String>>> {
        if self.count <= 0 {
            return Ok(None);
        }
        let overlay = self.overlay_of(name);
        let (columns, lists) = match &overlay {
            Some(shelf) => (&shelf.columns, &shelf.lists),
            None => (&self.columns, &self.lists),
        };
        let taken = match columns.get(name) {
            None => return Ok(None),
            Some(Column::RowPoolField { pool, field }) => {
                let table = self.row_pool_table(pool, row)?;
                return Ok(Some(table.columns.get(field).cloned().unwrap_or_default()));
            }
            Some(Column::PoolField {
                table,
                reference,
                field,
                filter,
                equality,
                buckets,
                domain,
            }) if table.lists.contains_key(field) => {
                if self.has_row(domain, row)? {
                    let m = self.pool_member(table, reference, filter, equality, buckets, row)?;
                    table.items(field, m)
                } else {
                    None
                }
            }
            Some(Column::GroupPoolField {
                pool,
                reference,
                field,
                filter,
                pick,
                domain,
            }) if pool.list_fields.contains(field) => {
                if self.has_row(domain, row)? {
                    self.group_member(pool, reference, filter, pick, row)?
                        .and_then(|(table, m)| table.items(field, m))
                } else {
                    None
                }
            }
            Some(_) => {
                let Some(cut) = lists.get(name) else {
                    return Ok(None);
                };
                let Some(cell) = self.value_at(name, row)? else {
                    return Ok(Some(Vec::new()));
                };
                let separator = self.separator_at(cut, row)?;
                return Ok(Some(items_of_cell(Some(&cell), separator.as_deref())));
            }
        };
        // A row the reference took no member on holds an empty list.
        Ok(Some(taken.unwrap_or_default()))
    }

    /// What joins the list row `row` holds, `None` when it holds a single value.
    fn separator_at(&self, cut: &Cut, row: i32) -> EngineResult<Option<Separator>> {
        match cut {
            Cut::Same(separator) => Ok(Some(separator.clone())),
            Cut::Parts { rows, parts } => {
                match self.part_at(rows, row)?.and_then(|part| parts.get(part)) {
                    Some(Some(cut)) => self.separator_at(cut, row),
                    _ => Ok(None),
                }
            }
            Cut::Distinct { group, at, before } => match self.settled_row(group, row)?.get(*at) {
                Some(Repaired::Redrawn(drawn)) => Ok(drawn.separator.clone()),
                _ => self.as_drawn(group, || self.separator_at(before, row)),
            },
            Cut::Uniq {
                group,
                at,
                before,
                from,
            } => {
                let held = from.get(&(row.max(0) as usize)).map_or(row, |r| *r as i32);
                match self.redrawn_by_uniq(group, *at, held)? {
                    Some(drawn) => Ok(drawn.separator),
                    None => self.within(Scope::Fellows(group.drawn.clone()), || {
                        self.separator_at(before, held)
                    }),
                }
            }
        }
    }

    /// The rows a top-level column is built over: every one, or the ones its `parent=` names —
    /// dealt whole-run inside a uniq.
    fn column_domain(&self, spec: &SequenceSpec, uniq_member: bool) -> EngineResult<Domain> {
        let column = parent_of(spec).and_then(|(name, _)| self.parent_column(name));
        domain_of(spec, &self.parents, |_| column, self.count, uniq_member)
    }

    /// `parent=` as a question about one row, for a column that is computed a row at a time and
    /// needs no number: a formula, a date offset, `if=` branches.
    fn parent_question(&self, spec: &SequenceSpec) -> Option<ParentQuestion> {
        let (name, value) = parent_of(spec)?;
        Some(ParentQuestion {
            // An unknown parent is the validator's to report; its cells read as empty.
            column: self.parent_column(name).unwrap_or_else(|| name.to_string()),
            value: value.map(str::to_string),
        })
    }

    /// The rows such a column covers.
    fn asked_domain(&self, spec: &SequenceSpec) -> Domain {
        match self.parent_question(spec) {
            Some(question) => question.rows(self.count, false),
            None => Domain::full(self.count, false),
        }
    }

    /// The column `parent="name"` is asked about: what `name` drew, before `missing=`,
    /// `anomaly=`, `mask=` and `case=` changed the cell, or the cell itself when nothing did.
    ///
    /// Read from inside the same env-level group, the cell is the one the group has not touched
    /// yet — see [`Scope::Fellows`].
    fn parent_column(&self, name: &str) -> Option<String> {
        if self.drawn.contains(name) {
            return Some(drawn_name(name));
        }
        self.columns.contains_key(name).then(|| name.to_string())
    }

    /// Keep what a column drew beside the column itself. It is no column of the config's, so it
    /// takes no place in `order`.
    fn keep_drawn(&mut self, name: &str, column: Column) {
        self.columns.insert(drawn_name(name), column);
        self.drawn.insert(name.to_string());
    }

    fn pop_index_at(&self, domain: &Domain, row: i32) -> EngineResult<Option<i32>> {
        let number = domain.pop_index_at(row, &LiveRows { engine: self })?;
        Ok(number.map(|number| number as i32))
    }

    fn has_row(&self, domain: &Domain, row: i32) -> EngineResult<bool> {
        domain.has(row, &LiveRows { engine: self })
    }

    /// The part of `rows` that `row` belongs to, `None` when it is in none.
    fn part_at(&self, rows: &Partition, row: i32) -> EngineResult<Option<usize>> {
        let part = rows.part_at(row, &LiveRows { engine: self })?;
        Ok(usize::try_from(part).ok())
    }

    /// The deck a column is dealt from over `domain`, together with the other members of its
    /// `<distinct>` when it has any.
    fn laid_deck(
        &self,
        domain: &Domain,
        weights: &Arc<[u64]>,
        stream_id: &str,
    ) -> EngineResult<std::rc::Rc<LaidDeck>> {
        let joint = self.env.joint_decks.borrow();
        LaidDeck::over(domain, weights, &self.seed, stream_id, &joint)
    }

    /// Advertise a compound's fields as parents under their dotted names (`P.g`), so a
    /// `<switch on="P.g">` or an `if="P.g == 'M'"` branch is counted by the field's deck. A
    /// compound with `<distinct>` or `uniq="true"` rearranges its fields after the draw, so the
    /// deck no longer says which row holds which value, and none of its fields is advertised: the
    /// finished column is counted instead.
    fn advertise_fields(&mut self, spec: &SequenceSpec, fields: Vec<(String, ParentCapable)>) {
        if !spec.distinct_groups.is_empty() || spec.uniq {
            return;
        }
        for (name, parent) in fields {
            self.parents.insert(name, parent);
        }
    }
}

/// One generator's contribution: its column, whether a child may filter on it,
/// and its flag.
#[derive(Debug)]
struct Built {
    column: Column,
    parent: Option<ParentCapable>,
    flag_name: Option<String>,
    flag: Option<Column>,
}

impl Built {
    fn plain(column: Column) -> Self {
        Self {
            column,
            parent: None,
            flag_name: None,
            flag: None,
        }
    }
}

impl StreamEngine<'_> {
    /// A column this engine lays out and modifies itself, plus the `anomaly_flag` column beside
    /// it when one is declared.
    ///
    /// Counters, walks, a time axis, an exact quantile sweep, a row link, length groups, a pack
    /// body: none of them routes through the per-row builder, so the flag they would otherwise
    /// inherit from it has to be attached explicitly. Leaving it off did not fail loudly: the
    /// column simply did not exist, and `${{IsOut}}` reached the output as its own literal text.
    ///
    /// `raw` is the same column with its modifiers stripped — what the generator produced
    /// before `anomaly=` and `missing=` ran, which is the only thing that can say whether a
    /// spike could have landed on this row. The flag decides off the keyed `#anom` draw that
    /// spiked the value; asking the one-row build instead read the generator's own stream,
    /// which is not the draw that moved the value, and flagged rows nothing had touched.
    fn keyed_built(
        &self,
        column: Column,
        raw: Column,
        gen: &Gen,
        stream_id: &str,
        domain: &Domain,
    ) -> EngineResult<Built> {
        let attrs = &gen.attrs;
        let anomaly = imperfections::parse_anomaly(attrs)?;
        let flag_name = anomaly
            .and_then(|_| trim_to_none(attrs.get("anomaly_flag").map(String::as_str)))
            .map(str::to_string);
        let flag = anomaly
            .filter(|_| flag_name.is_some())
            .map(|a| Column::AnomalyFlag {
                domain: domain.clone(),
                gen: gen.clone(),
                stream: stream_id.to_string(),
                probability: a.probability,
                raw: Some(Box::new(raw)),
                factor: a.factor,
                missing: imperfections::parse_missing(attrs)
                    .ok()
                    .flatten()
                    .filter(|m| m.probability > 0.0),
            });
        Ok(Built {
            column,
            parent: None,
            flag_name,
            flag,
        })
    }

    /// A template whose address a column completes. See [`dynamic_template`](super::dynamic_template).
    fn by_address(&self, stream_id: &str, gen: &Gen, domain: Domain) -> EngineResult<Built> {
        let locale = self.env.config.locale_or_default();
        stream_refusals::refuse_if_an_address_is(gen, stream_id, self.env.packs, locale)?;
        let dealt = |name: &str| self.parents.get(name);
        let by = std::rc::Rc::new(ByAddress::over(
            stream_id, gen, domain, &self.seed, self.count, dealt,
        )?);
        let flag_name = trim_to_none(gen.attr("anomaly_flag")).map(str::to_string);
        Ok(Built {
            column: Column::ByAddress(by.clone()),
            parent: None,
            flag: flag_name.as_ref().map(|_| Column::AddressFlag(by)),
            flag_name,
        })
    }

    /// The column row `row` of a template by address is read from, built if it is the first to
    /// name it; `None` for a row outside the domain.
    fn address_at(
        &self,
        by: &ByAddress<Built>,
        row: i32,
    ) -> EngineResult<Option<std::rc::Rc<Built>>> {
        let rows = LiveRows { engine: self };
        let build = |stream: &str, gen: &Gen, domain: Domain| self.build_gen(stream, gen, domain);
        by.at(row, &rows, self.env.packs, self.env.config, build)
    }

    fn build_gen(&self, stream_id: &str, gen: &Gen, domain: Domain) -> EngineResult<Built> {
        let attrs = &gen.attrs;
        let gen_type = gen.gen_type.as_str();

        let redraw = self.again.borrow().clone();
        if let Some(redraw) = redraw {
            let looseness = pack_redraw::looseness_of(gen, &self.env)?;
            if looseness > Firmness::Dealt {
                return self.drawn_again(stream_id, gen, domain, looseness, redraw);
            }
        }
        if is_dynamic_template(gen) {
            return self.by_address(stream_id, gen, domain);
        }
        if gen_type == "advanced_regex"
            && crate::generators::advanced_regex::has_weighted_choice(gen.attr_or("value", ""))
        {
            if self.walks_choices {
                return self.walked_choices(stream_id, gen, domain);
            }
            return stream_refusals::weighted_choice(stream_id);
        }
        // A date offset inside a `<case>` or an `if=` branch reads only its own row, as the
        // whole-column form does: the same measurement, its step drawn from the branch's stream
        // keyed by the row — the draw the in-memory engine's branch makes.
        if date_offset::is_offset(gen_type, attrs) {
            return Ok(Built::plain(Column::DateOffset(Box::new(Offset {
                name: stream_id.split('#').next().unwrap_or("").to_string(),
                stream: stream_id.to_string(),
                gen: gen.clone(),
                domain,
                again: None,
                last: RefCell::new(None),
            }))));
        }
        // A formula in a branch reads only its own row: the same lazy column a whole-column
        // formula is, asked only for the rows the branch holds.
        if gen_type == "formula" {
            return Ok(Built::plain(Column::Formula {
                domain,
                expr: formula::expression_of(attrs)?,
                decimals: formula::decimals_of(attrs)?,
            }));
        }
        let repeat = repeat::parse(attrs)?;
        let modifier = self.modifier_for(stream_id, attrs, repeat.as_ref().map_or(1, |r| r.max))?;

        if gen_type == "template" {
            // A pack GENERATOR whose quota spans the column — its own `percent=`,
            // or the weighted list its body draws from. This path asks such a
            // generator for one row at a time, and a quota apportioned over a
            // column of one goes entirely to the largest share:
            // `hu.person.male.fullName` returned `Nagy László` on all eight rows,
            // and every `china.geo.streetName` took the 60% suffix. The router
            // keeps these configs away from here; this is the backstop for an
            // engine named outright, and the route to memory for one that was not.
            let address = gen.attr_or("value", "");
            if !address.is_empty()
                && self.env.packs.needs_whole_column(
                    address,
                    self.locale_of(attrs),
                    self.env.config.locale_or_default(),
                )
            {
                // …unless this engine can plan the body over the column itself,
                // which it now can: the body's own sequences are built over the
                // run and dealt from decks, and each cell reads the body at its
                // population index, exactly as a top-level `percent=` sequence is.
                //
                // With `repeat=` the body is read at the elements' slots instead of the rows'
                // numbers, so its share holds over the elements. Under `distinct="true"` a cell
                // chooses its values, and each is drawn off the row's own `#e{k}` stream below,
                // as on any other generator pack.
                //
                // A body carrying its own `<valid>` is left to the in-memory engine: rejecting a
                // row and redrawing it is a whole-column decision with no lazy form.
                let body = Body::of(gen, &self.env)?.filter(|body| body.guard.is_none());
                match (body, &repeat) {
                    (Some(plan), None) => {
                        return self.whole_column_pack_body(plan, gen, stream_id, domain, modifier);
                    }
                    (Some(plan), Some(spec)) if !spec.distinct => {
                        return self.repeated_body(plan, gen, stream_id, domain, modifier, spec);
                    }
                    (Some(_), _) => {}
                    (None, _) => return stream_refusals::rejecting(address),
                }
            }
        }

        let weight_column = if gen_type == "file" {
            trim_to_none(attrs.get("weight").map(String::as_str))
        } else {
            None
        };
        if weight_column.is_some() && trim_to_none(attrs.get("row").map(String::as_str)).is_some() {
            return unsupported(
                "weight= combined with row= needs an exact quota over the whole file; the in-memory \
                 engine handles it (run without a forced streaming engine)",
            );
        }

        // order="sequential": row r takes element r mod N. Index-based, so it
        // needs no draw.
        if (gen_type == "text" || gen_type == "file")
            && attrs.get("order").map(String::as_str) == Some("sequential")
            && weight_column.is_none()
        {
            let list = if gen_type == "file" {
                file::load(attrs, self.env.base_dir, self.env.packs.data_roots())?
            } else {
                memory::split_text(gen.attr_or("value", ""))
            };
            let cycle = attrs.get("cycle").map(String::as_str) != Some("false");
            let walk = crate::generators::repeat::parse(attrs)?.filter(|spec| spec.min == spec.max);
            // A walked repeat: each element takes the modifier and its own label, as the
            // in-memory engine's walk does. Modified as one joined cell, a blank emptied the
            // whole row and a spike never landed on a number.
            if let Some(spec) = walk {
                let flag_name = trim_to_none(attrs.get("anomaly_flag").map(String::as_str))
                    .filter(|_| matches!(imperfections::parse_anomaly(attrs), Ok(Some(_))))
                    .map(str::to_string);
                let flag = flag_name.as_ref().map(|_| Column::WalkFlag {
                    domain: domain.clone(),
                    list: list.clone(),
                    cycle,
                    walk: spec.clone(),
                    modifier: modifier.clone(),
                });
                return Ok(Built {
                    column: Column::Sequential {
                        domain,
                        list,
                        cycle,
                        walk: Some(spec),
                        modifier,
                    },
                    parent: None,
                    flag_name,
                    flag,
                });
            }
            let raw = Column::Sequential {
                domain: domain.clone(),
                list: list.clone(),
                cycle,
                walk: None,
                modifier: None,
            };
            return self.keyed_built(
                Column::Sequential {
                    domain: domain.clone(),
                    list,
                    cycle,
                    walk: None,
                    modifier,
                },
                raw,
                gen,
                stream_id,
                &domain,
            );
        }

        if gen_type == "date" && attrs.get("order").map(String::as_str) == Some("sequential") {
            let axis = date::gen::date_axis(
                attrs,
                gen.attrs
                    .get("local")
                    .map(String::as_str)
                    .or(self.env.config.locale.as_deref()),
                self.env.now_millis,
            )?;
            let cycle = attrs.get("cycle").map(String::as_str) != Some("false");
            let axis = std::rc::Rc::new(axis);
            let raw = Column::WalkedDate {
                domain: domain.clone(),
                axis: axis.clone(),
                cycle,
                modifier: None,
            };
            return self.keyed_built(
                Column::WalkedDate {
                    domain: domain.clone(),
                    axis,
                    cycle,
                    modifier,
                },
                raw,
                gen,
                stream_id,
                &domain,
            );
        }

        if gen_type == "increment" || gen_type == "decrement" {
            let up = gen_type == "increment";
            let raw = Column::Counter {
                domain: domain.clone(),
                attrs: attrs.clone(),
                up,
                modifier: None,
            };
            return self.keyed_built(
                Column::Counter {
                    domain: domain.clone(),
                    attrs: attrs.clone(),
                    up,
                    modifier,
                },
                raw,
                gen,
                stream_id,
                &domain,
            );
        }

        if gen_type == "timeseries" {
            let spec = timeseries::parse(attrs)?;
            let raw = Column::Timeseries {
                domain: domain.clone(),
                spec: spec.clone(),
                stream: stream_id.to_string(),
                modifier: None,
            };
            return self.keyed_built(
                Column::Timeseries {
                    domain: domain.clone(),
                    spec,
                    stream: stream_id.to_string(),
                    modifier,
                },
                raw,
                gen,
                stream_id,
                &domain,
            );
        }

        if gen_type == "pattern" {
            let drawing = PatternGen::of(attrs, self.env.base_dir, self.env.packs.data_roots())?;
            let raw = Column::Pattern {
                domain: domain.clone(),
                drawing: Box::new(drawing.clone()),
                stream: stream_id.to_string(),
                modifier: None,
            };
            return self.keyed_built(
                Column::Pattern {
                    domain: domain.clone(),
                    drawing: Box::new(drawing),
                    stream: stream_id.to_string(),
                    modifier,
                },
                raw,
                gen,
                stream_id,
                &domain,
            );
        }

        // A row-linked file: every field on the key must land on the same record
        // for a given row, and a different one per row. The in-memory engine
        // plans that for the whole column; here the line is read off a deck
        // keyed by the LINK, so the fields agree without one.
        if gen_type == "file" && quantile::is_quantile(attrs) && quantile::is_exact_sample(attrs) {
            let values = file::load(attrs, self.env.base_dir, self.env.packs.data_roots())?;
            let src = attrs.get("src").map(|s| s.trimmed()).unwrap_or_default();
            let source = quantile::source(&values, src)?;
            let decimals = quantile::decimals_for(attrs, &source);
            // The row's stratum is dealt from the column's deck at its population index.
            let source = std::rc::Rc::new(source);
            let key = quantile::exact_key(&self.seed, stream_id);
            let sweep = |modifier: Option<Modifier>| Column::QuantileSweep {
                domain: domain.clone(),
                source: source.clone(),
                decimals,
                key,
                stream: stream_id.to_string(),
                modifier,
            };
            return self.keyed_built(sweep(modifier), sweep(None), gen, stream_id, &domain);
        }

        if gen_type == "file" && weight_column.is_none() {
            if let Some(row_key) = trim_to_none(attrs.get("row").map(String::as_str)) {
                let source =
                    file::load_rows(attrs, self.env.base_dir, self.env.packs.data_roots())?;
                let linked = |modifier: Option<Modifier>| Column::LinkedFile {
                    domain: domain.clone(),
                    source: Box::new(source.clone()),
                    stream: memory::row_link_stream(&row_key),
                    by_group: row_link_scope::counts_by_group(attrs),
                    modifier,
                };
                return self.keyed_built(linked(modifier), linked(None), gen, stream_id, &domain);
            }
        }

        // A LISTED column — text, a weighted file column, a weighted pack, and a PLAIN pack or a
        // PLAIN file list in equal weights — dealt from a deck. A quantile read is a
        // distribution, not a bag, and keeps its own path; an unreadable file is the row's
        // failure to report, not the plan's.
        if let Some((values, weights)) = self.listed_values(gen, weight_column.is_some())? {
            return self.quota_column(stream_id, gen, values, weights, domain, repeat, modifier);
        }

        // `length="2,10-12" percent="85,15"`: the LENGTH GROUP is dealt from a deck on
        // `#lenpct` at the row's population index; the digits still come from the row's own
        // seekable draw, through the per-row builder handed a spec pinned to that one group —
        // bare, so the modifiers below are applied once. The in-memory engine deals it the same
        // way.
        //
        // With `repeat=` the deck is read at the elements' slots, below.
        let length_choices = repeat
            .is_none()
            .then(|| number::weighted_length_choices(attrs))
            .flatten();
        if let Some(choices) = length_choices {
            let weights =
                deck::percent_weights(attrs.get("percent").map(String::as_str), choices.len())?;
            let dealt = self.laid_deck(&domain, &weights, &format!("{stream_id}#lenpct"))?;
            let groups = |modifier: Option<Modifier>| Column::LengthGroups {
                domain: domain.clone(),
                gen: gen.clone(),
                choices: choices.clone(),
                deck: dealt.clone(),
                stream: stream_id.to_string(),
                modifier,
            };
            return self.keyed_built(groups(modifier), groups(None), gen, stream_id, &domain);
        }

        if let Some(spec) = repeat {
            // Each element gets its own seekable sub-stream, so the row still resolves alone;
            // how many it holds is dealt at its population index.
            let deal = std::rc::Rc::new(repeat::deal(&spec, &self.seed, stream_id)?);
            let single = Gen::new(gen_type, repeat::without(attrs));
            let groups = LengthGroups::of(&single, &self.seed, stream_id)?;
            let missed = MissingText::of([gen])?;
            let column = Column::Repeated {
                domain: domain.clone(),
                gen: single.clone(),
                separator: spec.separator.clone(),
                accumulate: spec.accumulate.clone(),
                deal: deal.clone(),
                stream: stream_id.to_string(),
                distinct: spec.distinct,
                missed: missed.clone(),
                groups: groups.clone(),
                flags: false,
            };
            let flag_name = trim_to_none(attrs.get("anomaly_flag").map(String::as_str))
                .filter(|_| imperfections::parse_anomaly(attrs).ok().flatten().is_some())
                .map(str::to_string);
            let flag = flag_name.as_ref().map(|_| Column::Repeated {
                domain,
                gen: single,
                separator: spec.separator,
                accumulate: None,
                deal,
                stream: stream_id.to_string(),
                distinct: spec.distinct,
                missed,
                groups,
                flags: true,
            });
            return Ok(Built {
                column,
                parent: None,
                flag_name,
                flag,
            });
        }

        // Everything else draws independently, from a generator private to the
        // row. Those types apply their own modifiers inside, so this path must
        // not wrap them again.
        let anomaly = imperfections::parse_anomaly(attrs)?;
        let flag_name = anomaly
            .and_then(|_| trim_to_none(attrs.get("anomaly_flag").map(String::as_str)))
            .map(str::to_string);
        let flag = anomaly
            .filter(|_| flag_name.is_some())
            .map(|a| Column::AnomalyFlag {
                domain: domain.clone(),
                gen: gen.clone(),
                stream: stream_id.to_string(),
                probability: a.probability,
                raw: None,
                factor: a.factor,
                missing: imperfections::parse_missing(attrs)
                    .ok()
                    .flatten()
                    .filter(|m| m.probability > 0.0),
            });
        Ok(Built {
            column: Column::Plain {
                domain,
                gen: gen.clone(),
                stream: stream_id.to_string(),
            },
            parent: None,
            flag_name,
            flag,
        })
    }

    fn build_mix(
        &self,
        stream_id: &str,
        mix: &Mix,
        domain: Domain,
    ) -> EngineResult<(Built, Option<Cut>)> {
        let flag_name = trim_to_none(mix.flag.as_deref()).map(str::to_string);

        if mix.cases.is_empty() {
            let flag = flag_name.as_ref().map(|_| Column::Constant {
                domain: domain.clone(),
                text: "false".to_string(),
            });
            let built = Built {
                column: Column::Constant {
                    domain,
                    text: String::new(),
                },
                parent: None,
                flag_name,
                flag,
            };
            return Ok((built, None));
        }

        let weights = deck::percent_weights(mix.percent.as_deref(), mix.cases.len())?;
        let dealt = self.laid_deck(&domain, &weights, stream_id)?;
        let whole_run = domain.whole_run;
        // A card is a case.
        let own = (0..mix.cases.len() as i32).collect();
        let rows = dealt_partition(dealt, domain, mix.cases.len(), own);

        let mut cases = Vec::with_capacity(mix.cases.len());
        let mut cuts = Vec::with_capacity(mix.cases.len());
        for (c, case) in mix.cases.iter().enumerate() {
            let over = rows.domain(c, whole_run);
            let (parts, cut) = self.case_parts(case, &format!("{stream_id}#c{c}"), over)?;
            cases.push(parts);
            cuts.push(cut);
        }
        let cut = Cut::of_parts(&rows, cuts);
        let flag = flag_name.as_ref().map(|_| Column::MixFlag {
            rows: rows.clone(),
            anomaly: mix.cases.iter().map(|c| c.anomaly).collect(),
        });
        let built = Built {
            column: Column::Cases { rows, cases },
            parent: None,
            flag_name,
            flag,
        };
        Ok((built, cut))
    }

    /// A case body assembled from its pieces: literal text, a generator, or a
    /// nested mix — and where its value is cut, when one piece is the whole of it.
    fn case_parts(
        &self,
        case: &Case,
        stream_id: &str,
        domain: Domain,
    ) -> EngineResult<(Vec<Column>, Option<Cut>)> {
        let sole = sole_part(case);
        let mut whole = None;
        let mut parts = Vec::with_capacity(case.parts.len());
        for (p, part) in case.parts.iter().enumerate() {
            let stream = format!("{stream_id}#p{p}");
            let (column, cut) = match part {
                // `${{Name}}` in a case body reads the row the case is on. A plain
                // literal keeps the cheaper variant.
                CasePart::Text(text) => {
                    let column =
                        if interpolate::has_reference(text, self.env.config.inject.as_deref()) {
                            Column::CaseText(text.clone())
                        } else {
                            Column::Text(text.clone())
                        };
                    (column, None)
                }
                CasePart::Gen(gen) => {
                    let built = self.build_gen(&stream, gen, domain.clone())?;
                    (built.column, Cut::of_gen(gen))
                }
                // A nested mix contributes its value only; `flag=` is a
                // top-level idea.
                CasePart::Mix(mix) => {
                    let (built, cut) = self.build_mix(&stream, mix, domain.clone())?;
                    (built.column, cut)
                }
                CasePart::Switch(sw) => {
                    let rows = nested_switch_partition(sw, &domain, self.count);
                    self.switch_cases(&stream, sw, rows, domain.whole_run)?
                }
            };
            parts.push(column);
            if sole == Some(p) {
                whole = cut;
            }
        }
        Ok((parts, whole))
    }

    /// A `<switch>`, each of its branches built over THE ROWS THAT CHOSE IT, not over the whole
    /// run. Built over the run, a `<mix percent="20,80">` inside `<case is="Male">` handed its 20%
    /// out over all the rows, and the ones that landed on female rows were lost.
    fn switch_cases(
        &self,
        stream_id: &str,
        sw: &Switch,
        rows: std::rc::Rc<Partition>,
        whole_run: bool,
    ) -> EngineResult<(Column, Option<Cut>)> {
        let mut cases = Vec::with_capacity(sw.entries.len() + 1);
        let mut cuts = Vec::with_capacity(sw.entries.len() + 1);
        for (k, (id, case)) in bodies(sw).enumerate() {
            let over = rows.domain(k, whole_run);
            let (parts, cut) = self.case_parts(case, &format!("{stream_id}#{id}"), over)?;
            cases.push(parts);
            cuts.push(cut);
        }
        let cut = Cut::of_parts(&rows, cuts);
        Ok((Column::Cases { rows, cases }, cut))
    }

    /// `<gen if="…">` branches: the first one whose condition holds — or the one with no `if=` —
    /// produces the row; if none does, the value is empty. Each branch draws over the rows it
    /// takes.
    fn build_branches(
        &mut self,
        spec: &SequenceSpec,
        branches: &[Branch],
        constants: &[ConstantField],
        uniq_member: bool,
    ) -> EngineResult<()> {
        // `parent=` is asked first: outside the parent's rows no branch fires, and the constants
        // are empty too.
        let keep = self.parent_question(spec);
        let rows = conditional_partition(branches, keep.clone(), self.count);
        let mut columns = Vec::with_capacity(branches.len());
        let mut flags: Vec<(Option<String>, Option<Column>)> = Vec::with_capacity(branches.len());
        for (k, branch) in branches.iter().enumerate() {
            let over = branch_domain(
                branches,
                k,
                keep.is_some(),
                &rows,
                &self.parents,
                |name| self.columns.contains_key(name),
                uniq_member,
            );
            let made = self.build_gen(&format!("{}#if{k}", spec.name), &branch.gen, over)?;
            columns.push(made.column);
            flags.push((made.flag_name, made.flag));
        }
        self.put(
            &spec.name,
            Column::Branches {
                rows: rows.clone(),
                branches: columns,
            },
        );
        let cuts = branches.iter().map(|branch| Cut::of_gen(&branch.gen));
        self.keep_cut(&spec.name, Cut::of_parts(&rows, cuts.collect()));

        // One column per distinct `anomaly_flag` name: branches sharing a name share the column.
        let mut named: Vec<String> = Vec::new();
        for name in flags.iter().filter_map(|(name, _)| name.as_ref()) {
            if !named.contains(name) {
                named.push(name.clone());
            }
        }
        for name in named {
            let flags = flags
                .iter()
                .map(|(owner, flag)| flag.clone().filter(|_| owner.as_ref() == Some(&name)))
                .collect();
            self.put(
                &name,
                Column::BranchFlag {
                    rows: rows.clone(),
                    flags,
                },
            );
        }

        // A constant field is the same on every row, whichever branch fired or none — and, like
        // the value, empty outside the parent's rows.
        for constant in constants {
            let domain = match keep.clone() {
                Some(question) => question.rows(self.count, false),
                None => Domain::full(self.count, false),
            };
            self.put(
                &format!("{}.{}", spec.name, constant.name),
                Column::Constant {
                    domain,
                    text: constant.text.clone(),
                },
            );
        }
        Ok(())
    }

    // ── uniq ─────────────────────────────────────────────────────────────────

    /// `uniq="true"`: no two records share the same combination.
    ///
    /// The in-memory engine draws and then repairs collisions, which needs to
    /// see every row. Here the combination space is treated as a number instead:
    /// the fields are the digits of a mixed-radix counter, and the permutation
    /// turns row `i` into a distinct index in it.
    ///
    /// The price is that the combinations come out uniform. Exact percentages
    /// and uniqueness at the same time need the whole column, so a
    /// percent-weighted uniq is refused here rather than quietly delivered as an
    /// even split.
    fn build_uniq(&mut self, spec: &SequenceSpec) -> EngineResult<()> {
        if !self.exact_uniq {
            // A group REARRANGES whole columns so each keeps its multiset — a promise about
            // the finished column, which no engine can keep a row at a time. This one could
            // only offer something else (a mixed-radix bijection over the combination space,
            // uniform over combinations, ignoring the values actually drawn), and one seed
            // would then mean two datasets. It says so instead. The router sends every uniq to
            // the exact engine; this is the backstop for a forced one.
            return here("uniq (a whole-column rearrangement)", &spec.name);
        }
        let fields = uniq_fields(spec);
        if fields.is_empty() {
            return here(
                "uniq on a simple sequence (a whole-column draw)",
                &spec.name,
            );
        }
        if trim_to_none(spec.parent.as_deref()).is_some() {
            return here("uniq combined with a parent", &spec.name);
        }

        self.build_exact_uniq(spec, &fields)?;

        // Constants and literals beside the fields say the same on every row, whatever moved.
        if let Source::Items(items) = &spec.source {
            let everywhere = |text: String| Column::Constant {
                domain: Domain::full(self.count, false),
                text,
            };
            let mut beside = Vec::new();
            let mut own = String::new();
            for item in items {
                match item {
                    Item::Constant { name, text } => {
                        let name = format!("{}.{name}", spec.name);
                        beside.push((name, everywhere(text.clone())));
                    }
                    Item::Text(text) => own.push_str(text),
                    Item::Field(_) | Item::Gen(_) => {}
                }
            }
            if composes_own_value(items) {
                beside.push((spec.name.clone(), everywhere(own)));
            }
            for (name, column) in beside {
                self.put(&name, column);
            }
        }
        Ok(())
    }

    /// The exact-engine version: each column built to its declared shares, then
    /// verified distinct.
    ///
    /// Where the streaming version trades exact percentages for uniqueness, this
    /// one keeps both — at the cost of a pass over the run to check, and a
    /// repair when the check finds collisions.
    fn build_exact_uniq(&mut self, spec: &SequenceSpec, fields: &[&Field]) -> EngineResult<()> {
        let mut built = Vec::with_capacity(fields.len());
        for field in fields {
            let gen = &field.gen;
            if gen.gen_type != "text" {
                return here(
                    &format!(
                        "uniq field \"{}\" of type \"{}\" (only text lists)",
                        field.name, gen.gen_type
                    ),
                    &spec.name,
                );
            }
            if gen.attr_or("order", "") == "sequential" {
                let what = format!("uniq field \"{}\" with order=\"sequential\"", field.name);
                return here(&what, &spec.name);
            }

            // Deduplicated in first-seen order, as the streaming pool is: a
            // repeated value would let two slots mean the same thing.
            let mut values: Vec<String> = Vec::new();
            for value in memory::split_text(gen.attr_or("value", "")) {
                if !values.contains(&value) {
                    values.push(value);
                }
            }
            if values.is_empty() {
                return here(
                    &format!("uniq field \"{}\" with an empty value list", field.name),
                    &spec.name,
                );
            }

            let weights =
                deck::percent_weights(gen.attrs.get("percent").map(String::as_str), values.len())?;
            built.push(exact_uniq::Field {
                id: format!("{}.{}", spec.name, field.name),
                values,
                weights,
            });
        }

        let arranged = exact_uniq::arrange(
            &built,
            self.count,
            &self.seed,
            &format!("\"{}\"", spec.name),
            self.on_progress,
        )?;
        for (id, resolver) in arranged {
            self.put(&id, Column::ExactUniq(Box::new(resolver)));
        }
        Ok(())
    }

    /// Env-level `<uniq>`: the tuple of several sequences is unique across the
    /// run.
    ///
    /// The in-memory engine draws the whole table, finds the repeated tuples and
    /// swaps values until none is left. That is exact and it does not scale:
    /// repeats grow as the SQUARE of the row count.
    ///
    /// Here the columns stay seekable — each is already a function of the row
    /// number — and only the repeats are touched. The repair streams every tuple
    /// through a sort to find them, which is bounded memory, draws their numbers,
    /// dates and patterns again, and rearranges the few offenders that have none in
    /// RAM. Its own refusal hands a pathologically tight config
    /// back to the in-memory engine, so nothing is lost when the space really is
    /// too small.
    ///
    /// **This changes the arrangement.** A repaired dataset is not the one the
    /// in-memory engine produced from the same seed. Both are correct — every
    /// tuple distinct, every column's multiset untouched, so the percentages
    /// hold — but they are different arrangements.
    fn apply_env_uniq(
        &mut self,
        group: &[String],
        by_name: &BTreeMap<&str, &SequenceSpec>,
    ) -> EngineResult<()> {
        let cells = self.members_of(group, by_name)?;
        if cells.len() < 2 {
            return Ok(());
        }
        let members: Vec<String> = cells.iter().map(|member| member.name.clone()).collect();
        let label = members.join(" \u{d7} ");

        // A row where one member has no value — outside a `parent=` child's rows, or where no
        // branch fired — is a record like any other, and the blank stays on its row (`Filled`).
        // A row where EVERY member is blank holds no record, exactly as the in-memory engine
        // leaves it. Such a row is given a tuple of its own, so it never repeats, and a block of
        // its own, so it is never taken to donate a value. Only a group with a member that can be
        // empty pays for it.
        //
        // The private tuple rides on one member that can be empty — never on one that another
        // member reads, because that member asks for it while the row is being asked about, and it
        // would then ask about the row again.
        let can_be_empty = |name: &str| -> bool {
            by_name.get(name).is_some_and(|spec| {
                spec.parent.is_some()
                    || matches!(spec.source, Source::Branches(..) | Source::Switch(_))
            })
        };
        // What the members answer to (`bound_columns`). Nothing for an ordinary group, and then every
        // row may trade with every other.
        //
        // A column here can fail where a quota walk cannot — these are ordinary
        // sequences, and one of them may be a compute tree over a bad
        // expression. The repair asks for a string, so the first failure is put
        // aside and raised the moment it returns, rather than silently becoming
        // an empty value that changes which tuples collide.
        let failure: std::cell::RefCell<Option<EngineError>> = std::cell::RefCell::new(None);
        let read = AsDrawn {
            engine: self,
            failure: &failure,
        };
        let spec_of = |name: &str| by_name.get(name).copied();
        let inject = self.env.config.inject.as_deref();
        let ties = GroupTies::of(&members, spec_of, inject, &read);
        let carrier: Option<String> = members
            .iter()
            .find(|name| !ties.read.contains(*name))
            .filter(|_| members.iter().all(|name| can_be_empty(name)))
            .cloned();
        // The members that can be empty, as drawn — read before the repaired columns replace
        // them.
        let drawn: Vec<String> = members
            .iter()
            .filter(|name| can_be_empty(name))
            .cloned()
            .collect();

        let repaired = {
            // Shared, not moved: a closure that took `self` would take the
            // engine's `&mut` with it and nothing after this block could touch
            // it. Both of these are plain references, which copy.
            let engine: &StreamEngine<'_> = self;
            let held = &failure;
            let drawn = &drawn;
            let carrier = carrier.as_deref();
            let outside = move |row: i32| -> bool {
                drawn
                    .iter()
                    .all(|name| engine.value_or_absent(name, row, held).is_none())
            };
            let sources: Vec<exact_uniq::Source<'_>> = members
                .iter()
                .map(|name| {
                    let carries = carrier == Some(name.as_str());
                    Box::new(move |row: i32| {
                        if carries && outside(row) {
                            format!("{}{row}", exact_uniq::OUTSIDE_BLOCK)
                        } else {
                            engine.value_or_note(name, row, held)
                        }
                    }) as exact_uniq::Source<'_>
                })
                .collect();
            let filled: Vec<Option<Filled<'_>>> = members
                .iter()
                .map(|name| {
                    let has =
                        move |row: usize| engine.value_or_absent(name, row as i32, held).is_some();
                    can_be_empty(name).then(|| Box::new(has) as Filled<'_>)
                })
                .collect();
            let (key, each) = ties.keys(&members, &read, &filled);
            let each = key.is_some().then_some(each);
            let block_of = |row: i32| -> String {
                if carrier.is_some() && outside(row) {
                    return exact_uniq::OUTSIDE_BLOCK.to_string();
                }
                let own = |key: &RowKey<'_>| key(row as usize, row as usize);
                key.as_ref().map_or_else(String::new, own)
            };
            let blocks = exact_uniq::Blocks {
                block_of: &block_of,
                each: each.as_deref(),
            };
            let cut = carrier.is_some() || key.is_some();
            let rows = UniqRows::of(engine, &cells);
            exact_uniq::repair(
                &sources,
                self.count,
                &format!("\"{label}\""),
                cut.then_some(&blocks),
                self.on_progress,
                Some(&rows),
            )
        };
        if let Some(error) = failure.into_inner() {
            return Err(error);
        }
        let exact_uniq::Arrangement {
            drawn: redrawn,
            moved: overrides,
        } = repaired?;
        if redrawn.is_empty() && overrides.is_empty() {
            return Ok(());
        }

        let group = std::rc::Rc::new(UniqGroup {
            members: cells,
            redrawn,
            drawn: self.shelve(&members),
        });
        for (at, name) in members.iter().enumerate() {
            // What a row held before any cell changed rows.
            let cell_at = |row: i32| self.before_the_trade(&group, at, row);
            let mut moved: BTreeMap<i32, String> = BTreeMap::new();
            for (row, values) in &overrides {
                // A blank row keeps its blank: the carrier may hold a private tuple there, and
                // every other member that can be empty holds "" — which is a value, where the row
                // has none. A blank is never moved.
                if values[at].starts_with(exact_uniq::OUTSIDE_BLOCK) {
                    continue;
                }
                if values[at].is_empty() && can_be_empty(name) && cell_at(*row)?.is_none() {
                    continue;
                }
                moved.insert(*row, values[at].clone());
            }
            // What stands beside a cell moves with it: the elements of its list, its date.
            let mut from = std::rc::Rc::new(HashMap::new());
            let before = self.lists.get(name).cloned();
            if before.is_some() || self.env.measures(name) {
                let mut held = HashMap::new();
                for row in moved.keys() {
                    held.insert(*row as usize, cell_at(*row)?.unwrap_or_default());
                }
                let rows: Vec<usize> = moved.keys().map(|row| *row as usize).collect();
                from = std::rc::Rc::new(source_rows(
                    &rows,
                    |row| held[&row].as_str(),
                    |row| moved[&(row as i32)].as_str(),
                ));
            }
            if let Some(before) = before {
                let cut = Cut::Uniq {
                    group: group.clone(),
                    at,
                    before: Box::new(before),
                    from: from.clone(),
                };
                self.keep_cut(name, Some(cut));
            }
            self.put(
                name,
                Column::EnvUniq {
                    group: group.clone(),
                    at,
                    overrides: std::rc::Rc::new(moved),
                    from,
                },
            );
        }
        Ok(())
    }

    /// A member's cell once the group has drawn again what it could, and moved nothing yet.
    fn before_the_trade(
        &self,
        group: &UniqGroup,
        at: usize,
        row: i32,
    ) -> EngineResult<Option<String>> {
        match self.redrawn_by_uniq(group, at, row)? {
            Some(drawn) => Ok(Some(drawn.value)),
            None => self.within(Scope::Fellows(group.drawn.clone()), || {
                self.value_of(&group.members[at].base, row)
            }),
        }
    }

    /// The cell a `<uniq>` drew again on this row; `None` for one that stayed.
    fn redrawn_by_uniq(
        &self,
        group: &UniqGroup,
        at: usize,
        row: i32,
    ) -> EngineResult<Option<Drawn>> {
        let row = row.max(0) as usize;
        if !group.redrawn.contains_key(&row) {
            return Ok(None);
        }
        let cells = UniqRows::of(self, &group.members);
        self.within(Scope::Fellows(group.drawn.clone()), || {
            redrawn_cell_at(&cells, at, &group.redrawn, row)
        })
    }

    /// The columns by these names as they stand now, set aside before a group replaces them.
    fn shelve(&self, names: &[String]) -> Overlay {
        fn of<T: Clone>(names: &[String], from: &BTreeMap<String, T>) -> BTreeMap<String, T> {
            let kept = |name: &String| Some((name.clone(), from.get(name)?.clone()));
            names.iter().filter_map(kept).collect()
        }
        std::rc::Rc::new(Shelf {
            columns: of(names, &self.columns),
            lists: of(names, &self.lists),
        })
    }

    /// A column's value as drawn, `None` where the row has none, with the first failure put
    /// aside for the caller to raise.
    fn value_or_absent(
        &self,
        name: &str,
        row: i32,
        failure: &std::cell::RefCell<Option<EngineError>>,
    ) -> Option<String> {
        match self.value_at(name, row) {
            Ok(value) => value,
            Err(error) => {
                let mut held = failure.borrow_mut();
                if held.is_none() {
                    *held = Some(error);
                }
                None
            }
        }
    }

    /// A column's value as the repair wants it: a string, with the first failure
    /// put aside for the caller to raise.
    fn value_or_note(
        &self,
        name: &str,
        row: i32,
        failure: &std::cell::RefCell<Option<EngineError>>,
    ) -> String {
        match self.value_at(name, row) {
            Ok(Some(value)) => value,
            Ok(None) => String::new(),
            Err(error) => {
                let mut held = failure.borrow_mut();
                if held.is_none() {
                    *held = Some(error);
                }
                String::new()
            }
        }
    }

    // ── distinct ─────────────────────────────────────────────────────────────

    /// `<distinct>`: fields of one record that must not repeat each other.
    ///
    /// Fields dealt from decks were dealt together already ([`distinct_shares`]). A row that still
    /// repeats a value is settled by [`settle_row`], which needs nothing but the row, each redraw
    /// on the stream the in-memory engine redraws the field on.
    fn apply_distinct(&mut self, spec: &SequenceSpec, fields: &[&Field]) -> EngineResult<()> {
        let mut names: Vec<String> = Vec::new();
        let mut groups: Vec<Vec<String>> = Vec::new();
        for group in &spec.distinct_groups {
            let present: Vec<String> = group
                .iter()
                .filter(|n| fields.iter().any(|f| f.name == **n))
                .cloned()
                .collect();
            if present.len() >= 2 {
                for name in &present {
                    if !names.contains(name) {
                        names.push(name.clone());
                    }
                }
                groups.push(present);
            }
        }
        if groups.is_empty() {
            return Ok(());
        }

        let members = names
            .iter()
            .map(|name| -> EngineResult<GroupMember> {
                let gen = fields
                    .iter()
                    .find(|f| f.name == *name)
                    .expect("filtered to present fields")
                    .gen
                    .clone();
                let column = format!("{}.{name}", spec.name);
                Ok(GroupMember {
                    base: Box::new(self.columns[&column].clone()),
                    missed: MissingText::of([&gen])?,
                    stands: Stands::Always(distinct_shares::firmness_of_gen(&gen, &self.env)?),
                    in_parts: false,
                    known: KnownFirmness::default(),
                    name: name.clone(),
                    spec: std::rc::Rc::new(SequenceSpec {
                        name: column.clone(),
                        parent: None,
                        source: Source::Gen(gen),
                        distinct_groups: Vec::new(),
                        uniq: false,
                    }),
                    column,
                })
            })
            .collect::<EngineResult<Vec<_>>>()?;
        let complaint = format!(
            "stream mode: <distinct> in sequence \"{}\": could not find a value for field",
            spec.name
        );
        self.put_distinct(members, &groups, "d", complaint, None);
        Ok(())
    }

    /// Env-level `<distinct>`: the named sequences differ from each other on
    /// every row.
    ///
    /// Layered over the columns already built rather than folded into them,
    /// because the constraint is between sequences that are otherwise
    /// independent. A member of any shape is drawn again by the in-memory engine's own
    /// function, on the same stream, so the two engines settle a row alike.
    fn apply_env_distinct(
        &mut self,
        group: &[String],
        by_name: &BTreeMap<&str, &SequenceSpec>,
    ) -> EngineResult<()> {
        let members = self.members_of(group, by_name)?;
        if members.len() < 2 {
            return Ok(());
        }
        let names: Vec<String> = members.iter().map(|member| member.name.clone()).collect();

        let drawn = self.shelve(&names);
        let groups = vec![names];
        let complaint =
            "stream mode: <distinct> across sequences: could not find a value for sequence"
                .to_string();
        self.put_distinct(members, &groups, "ed", complaint, Some(drawn));
        Ok(())
    }

    /// The members of an env-level group that have a column, in the order of the config.
    fn members_of(
        &self,
        group: &[String],
        by_name: &BTreeMap<&str, &SequenceSpec>,
    ) -> EngineResult<Vec<GroupMember>> {
        let fellows = group.iter().filter_map(|name| by_name.get(name.as_str()));
        let fellows: Vec<&SequenceSpec> = fellows.copied().collect();
        let inject = self.env.config.inject.as_deref();
        let read = distinct_shares::read_by_fellows(&fellows, inject);
        let mut members = Vec::new();
        for spec in fellows {
            let Some(base) = self.columns.get(&spec.name) else {
                continue;
            };
            members.push(GroupMember {
                column: spec.name.clone(),
                name: spec.name.clone(),
                base: Box::new(base.clone()),
                missed: MissingText::of(cell_gens(spec))?,
                stands: Stands::of(spec, read.contains(&spec.name), &self.env)?,
                in_parts: tells_parts(spec, &self.env)?,
                known: KnownFirmness::default(),
                spec: std::rc::Rc::new(spec.clone()),
            });
        }
        Ok(members)
    }

    /// Replace each member's column by its cell of the settled row.
    fn put_distinct(
        &mut self,
        members: Vec<GroupMember>,
        groups: &[Vec<String>],
        tag: &'static str,
        complaint: String,
        drawn: Option<Overlay>,
    ) {
        let groups = groups
            .iter()
            .map(|group| {
                group
                    .iter()
                    .filter_map(|name| members.iter().position(|m| m.name == *name))
                    .collect()
            })
            .collect();
        let columns: Vec<String> = members.iter().map(|m| m.column.clone()).collect();
        let group = std::rc::Rc::new(DistinctGroup {
            members,
            groups,
            tag,
            complaint,
            drawn,
            last: RefCell::new(None),
        });
        for (at, name) in columns.iter().enumerate() {
            let group = group.clone();
            // A named field is one generator on every row, so it is cut where it always was.
            let before = self.lists.get(name).cloned();
            if let (Some(before), true) = (before, group.drawn.is_some()) {
                let before = Box::new(before);
                let group = group.clone();
                self.keep_cut(name, Some(Cut::Distinct { group, at, before }));
            }
            self.put(name, Column::Distinct { group, at });
        }
    }

    /// The column of a listed value list: its deck, and — without `repeat=` — a parent a child
    /// may filter on.
    ///
    /// Its `anomaly_flag`: without `repeat=`, the keyed flag every laid-out column takes, decided
    /// off the raw card and the same `#anom`/`#miss` draws (and `missing_when=`) as the value;
    /// with it, a list of labels parallel to the elements (see `quota_flag`).
    #[allow(clippy::too_many_arguments)]
    fn quota_column(
        &self,
        stream_id: &str,
        gen: &Gen,
        values: Arc<Vec<String>>,
        weights: Arc<[u64]>,
        domain: Domain,
        repeat: Option<repeat::Spec>,
        modifier: Option<Modifier>,
    ) -> EngineResult<Built> {
        // A repeating column deals its slots in windows on either engine, uniq or not: its rows
        // read a variable number of slots each, which no whole-run deck of rows describes.
        let dealt = match &repeat {
            Some(_) => {
                let windows = domain.clone().dealt_whole_run(false);
                LaidDeck::over(
                    &windows,
                    &weights,
                    &self.seed,
                    stream_id,
                    &JointDecks::new(),
                )?
            }
            None => self.laid_deck(&domain, &weights, stream_id)?,
        };
        let deal = match &repeat {
            Some(spec) => Some(std::rc::Rc::new(repeat::deal(spec, &self.seed, stream_id)?)),
            None => None,
        };
        let quota = Quota {
            stream_id: stream_id.to_string(),
            values,
            weights,
            deck: dealt,
            domain,
            deal,
            modifier,
            repeat,
        };
        if quota.repeat.is_none() {
            let raw = Quota {
                modifier: None,
                ..quota.clone()
            };
            let built = self.keyed_built(
                Column::Quota(Box::new(quota.clone())),
                Column::Quota(Box::new(raw)),
                gen,
                stream_id,
                &quota.domain,
            )?;
            // A deck of listed values says which rows a child, a branch or a case takes.
            let parent = ParentCapable::new(
                quota.deck,
                quota.domain,
                quota.values,
                quota.modifier.is_none(),
            );
            return Ok(Built {
                parent: Some(parent),
                ..built
            });
        }
        // A repeating cell holds a LIST, so parent="Name.value" has nothing coherent to match
        // and the column is no parent.
        let flag_name = trim_to_none(gen.attrs.get("anomaly_flag").map(String::as_str))
            .filter(|_| {
                imperfections::parse_anomaly(&gen.attrs)
                    .ok()
                    .flatten()
                    .is_some()
            })
            .map(str::to_string);
        Ok(Built {
            column: Column::Quota(Box::new(quota.clone())),
            parent: None,
            flag: flag_name
                .as_ref()
                .map(|_| Column::QuotaFlag(Box::new(quota))),
            flag_name,
        })
    }

    fn modifier_for(
        &self,
        stream_id: &str,
        attrs: &BTreeMap<String, String>,
        element_draws: i32,
    ) -> EngineResult<Option<Modifier>> {
        let anomaly = imperfections::parse_anomaly(attrs)?.filter(|a| a.probability > 0.0);
        let missing = imperfections::parse_missing(attrs)?.filter(|m| m.probability > 0.0);
        let mask = attrs.get("mask").cloned();
        let case = attrs
            .get("case")
            .filter(|c| transforms::is_case_transform(c))
            .cloned();

        if anomaly.is_none() && missing.is_none() && mask.is_none() && case.is_none() {
            return Ok(None);
        }
        Ok(Some(Modifier {
            stream: stream_id.to_string(),
            element_draws: element_draws.max(1) as usize,
            anomaly,
            missing,
            mask,
            case,
        }))
    }

    /// The values a listed column deals and their deck weights, or `None` when the gen is not
    /// one: a `text` list, a weighted file column, a weighted pack, or the value list of a PLAIN
    /// pack or a PLAIN file — no weights, no linked rows, no quantile read — in equal weights.
    fn listed_values(&self, gen: &Gen, has_weight: bool) -> EngineResult<Option<memory::Listed>> {
        let attrs = &gen.attrs;
        if gen.gen_type == "template" {
            let address = gen.attr_or("value", "");
            // A synthetic address (person.b_day and its kind) is resolved inside the generator
            // and has no pack file behind it, so asking the registry for it would fail rather
            // than answer.
            if address.is_empty() || !self.env.packs.exists(address, self.locale_of(attrs)) {
                return Ok(None);
            }
            let entry = self.env.packs.load(address, self.locale_of(attrs))?;
            if let Some(weights) = &entry.weights {
                return Ok(Some((entry.values.clone(), weights.clone())));
            }
            if entry.generator.is_some() || entry.values.is_empty() {
                return Ok(None);
            }
            return Ok(Some((
                entry.values.clone(),
                deck::equal_weights(entry.values.len()),
            )));
        }
        if gen.gen_type == "file" {
            if has_weight {
                let weighted =
                    file::load_weighted(attrs, self.env.base_dir, self.env.packs.data_roots())?
                        .expect("weight= was just read from the same attributes");
                return Ok(Some((
                    Arc::new(weighted.values),
                    Arc::from(weighted.weights),
                )));
            }
            if gen
                .attr("row")
                .map(whitespace::trim)
                .unwrap_or("")
                .is_empty()
                && gen.attr("read").map(whitespace::trim) != Some("quantile")
                && gen.attr("order") != Some("sequential")
            {
                return Ok(
                    file::load(attrs, self.env.base_dir, self.env.packs.data_roots())
                        .ok()
                        .map(|values| {
                            let weights = deck::equal_weights(values.len());
                            (Arc::new(values), weights)
                        }),
                );
            }
            return Ok(None);
        }
        if gen.gen_type == "text" {
            let values = memory::split_text(gen.attr_or("value", ""));
            let weights =
                deck::percent_weights(attrs.get("percent").map(String::as_str), values.len())?;
            return Ok(Some((Arc::new(values), weights)));
        }
        Ok(None)
    }

    fn locale_of<'b>(&'b self, attrs: &'b BTreeMap<String, String>) -> &'b str {
        match attrs.get("local") {
            Some(local) => local,
            None => self.env.config.locale_or_default(),
        }
    }
}

// ── evaluating one cell ──────────────────────────────────────────────────────

impl StreamEngine<'_> {
    /// The three questions an output format asks of a run, without the run
    /// having to exist first. See `output::parquet_output::Cells`.
    pub fn row_count(&self) -> usize {
        self.count.max(0) as usize
    }

    /// The declared sequence names, in declaration order.
    pub fn names(&self) -> &[String] {
        &self.sequence_names
    }

    /// One cell, addressed the way a materialised run would be addressed.
    pub fn cell(&self, name: &str, row: usize) -> EngineResult<Option<String>> {
        self.value_at(name, row as i32)
    }

    /// Every per-row assertion (`<assert each=>`), asked of one row.
    ///
    /// One method for every writer that walks the rows itself — the text
    /// output and the Parquet one — so a row is refused with the same message
    /// whichever format it was bound for. The Parquet writer has a row loop of
    /// its own and used to skip this check altogether.
    pub fn check_row_assertions(&self, row: usize) -> EngineResult<()> {
        crate::sequence::assertions::check_row(
            &self.env.config.asserts,
            &|name, at| self.value_at(name, at as i32),
            &|name, at| self.elements_at(name, at as i32),
            &|name| self.columns.contains_key(name),
            row,
        )
    }

    /// The elements a column that can hold a list has on one row. `None` for any other column.
    pub fn members(&self, name: &str, row: usize) -> EngineResult<Option<Vec<String>>> {
        self.elements_at(name, row as i32)
    }

    /// A share-declaring pack body, built here over the column rather than refused.
    ///
    /// A nested engine over the body's own sequences, over the whole run and
    /// under a seed salted with this column's name — the same seed the in-memory
    /// engine gives the body, so the two assemble the same rows. Each cell reads
    /// the body at its population index (see `Column::PackBody`). The nested
    /// engine is dropped as soon as its columns are taken from it: a `Column` is
    /// owned data, so the parent can evaluate them without keeping a borrow of a
    /// config that only lived for this call.
    ///
    /// `missing=`, `anomaly=`, `mask=` and `case=` on the naming `<gen>` are applied to the
    /// assembled value on the column's keyed streams, and `anomaly_flag` is decided off the same
    /// `#anom` draw. This column used to take none of them: the body printed whole beside a
    /// literal `${{Flag}}`.
    fn whole_column_pack_body(
        &self,
        plan: Body,
        gen: &Gen,
        stream_id: &str,
        domain: Domain,
        modifier: Option<Modifier>,
    ) -> EngineResult<Built> {
        let mut inner_config = pack_generator::body_config(
            self.env.config,
            format!("{}|{stream_id}", self.seed),
            &plan.inject,
        );
        inner_config.sequences = plan.sequences;
        let again = self.again.borrow().clone();
        let columns = Self::body_columns(&inner_config, &self.env, again, self.walks_choices)?;
        let one = Gen::new(gen.gen_type.clone(), repeat::without(&gen.attrs));
        let redraws = Redraws::of(one, &self.seed, stream_id);
        let printed = interpolate::sole_reference(&plan.output, Some(&plan.inject));
        let inject: std::rc::Rc<str> = std::rc::Rc::from(plan.inject.as_str());
        let body = |modifier: Option<Modifier>| Column::PackBody {
            printed: printed.clone(),
            domain: domain.clone(),
            columns: columns.clone(),
            output: plan.output.clone(),
            inject: inject.clone(),
            seed: std::rc::Rc::from(inner_config.seed.as_str()),
            modifier,
            redraws: redraws.clone(),
        };
        self.keyed_built(body(modifier), body(None), gen, stream_id, &domain)
    }

    /// The same body under `repeat=`: read once per element, at the slot the row was dealt, and
    /// every element takes the modifier and its label for itself.
    fn repeated_body(
        &self,
        plan: Body,
        gen: &Gen,
        stream_id: &str,
        domain: Domain,
        modifier: Option<Modifier>,
        spec: &repeat::Spec,
    ) -> EngineResult<Built> {
        let bare = Gen::new(gen.gen_type.clone(), BTreeMap::new());
        let slots = Domain::full(self.count, false);
        let body = self.whole_column_pack_body(plan, &bare, stream_id, slots, None)?;
        let deal = std::rc::Rc::new(repeat::deal(spec, &self.seed, stream_id)?);
        let one = Gen::new(gen.gen_type.clone(), repeat::without(&gen.attrs));
        let redraws = Redraws::of(one, &self.seed, stream_id);
        let column = |flags: bool| Column::RepeatedBody {
            redraws: redraws.clone(),
            domain: domain.clone(),
            body: Box::new(body.column.clone()),
            spec: spec.clone(),
            deal: deal.clone(),
            modifier: modifier.clone(),
            flags,
        };
        let flag_name = trim_to_none(gen.attr("anomaly_flag"))
            .filter(|_| matches!(imperfections::parse_anomaly(&gen.attrs), Ok(Some(_))))
            .map(str::to_string);
        // A repeating cell holds a LIST, so parent="Name.value" has nothing coherent to match and
        // the column is no parent.
        Ok(Built {
            column: column(false),
            parent: None,
            flag: flag_name.as_ref().map(|_| column(true)),
            flag_name,
        })
    }

    /// A column of a pack's body whose cells are drawn again.
    fn drawn_again(
        &self,
        stream_id: &str,
        gen: &Gen,
        domain: Domain,
        looseness: Firmness,
        redraw: Again,
    ) -> EngineResult<Built> {
        self.again.replace(None);
        let was = self.build_gen(stream_id, gen, domain);
        self.again.replace(Some(redraw.clone()));
        // The blanks of a list belong to its elements, and those are drawn again with it.
        let filled = match repeat::parse(&gen.attrs)? {
            Some(_) => gen.clone(),
            None => Gen::new(gen.gen_type.clone(), number::without_missing(&gen.attrs)),
        };
        Ok(Built::plain(Column::DrawnAgain(Box::new(DrawnAgain {
            was: was?.column,
            gen: filled,
            missed: MissingText::of([gen])?,
            conditional: gen.attr("missing_when").is_some(),
            looseness,
            stream: format!("{stream_id}#{}", redraw.stream),
            from: redraw.from,
        }))))
    }

    /// The cell of a row in such a column, drawn again with what the row was dealt; `None` for a
    /// cell that stays.
    ///
    /// No cell becomes blank, and one that is stays so while the cell of the pack has anything else
    /// to draw.
    fn cell_again(&self, of: &DrawnAgain, row: i32) -> EngineResult<Option<(String, Instant)>> {
        let Some(text) = self.value_of(&of.was, row)? else {
            return Ok(None);
        };
        let blank = of.missed.is(&text);
        // Left blank by a condition, it is blank whatever is drawn.
        if blank && of.conditional {
            return Ok(None);
        }
        let own = if blank { Firmness::Dealt } else { of.looseness };
        self.met.set(self.met.get().max(own));
        if own < of.from {
            return Ok(None);
        }
        let cell = Cell {
            seed: &self.drawing_seed(),
            stream_id: &of.stream,
            row: row.max(0) as usize,
            env: &self.env,
            siblings: self,
        };
        let dealt = self.dealt_at(&of.was, row)?;
        let mut dates = Vec::new();
        let (value, _) = cell.keeping(&of.gen, &dealt, &mut cell.generator(), Some(&mut dates))?;
        Ok(Some((value, instants::only(&dates))))
    }

    /// A pattern with a weighted choice, for the body of a pack that is built to draw a cell again.
    fn walked_choices(&self, stream_id: &str, gen: &Gen, domain: Domain) -> EngineResult<Built> {
        let own = Stream::new(&self.seed, stream_id);
        let Some(held) = HeldColumn::of(gen, own, self.count.max(0) as usize, &self.env)? else {
            return stream_refusals::weighted_choice(stream_id);
        };
        let list = repeat::parse(&gen.attrs)?;
        let walk = std::rc::Rc::new(Choices {
            gen: gen.clone(),
            stream: stream_id.to_string(),
            domain,
            held,
            deal: list
                .map(|list| repeat::deal(&list, &self.seed, stream_id))
                .transpose()?,
            next: Slot::new(0),
        });
        let flag_name = trim_to_none(gen.attr("anomaly_flag"))
            .filter(|_| matches!(imperfections::parse_anomaly(&gen.attrs), Ok(Some(_))))
            .map(str::to_string);
        let column = |flag| Column::Choices {
            walk: walk.clone(),
            flag,
        };
        Ok(Built {
            column: column(false),
            parent: None,
            flag: flag_name.as_ref().map(|_| column(true)),
            flag_name,
        })
    }

    /// The branches a row of such a pattern was dealt.
    fn branches_dealt(&self, walk: &Choices, row: i32) -> EngineResult<Option<Held>> {
        let Some(place) = self.pop_index_at(&walk.domain, row)? else {
            return Ok(None);
        };
        let next_row = |_| loop {
            let row = walk.next.get();
            walk.next.set(row + 1);
            if self.has_row(&walk.domain, row)? {
                return Ok(row as usize);
            }
        };
        walk.held.in_turn(place as usize, next_row).map(Some)
    }

    /// The cell of a row, and its `anomaly_flag`: the first draw along the branches the row was
    /// dealt, off the stream the walk itself was drawn on. It is one row of the column the in-memory
    /// engine builds whole.
    fn walked_choice(&self, walk: &Choices, row: i32) -> EngineResult<Option<(String, String)>> {
        let Some(held) = self.branches_dealt(walk, row)? else {
            return Ok(None);
        };
        let gen = &*keeping_pick(&walk.gen, self.length_dealt(walk, row)?)?;
        let seed = self.drawing_seed();
        let here = [row.max(0) as usize];
        let mut own = Stream::with_rows(&seed, &walk.stream, here.to_vec());
        own.held = Some(held);
        let own = Some(&own);
        let mut prng = seekable::generator(&seed, &walk.stream, row);
        let first = |values: Vec<String>| values.into_iter().next().unwrap_or_default();
        if let Some(list) = repeat::parse(&gen.attrs)? {
            let mut labels = Vec::new();
            let flags = Some(&mut labels);
            let env = &self.env;
            let cell = memory::repeat_values(gen, &list, 1, &mut prng, env, own, flags, self)?;
            return Ok(Some((first(cell), first(labels))));
        }
        let mut spiked = [false];
        let beside = Some(Neighbours {
            siblings: self,
            rows: &here,
        });
        let flags = Some(&mut spiked[..]);
        let cell = memory::column_values(gen, 1, &mut prng, &self.env, own, flags, beside)?;
        Ok(Some((first(cell), bool_text(spiked[0]))))
    }

    /// Which of its lengths the list of a row was dealt.
    fn length_dealt(&self, walk: &Choices, row: i32) -> EngineResult<Option<usize>> {
        let Some(deal) = &walk.deal else {
            return Ok(None);
        };
        let keep = walk.domain.keep_at(row, deal, &LiveRows { engine: self })?;
        Ok(keep.and_then(|keep| deal.pick(keep)))
    }

    /// Read something while `scope` says what its names mean.
    fn within<T>(&self, scope: Scope, read: impl FnOnce() -> T) -> T {
        self.scopes.borrow_mut().push(scope);
        let answer = read();
        self.scopes.borrow_mut().pop();
        answer
    }

    /// Where a name is looked up right now: the columns that hold it before the run does, or
    /// `None` when it is the run's to answer.
    fn overlay_of(&self, name: &str) -> Option<Overlay> {
        for scope in self.scopes.borrow().iter().rev() {
            match scope {
                Scope::Body { columns, .. } => return Some(columns.clone()),
                Scope::Fellows(shelf) if shelf.columns.contains_key(name) => {
                    return Some(shelf.clone())
                }
                Scope::Fellows(_) => {}
            }
        }
        None
    }

    /// Is there a column by this name — in the pack body being read, or in the run?
    fn has_column(&self, name: &str) -> bool {
        match self.overlay_of(name) {
            Some(shelf) => shelf.columns.contains_key(name),
            None => self.columns.contains_key(name),
        }
    }

    fn value_at(&self, name: &str, row: i32) -> EngineResult<Option<String>> {
        if self.count <= 0 {
            return Ok(super::no_rows::cell(name));
        }
        if let Some(shelf) = self.overlay_of(name) {
            return match shelf.columns.get(name) {
                Some(column) => self.value_of(column, row),
                None => Ok(None),
            };
        }
        let Some(column) = self.columns.get(name) else {
            return Ok(None);
        };
        let ring = self.input_rings.get(name);
        if let Some(ring) = ring {
            let kept = ring.borrow();
            let (seen, value) = &kept[row as usize % kept.len()];
            if *seen == row {
                return Ok(value.clone());
            }
        }
        if let Some((seen, value)) = self.last_read.borrow().get(name) {
            if *seen == row {
                return Ok(value.clone());
            }
        }
        let value = self.value_of(column, row)?;
        if let Some(ring) = ring {
            let mut kept = ring.borrow_mut();
            let slot = row as usize % kept.len();
            kept[slot] = (row, value.clone());
        }
        let mut kept = self.last_read.borrow_mut();
        match kept.get_mut(name) {
            Some(slot) => *slot = (row, value.clone()),
            None => {
                kept.insert(name.to_owned(), (row, value.clone()));
            }
        }
        Ok(value)
    }

    /// Which member of the table this row draws, honouring `filter=`.
    fn pool_member(
        &self,
        table: &PoolTable,
        reference: &str,
        filter: &str,
        equality: &Option<(String, String)>,
        buckets: &Option<std::rc::Rc<BTreeMap<String, Vec<usize>>>>,
        row: i32,
    ) -> EngineResult<usize> {
        // Inside a config-level `<distinct>` the answer is not this reference's
        // alone: the ones declared before it have already taken members out of
        // this row, and none of them may be taken twice.
        if let Some(group) = self.pool_groups.get(reference).cloned() {
            return self.pool_member_in_group(&group, reference, row);
        }
        self.pool_member_alone(table, reference, filter, equality, buckets, row)
    }

    /// This reference's own pick, with no group having a say.
    fn pool_member_alone(
        &self,
        table: &PoolTable,
        reference: &str,
        filter: &str,
        equality: &Option<(String, String)>,
        buckets: &Option<std::rc::Rc<BTreeMap<String, Vec<usize>>>>,
        row: i32,
    ) -> EngineResult<usize> {
        let candidates = self.pool_candidates(table, filter, equality, buckets, row)?;
        Ok(draw_pool_member(
            &self.drawing_seed(),
            reference,
            &candidates,
            row,
            0,
        ))
    }

    /// Walk the group in declaration order; a member already taken this row is
    /// drawn again from what the row has left.
    fn pool_member_in_group(
        &self,
        group: &[PoolRefParams],
        wanted: &str,
        row: i32,
    ) -> EngineResult<usize> {
        let mut taken: Vec<usize> = Vec::new();
        for r in group {
            // A row the reference does not cover prints nothing, so it takes nothing.
            if !self.has_row(&r.domain, row)? {
                continue;
            }
            let candidates =
                self.pool_candidates(&r.table, &r.filter, &r.equality, &r.buckets, row)?;
            let mut pick = draw_pool_member(&self.drawing_seed(), &r.name, &candidates, row, 0);
            if taken.contains(&pick) {
                let free: Vec<usize> = candidates
                    .iter()
                    .copied()
                    .filter(|m| !taken.contains(m))
                    .collect();
                if free.is_empty() {
                    return invalid(&format!(
                        "<distinct> across sequences: row {row} has no member left for \
                         \"{}\" — the sequences in this group have taken every candidate the \
                         pool offers. A group of {} references needs {} members to choose from.",
                        r.name,
                        group.len(),
                        group.len()
                    ));
                }
                pick = draw_pool_member(&self.drawing_seed(), &r.name, &free, row, 1);
            }
            if r.name == wanted {
                return Ok(pick);
            }
            taken.push(pick);
        }
        Ok(0)
    }

    /// The members row `row` may draw from: all of them, or what a `filter=`
    /// leaves standing.
    fn pool_candidates(
        &self,
        table: &PoolTable,
        filter: &str,
        equality: &Option<(String, String)>,
        buckets: &Option<std::rc::Rc<BTreeMap<String, Vec<usize>>>>,
        row: i32,
    ) -> EngineResult<Vec<usize>> {
        if filter.is_empty() {
            return Ok((0..table.count).collect());
        }
        let (eligible, detail) = match (equality, buckets) {
            (Some((_, column)), Some(buckets)) => {
                let wanted = self.value_at(column, row)?.unwrap_or_default();
                (
                    buckets
                        .get(&match_key(&wanted))
                        .cloned()
                        .unwrap_or_default(),
                    format!(" ({column}=\"{wanted}\")"),
                )
            }
            _ => {
                let read = std::cell::RefCell::new(std::collections::BTreeMap::new());
                let mut found = Vec::new();
                for m in 0..table.count {
                    let scope = StreamMemberScope {
                        engine: self,
                        table,
                        member: m,
                        row,
                        read: &read,
                    };
                    let taken = evaluate::as_condition(filter, &scope).map_err(EngineError::from);
                    if self.settled(taken)? {
                        found.push(m);
                    }
                }
                let detail = pool::row_values_detail(&read.borrow());
                (found, detail)
            }
        };
        if eligible.is_empty() {
            return invalid(&pool::no_candidate_message(
                &table.name,
                filter,
                row as usize,
                &detail,
            ));
        }
        Ok(eligible)
    }

    fn build_pool_reference(
        &mut self,
        spec: &SequenceSpec,
        gen: &Gen,
        config: &Config,
    ) -> EngineResult<()> {
        let pool_name = gen.attr_or("value", "").trimmed().to_string();
        // A pool shared by a group of rows: one member of the row's group table, read lazily.
        if let Some(access) = self
            .row_pools
            .get(&pool_name)
            .filter(|a| a.is_group())
            .cloned()
        {
            let filter = gen.attr_or("filter", "").trimmed().to_string();
            let pick = std::rc::Rc::new(GroupPick::default());
            let domain = self.asked_domain(spec);
            for field in access.fields.clone() {
                self.put(
                    &format!("{}.{}", spec.name, field),
                    Column::GroupPoolField {
                        pool: access.clone(),
                        reference: spec.name.clone(),
                        field,
                        filter: filter.clone(),
                        pick: pick.clone(),
                        domain: domain.clone(),
                    },
                );
            }
            return Ok(());
        }
        let Some(table) = self.pool_tables.get(&pool_name).cloned() else {
            return Ok(()); // unknown pool — the validator reports it
        };
        if table.count == 0 {
            return Ok(());
        }
        let filter = gen.attr_or("filter", "").trimmed().to_string();
        let known: Vec<String> = self.columns.keys().cloned().collect();
        let equality = if filter.is_empty() {
            None
        } else {
            pool::parse_equality_filter(&filter, &table, &|name| known.iter().any(|k| k == name))
        };
        let buckets = equality
            .as_ref()
            .map(|(field, _)| std::rc::Rc::new(pool::bucket_by_field(&table, field)));

        // If a config-level `<distinct>` holds this reference, remember the whole
        // group against every one of its names. Built from the config rather
        // than from columns, because a sibling's pick is not a column.
        let params = PoolRefParams {
            name: spec.name.clone(),
            table: table.clone(),
            filter: filter.clone(),
            equality: equality.clone(),
            buckets: buckets.clone(),
            domain: self.asked_domain(spec),
        };
        self.remember_pool_group(spec, &params, &known, config);

        for field in table.fields.clone() {
            let key = format!("{}.{}", spec.name, field);
            self.put(
                &key,
                Column::PoolField {
                    table: table.clone(),
                    reference: spec.name.clone(),
                    field,
                    filter: filter.clone(),
                    equality: equality.clone(),
                    buckets: buckets.clone(),
                    domain: params.domain.clone(),
                },
            );
        }
        Ok(())
    }

    /// Record the `<distinct>` group this reference belongs to, if any.
    ///
    /// Every member's parameters are read off the config, so the group is whole
    /// the first time any of its references is built — a later sibling has not
    /// been reached yet, and the group needs it all the same.
    fn remember_pool_group(
        &mut self,
        spec: &SequenceSpec,
        params: &PoolRefParams,
        known: &[String],
        config: &Config,
    ) {
        let Some(group) = config
            .env_distinct_groups
            .iter()
            .find(|g| g.contains(&spec.name))
            .cloned()
        else {
            return;
        };
        let mut members: Vec<PoolRefParams> = Vec::new();
        for name in &group {
            if name == &spec.name {
                members.push(params.clone());
                continue;
            }
            let Some(other) = config.sequences.iter().find(|s| &s.name == name) else {
                continue;
            };
            let Source::Gen(gen) = &other.source else {
                continue;
            };
            if gen.gen_type != "pool" {
                continue;
            }
            let pool_name = gen.attr_or("value", "").trimmed().to_string();
            let Some(table) = self.pool_tables.get(&pool_name).cloned() else {
                continue;
            };
            if table.count == 0 {
                continue;
            }
            let filter = gen.attr_or("filter", "").trimmed().to_string();
            let equality = if filter.is_empty() {
                None
            } else {
                pool::parse_equality_filter(&filter, &table, &|n| known.iter().any(|k| k == n))
            };
            let buckets = equality
                .as_ref()
                .map(|(field, _)| std::rc::Rc::new(pool::bucket_by_field(&table, field)));
            members.push(PoolRefParams {
                name: name.clone(),
                table,
                filter,
                equality,
                buckets,
                domain: self.asked_domain(other),
            });
        }
        if members.len() < 2 {
            return;
        }
        let shared = std::rc::Rc::new(members);
        for m in shared.iter() {
            self.pool_groups.insert(m.name.clone(), shared.clone());
        }
    }

    /// The seed to draw THIS value with: a pack body's own while one is being evaluated, the
    /// run's otherwise.
    ///
    /// An `Rc` rather than a `String` because this is read once per seeded draw per row, and a
    /// clone of the text would be an allocation on the hot path of a billion-row run.
    fn drawing_seed(&self) -> std::rc::Rc<str> {
        self.body_scope(|seed, _, _| seed.clone())
            .unwrap_or_else(|| self.seed.clone())
    }

    /// Something of the pack body being read — its seed, its marker, its columns — or `None` when
    /// it is the run's own columns that are read.
    fn body_scope<T>(
        &self,
        take: impl Fn(&std::rc::Rc<str>, &std::rc::Rc<str>, &Overlay) -> T,
    ) -> Option<T> {
        let scopes = self.scopes.borrow();
        scopes.iter().rev().find_map(|scope| match scope {
            Scope::Body {
                seed,
                inject,
                columns,
            } => Some(take(seed, inject, columns)),
            Scope::Fellows(_) => None,
        })
    }

    fn value_of(&self, column: &Column, row: i32) -> EngineResult<Option<String>> {
        match column {
            Column::PoolField {
                table,
                reference,
                field,
                filter,
                equality,
                buckets,
                domain,
            } => {
                if !self.has_row(domain, row)? {
                    return Ok(None);
                }
                let m = self.pool_member(table, reference, filter, equality, buckets, row)?;
                Ok(Some(
                    table
                        .columns
                        .get(field)
                        .and_then(|c| c.get(m).cloned())
                        .unwrap_or_default(),
                ))
            }
            Column::RowPoolField { pool, field } => {
                let table = self.row_pool_table(pool, row)?;
                Ok(Some(
                    table
                        .columns
                        .get(field)
                        .map(|members| members.join(","))
                        .unwrap_or_default(),
                ))
            }
            Column::RowPoolLength { pool } => {
                Ok(Some(self.row_pool_table(pool, row)?.count.to_string()))
            }
            Column::RowPoolRenewed { pool } => Ok(Some(bool_text(
                pool.renewed_at(row.max(0) as usize, &LiveRows { engine: self })?,
            ))),
            Column::GroupPoolField {
                pool,
                reference,
                field,
                filter,
                pick,
                domain,
            } => {
                if !self.has_row(domain, row)? {
                    return Ok(None);
                }
                Ok(self
                    .group_member(pool, reference, filter, pick, row)?
                    .map(|(table, m)| {
                        table
                            .columns
                            .get(field)
                            .and_then(|c| c.get(m).cloned())
                            .unwrap_or_default()
                    }))
            }
            Column::Count => Ok(Some((row + 1).to_string())),
            Column::First => Ok(Some(bool_text(row == 0))),
            Column::Last => Ok(Some(bool_text(row == self.count - 1))),
            Column::Total => Ok(Some(self.count.to_string())),

            Column::QuantileSweep {
                domain,
                source,
                decimals,
                key,
                stream,
                modifier,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                // At the row's number among the column's rows, counted down the file — the index
                // the in-memory engine reads the same cell at.
                let value = quantile::exact_at(
                    source,
                    *decimals,
                    *key,
                    &self.drawing_seed(),
                    stream,
                    r as u64,
                );
                self.modify(modifier, row, Some(value), 0)
            }

            Column::Sequential {
                domain,
                list,
                cycle,
                walk,
                modifier,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let Some(spec) = walk else {
                    let value = memory::pick_sequential(list, r as usize, *cycle)?;
                    return self.modify(modifier, row, Some(value), 0);
                };
                let raws =
                    memory::sequential_row(list, r as usize, spec.max.max(0) as usize, *cycle)?;
                let mut parts = Vec::with_capacity(raws.len());
                for (k, raw) in raws.into_iter().enumerate() {
                    parts.push(
                        self.modify(modifier, row, Some(raw), k)?
                            .unwrap_or_default(),
                    );
                }
                Ok(Some(repeat::join(&parts, spec)?))
            }

            Column::WalkFlag {
                domain,
                list,
                cycle,
                walk,
                modifier,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let raws =
                    memory::sequential_row(list, r as usize, walk.max.max(0) as usize, *cycle)?;
                Ok(Some(self.element_labels(
                    modifier.as_ref(),
                    row,
                    &raws,
                    &walk.separator,
                )))
            }

            Column::WalkedDate {
                domain,
                axis,
                cycle,
                modifier,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let value = axis.at(walked_step(axis, r, *cycle)?)?;
                self.modify(modifier, row, Some(value), 0)
            }

            Column::Counter {
                domain,
                attrs,
                up,
                modifier,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let value = crate::generators::counter::value_at(attrs, i64::from(r), *up)?;
                self.modify(modifier, row, Some(value), 0)
            }

            Column::Timeseries {
                domain,
                spec,
                stream,
                modifier,
            } => {
                // The value is read at the ROW, not at the population index a
                // subset hands out: the time axis is the run's, so a `<mix>`
                // case or a `parent=` child continues the same wave.
                if !self.has_row(domain, row)? {
                    return Ok(None);
                }
                let row_number = i64::from(row);
                let noise = spec.noise(row_number, |r| {
                    let purpose = format!("{stream}:ts");
                    let u = seekable::uniforms(&self.drawing_seed(), &purpose, r, 2);
                    timeseries::standard_normal(u[0], u[1])
                });
                let value =
                    numbers::to_fixed(timeseries::value_at(spec, row_number, noise), spec.decimals);
                self.modify(modifier, row, Some(value), 0)
            }

            Column::Pattern {
                domain,
                drawing,
                stream,
                modifier,
            } => {
                // Stretched across the run, inside a subset too: row `row` of
                // `count` reads at row/(count−1).
                if !self.has_row(domain, row)? {
                    return Ok(None);
                }
                let denom = if self.count > 1 {
                    (self.count - 1) as f64
                } else {
                    1.0
                };
                let u = if drawing.draws() {
                    seekable::uniforms(&self.drawing_seed(), &format!("{stream}:pat"), row, 1)[0]
                } else {
                    0.0
                };
                let value = drawing.value_at(f64::from(row) / denom, u);
                self.modify(modifier, row, Some(value), 0)
            }

            Column::LinkedFile {
                domain,
                source,
                stream,
                by_group,
                modifier,
            } => {
                let at = if *by_group {
                    self.pop_index_at(domain, row)?
                } else {
                    self.has_row(domain, row)?.then_some(row)
                };
                let Some(at) = at else {
                    return Ok(None);
                };
                let lines =
                    memory::plain_link_deck(&self.drawing_seed(), stream, source.rows.len())?;
                let value = file::cell_at(source, lines.category_at(at as u64));
                self.modify(modifier, row, Some(value), 0)
            }

            Column::Quota(quota) => self.quota_value(quota, row),
            Column::QuotaFlag(quota) => self.quota_flag(quota, row),

            Column::LengthGroups {
                domain,
                gen,
                choices,
                deck: dealt,
                stream,
                modifier,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let card = dealt.card(r as u64, &LiveRows { engine: self })?;
                let Some(&group) = choices.get(card) else {
                    return Ok(None);
                };
                let pinned = Gen::new(gen.gen_type.clone(), number::pin_length(&gen.attrs, group));
                let value = self.one_value(&pinned, stream, row)?.0;
                self.modify(modifier, row, Some(value), 0)
            }

            Column::Repeated {
                domain,
                gen,
                separator,
                accumulate,
                deal,
                stream,
                distinct,
                missed,
                groups,
                flags,
            } => {
                let rows = LiveRows { engine: self };
                let slots = match groups {
                    Some(_) => domain.slots_at(row, deal, &rows)?,
                    None => domain.keep_at(row, deal, &rows)?.map(|keep| (keep, 0)),
                };
                let Some((keep, start)) = slots else {
                    return Ok(None);
                };
                let mut parts = Vec::with_capacity(keep);
                // Under `distinct` the surviving value may have come off `#e{k}r3` rather
                // than the first attempt, so the FLAG has to be resolved on the same
                // sub-stream. Replaying the draw is what finds out which one won; asking
                // the first attempt would flag a value that was thrown away.
                let mut seen: Vec<String> = Vec::new();
                for k in 0..keep {
                    let gen = groups.as_ref().map_or(gen, |g| g.at(start + k as u64));
                    // A drawn generator has no pool to draw down, so `distinct` is
                    // rejection sampling on fresh sub-streams — the same ids the reference
                    // uses, so the two agree value for value.
                    let element =
                        |suffix: &str| self.one_value(gen, &format!("{stream}#e{k}{suffix}"), row);
                    let draw_at = |suffix: &str| element(suffix).map(|(value, _)| value);
                    let suffix = if *distinct {
                        let (value, suffix) =
                            redraw_until_fresh_at(&seen, &gen.gen_type, missed, draw_at)?;
                        seen.push(value);
                        suffix
                    } else {
                        String::new()
                    };
                    if *flags {
                        parts.push(bool_text(element(&suffix)?.1));
                    } else if *distinct {
                        parts.push(seen[seen.len() - 1].clone());
                    } else {
                        parts.push(draw_at("")?);
                    }
                }
                let running = match accumulate {
                    Some(op) => match crate::generators::accumulate::apply(&parts, op) {
                        Ok(values) => values,
                        Err(message) => return invalid(&message),
                    },
                    None => parts,
                };
                Ok(Some(running.join(separator)))
            }

            Column::RepeatedBody {
                domain,
                body,
                spec,
                deal,
                modifier,
                flags,
                ..
            } => {
                let rows = LiveRows { engine: self };
                let Some((keep, start)) = domain.slots_at(row, deal, &rows)? else {
                    return Ok(None);
                };
                let raws = (start..start + keep as u64)
                    .map(|slot| Ok(self.value_of(body, slot as i32)?.unwrap_or_default()))
                    .collect::<EngineResult<Vec<String>>>()?;
                if *flags {
                    let labels =
                        self.element_labels(modifier.as_ref(), row, &raws, &spec.separator);
                    return Ok(Some(labels));
                }
                self.joined(raws, spec, modifier, row).map(Some)
            }

            Column::ByAddress(by) => match self.address_at(by, row)? {
                Some(part) => self.value_of(&part.column, row),
                None => Ok(None),
            },
            Column::AddressFlag(by) => match self.address_at(by, row)? {
                Some(part) => match &part.flag {
                    Some(flag) => self.value_of(flag, row),
                    None => Ok(Some(bool_text(false))),
                },
                None => Ok(None),
            },

            Column::Plain {
                domain,
                gen,
                stream,
            } => {
                if !self.has_row(domain, row)? {
                    return Ok(None);
                }
                Ok(Some(self.one_value(gen, stream, row)?.0))
            }

            Column::AnomalyFlag {
                domain,
                gen,
                stream,
                probability,
                raw,
                factor,
                missing,
            } => {
                if !self.has_row(domain, row)? {
                    return Ok(None);
                }
                if let Some(raw) = raw {
                    let before = self.value_of(raw, row)?.unwrap_or_default();
                    let u =
                        seekable::uniforms(&self.drawing_seed(), &format!("{stream}#anom"), row, 1)
                            [0];
                    // Spiked means the printed value changed, not merely that the row was
                    // selected: `0` times any factor is still `0`, and is no outlier.
                    let outlier = if u < *probability {
                        imperfections::spike_of(&before, *factor)
                    } else {
                        None
                    };
                    let spiked = outlier.is_some();
                    if let Some(missing) = missing {
                        // The condition reads the value the blanking pass would see — after
                        // the spike, exactly as the in-memory pass does.
                        let value = outlier.unwrap_or(before);
                        let here = [row.max(0) as usize];
                        let eligible = self.settled(memory::missing_row_eligible(
                            missing.when.as_deref(),
                            Some(memory::Neighbours {
                                siblings: self,
                                rows: &here,
                            }),
                            here[0],
                            &value,
                        ))?;
                        if eligible
                            && seekable::uniforms(
                                &self.drawing_seed(),
                                &format!("{stream}#miss"),
                                row,
                                1,
                            )[0] < missing.probability
                        {
                            return Ok(Some(bool_text(false)));
                        }
                    }
                    return Ok(Some(bool_text(spiked)));
                }
                Ok(Some(bool_text(self.one_value(gen, stream, row)?.1)))
            }

            Column::Text(text) => Ok(Some(text.clone())),
            Column::CaseText(text) => {
                let body = self.body_scope(|_, inject, _| inject.clone());
                let inject = body.as_deref().or(self.env.config.inject.as_deref());
                let lookup = StreamLookup { engine: self, row };
                interpolate::apply(text, inject, &lookup).map(Some)
            }

            Column::Constant { domain, text } => {
                Ok(self.has_row(domain, row)?.then(|| text.clone()))
            }

            Column::Cases { rows, cases } => {
                match self.part_at(rows, row)?.and_then(|part| cases.get(part)) {
                    Some(parts) => self.join_parts(parts, row).map(Some),
                    None => Ok(None),
                }
            }

            Column::MixFlag { rows, anomaly } => Ok(self
                .part_at(rows, row)?
                .map(|part| bool_text(anomaly.get(part).copied().unwrap_or(false)))),

            Column::Branches { rows, branches } => {
                match self.part_at(rows, row)?.and_then(|part| branches.get(part)) {
                    Some(column) => self.value_of(column, row),
                    None => Ok(None),
                }
            }

            Column::BranchFlag { rows, flags } => {
                let Some(part) = self.part_at(rows, row)? else {
                    return Ok(None);
                };
                let flag = match flags.get(part) {
                    Some(Some(flag)) => self.value_of(flag, row)?,
                    _ => None,
                };
                Ok(Some(flag.unwrap_or_else(|| bool_text(false))))
            }

            Column::Distinct { group, at } => {
                let cells = self.settled_row(group, row)?;
                let value = cells.get(*at).and_then(Repaired::value);
                Ok(value.map(str::to_string))
            }

            Column::Composed { parts, witness } => {
                let mut text = String::new();
                let mut active = false;
                for part in parts {
                    match part {
                        Part::Text(literal) => text.push_str(literal),
                        Part::Column(column) => {
                            // A row outside the parent's filter has no value in
                            // any part, and the composed cell is absent rather
                            // than a string of bare literals.
                            if let Some(value) = self.value_of(column, row)? {
                                active = true;
                                text.push_str(&value);
                            }
                        }
                    }
                }
                match witness {
                    // Nothing unnamed draws here, so the value is the literals
                    // alone — constant, but still absent on a row this sequence
                    // does not apply to. A named field draws for exactly those
                    // rows and is asked instead.
                    Some(field) => Ok(self.value_of(field, row)?.map(|_| text)),
                    None => Ok(active.then_some(text)),
                }
            }

            Column::ExactUniq(resolver) => Ok(Some(resolver.value_at(row))),

            Column::EnvUniq {
                group,
                at,
                overrides,
                ..
            } => match overrides.get(&row) {
                Some(replaced) => Ok(Some(replaced.clone())),
                None => self.before_the_trade(group, *at, row),
            },

            Column::Compute { domain, .. } if !self.has_row(domain, row)? => Ok(None),
            Column::Compute { name, tree, .. } => {
                let fields = StreamFields { engine: self, row };
                let made = compute::evaluate_row(name, tree, row.max(0) as usize, &fields);
                self.settled(made.map(Some).map_err(|e| EngineError::Invalid(e.message)))
            }

            Column::PackBody {
                domain,
                columns,
                output,
                inject,
                seed,
                modifier,
                ..
            } => {
                // Read at the row's number among the column's rows, counted down the file — the
                // index the in-memory engine reads the body at too — so the body's own built-ins
                // (`_count`, `_last`) describe the row's place in the whole run.
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let text = self.pack_text(columns, output, inject, seed, r)?;
                // Only now, with the body's seed off again: the modifier belongs to the column
                // that NAMED the pack, and draws on that column's keyed streams.
                self.modify(modifier, row, Some(text), 0)
            }

            Column::DrawnAgain(of) => match self.cell_again(of, row)? {
                Some((value, _)) => Ok(Some(value)),
                None => self.value_of(&of.was, row),
            },

            Column::Choices { walk, flag } => {
                let cell = self.walked_choice(walk, row)?;
                Ok(cell.map(|(value, label)| if *flag { label } else { value }))
            }

            Column::DateOffset(offset) => {
                let Some(landed) = self.offset_landed(offset, row)? else {
                    return Ok(None);
                };
                let attrs = &offset.gen.attrs;
                let fmt = attrs.get("format").map(|s| s.trimmed()).unwrap_or("");
                let fmt = if fmt.is_empty() { "L" } else { fmt };
                // Its own `local=` first, as on any other date.
                let print_in = attrs.get("local").map(String::as_str).or(self
                    .env
                    .config
                    .locale
                    .as_deref());
                Ok(Some(date::format::format(landed, Some(fmt), print_in)))
            }

            Column::Formula { domain, .. } if !self.has_row(domain, row)? => Ok(None),
            Column::Formula { expr, decimals, .. } => self.settled(formula::value_at_row(
                expr,
                *decimals,
                row.max(0) as usize,
                &|name| self.has_column(name),
                &|name| self.made(self.value_at(name, row)),
                // No previous row here, ever: this engine resolves ANY row without
                // touching the one before it — that is its whole design — so `prev()`
                // is refused rather than answered from a row it never computed.
                None,
                Some(&|name| self.list_at(name, row)),
            )),
        }
    }

    /// Where row `row` of an offset lands, or `None` when the row has no date: outside its
    /// parent's pick or its branch, or with nothing in the column it measures from.
    fn offset_landed(
        &self,
        offset: &Offset,
        row: i32,
    ) -> EngineResult<Option<date::PlainDateTime>> {
        if offset.again.is_some() {
            self.met.set(Firmness::Drawn);
        }
        if let Some((seen, landed)) = *offset.last.borrow() {
            if seen == row {
                return Ok(landed);
            }
        }
        let landed = if self.has_row(&offset.domain, row)? {
            let seed = self.drawing_seed();
            let seed = match &offset.again {
                Some(redraw) => format!("{seed}|{redraw}").into(),
                None => seed,
            };
            date_offset::landed_at(
                &offset.name,
                &offset.stream,
                &offset.gen.attrs,
                &seed,
                row.max(0) as usize,
                &|name| self.value_at(name, row),
                &|name| self.instant_at(name, row),
            )?
        } else {
            None
        };
        *offset.last.borrow_mut() = Some((row, landed));
        Ok(landed)
    }

    /// The date behind row `row`'s cell of column `name` (see `sequence::instants`), `None` when
    /// its text is all there is.
    fn instant_at(&self, name: &str, row: i32) -> EngineResult<Instant> {
        let overlay = self.overlay_of(name);
        let columns = overlay.as_ref().map_or(&self.columns, |s| &s.columns);
        match columns.get(name) {
            Some(column) => self.date_of(column, row),
            None => Ok(None),
        }
    }

    /// The date behind a cell.
    ///
    /// The in-memory engine keeps the dates in an array beside the text. A streaming column has no
    /// array, so it answers a row at a time, and only when an offset asks: a drawn date rebuilds
    /// the row's draw with the date kept, a walked axis reads its own step, and every column made
    /// of others asks the one that made the row — by the same choice [`StreamEngine::value_of`]
    /// makes for the text.
    fn date_of(&self, column: &Column, row: i32) -> EngineResult<Instant> {
        match column {
            Column::DrawnAgain(of) => match self.cell_again(of, row)? {
                Some((_, instant)) => Ok(instant),
                None => self.date_of(&of.was, row),
            },
            Column::DateOffset(offset) => {
                let landed = self.offset_landed(offset, row)?;
                let format = offset.gen.attrs.get("format").map(String::as_str);
                Ok(Some(landed.map_or(NO_DATE, |at| {
                    kept::keep_date(at, kept::parts_of(format))
                })))
            }
            Column::WalkedDate {
                domain,
                axis,
                cycle,
                modifier,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let step = walked_step(axis, r, *cycle)?;
                let date = axis.kept_at(step)?;
                self.unless_blanked(modifier, row, axis.at(step)?, date)
            }
            Column::ByAddress(by) => match self.address_at(by, row)? {
                Some(part) => self.date_of(&part.column, row),
                None => Ok(None),
            },
            // A template is asked as well: a pack may print a date, and only its build knows.
            Column::Plain {
                domain,
                gen,
                stream,
            } if matches!(gen.gen_type.as_str(), "date" | "template") => {
                if !self.has_row(domain, row)? {
                    return Ok(None);
                }
                let mut dates = Vec::new();
                self.dated_value(gen, stream, row, Some(&mut dates))?;
                Ok(instants::only(&dates))
            }
            // A body that prints one column and nothing else prints that column's date.
            Column::PackBody {
                domain,
                columns,
                output,
                inject,
                printed: Some(printed),
                seed,
                modifier,
                ..
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let scope = Scope::Body {
                    seed: seed.clone(),
                    inject: inject.clone(),
                    columns: columns.clone(),
                };
                let Some(date) = self.within(scope, || self.instant_at(printed, r))? else {
                    return Ok(None);
                };
                let raw = self.pack_text(columns, output, inject, seed, r)?;
                self.unless_blanked(modifier, row, raw, date)
            }
            Column::Composed { parts, .. } => match parts.as_slice() {
                [Part::Column(whole)] => self.date_of(whole, row),
                _ => Ok(None),
            },
            Column::Cases { rows, cases } => {
                let taken = self.part_at(rows, row)?.and_then(|part| cases.get(part));
                match taken.and_then(|parts| whole_part(parts)) {
                    Some(whole) => self.date_of(whole, row),
                    None => Ok(None),
                }
            }
            Column::Branches { rows, branches } => {
                match self.part_at(rows, row)?.and_then(|part| branches.get(part)) {
                    Some(branch) => self.date_of(branch, row),
                    None => Ok(None),
                }
            }
            // A row the group drew again was printed from the new draw's date.
            Column::Distinct { group, at } => match self.settled_row(group, row)?.get(*at) {
                Some(Repaired::Redrawn(drawn)) => Ok(drawn.instant),
                _ => self.as_drawn(group, || self.date_of(&group.members[*at].base, row)),
            },
            // A cell the group moved brought its date along.
            Column::EnvUniq {
                group, at, from, ..
            } => {
                let held = from.get(&(row.max(0) as usize)).map_or(row, |r| *r as i32);
                match self.redrawn_by_uniq(group, *at, held)? {
                    Some(drawn) => Ok(drawn.instant),
                    None => self.within(Scope::Fellows(group.drawn.clone()), || {
                        self.date_of(&group.members[*at].base, held)
                    }),
                }
            }
            // A member's own date, whatever the pool printed it as.
            Column::PoolField {
                table,
                reference,
                field,
                filter,
                equality,
                buckets,
                domain,
            } if table.instants.contains_key(field) => {
                if !self.has_row(domain, row)? {
                    return Ok(None);
                }
                let m = self.pool_member(table, reference, filter, equality, buckets, row)?;
                Ok(table.instant(field, m))
            }
            Column::GroupPoolField {
                pool,
                reference,
                field,
                filter,
                pick,
                domain,
            } if pool.dates.kept.contains(field) => {
                if !self.has_row(domain, row)? {
                    return Ok(None);
                }
                let member = self.group_member(pool, reference, filter, pick, row)?;
                Ok(member.and_then(|(table, m)| table.instant(field, m)))
            }
            _ => Ok(None),
        }
    }

    /// What a pack body prints at its row `r`.
    ///
    /// The body's own seed for as long as its columns are being read, then off again: everything
    /// inside was keyed by it when the nested engine planned it, and the draws it left until value
    /// time have to agree with that.
    fn pack_text(
        &self,
        columns: &Overlay,
        output: &str,
        inject: &std::rc::Rc<str>,
        seed: &std::rc::Rc<str>,
        r: i32,
    ) -> EngineResult<String> {
        let scope = Scope::Body {
            seed: seed.clone(),
            inject: inject.clone(),
            columns: columns.clone(),
        };
        let lookup = BodyLookup {
            engine: self,
            columns: &columns.columns,
            row: r,
        };
        self.within(scope, || {
            self.settled(interpolate::apply(output, Some(inject), &lookup))
        })
    }

    /// The whole group's cells on one row, the ones that repeated another drawn again.
    fn settle_group(&self, group: &DistinctGroup, row: i32) -> EngineResult<Vec<Repaired>> {
        let members = &group.members;
        let mut cells: Vec<Repaired> = Vec::with_capacity(members.len());
        for member in members {
            cells.push(Repaired::Kept(self.value_of(&member.base, row)?));
        }

        for held in &group.groups {
            let texts: Vec<Option<&str>> = held.iter().map(|&at| cells[at].value()).collect();
            if !repeats_on_row(&texts) {
                continue;
            }
            let mut stances = Vec::with_capacity(held.len());
            let mut asked = Vec::with_capacity(held.len());
            for (&at, text) in held.iter().zip(texts) {
                let member = &members[at];
                let stance = self.stance_of(member, row)?;
                asked.push(RowCell {
                    // A row its parent filtered out has nothing to settle.
                    value: text.unwrap_or_default(),
                    firmness: stance.firmness,
                    missed: &member.missed,
                    keeps: stance.keeps,
                });
                stances.push(stance);
            }
            let redraw = |m: usize, attempt: usize, keep: Keep| {
                let tag = format!("{}{attempt}", group.tag);
                self.redraw(&members[held[m]], &stances[m], &tag, keep, row)
            };
            let refuse = |m: usize, attempts: usize| {
                EngineError::Invalid(format!(
                    "{} \"{}\" different from the others after {attempts} attempts — \
                     its source likely has too few distinct values.",
                    group.complaint, members[held[m]].name
                ))
            };
            let settled = settle_row(&asked, redraw, refuse)?;
            for (&at, again) in held.iter().zip(settled) {
                if let Some(again) = again {
                    cells[at] = Repaired::Redrawn(again);
                }
            }
        }
        Ok(cells)
    }

    /// How a member's cell stands on this row, and what it was dealt.
    fn stance_of<'m>(&self, member: &'m GroupMember, row: i32) -> EngineResult<Stance<'m>> {
        let spec: &SequenceSpec = &member.spec;
        let subject = |on: &str| self.made(self.value_at(on, row)).unwrap_or_default();
        let dealt = match member.in_parts {
            true => self.parts_dealt(spec, &member.base, row)?,
            false => None,
        };
        let cell = match dealt {
            Some(dealt) => {
                let cell = parts_of_cell(spec, dealt, &subject, &member.known, &self.env);
                Some(self.settled(cell)?)
            }
            None => None,
        };
        // Which branch of a `<switch>` a row takes, its subject says and no deck does.
        let own = match spec.is_switch() {
            true => Dealt::default(),
            false => self.dealt_at(&member.base, row)?,
        };
        self.settled(Ok(Stance::of(spec, &member.stands, own, cell, subject)))
    }

    /// What each part of a cell was dealt; `None` on a row that has no cell.
    fn parts_dealt(
        &self,
        spec: &SequenceSpec,
        column: &Column,
        row: i32,
    ) -> EngineResult<Option<Vec<DealtPart>>> {
        let mut dealt = Vec::new();
        let taken = match &spec.source {
            Source::Mix(mix) => self.dealt_by_mix(mix, column, row, &mut dealt)?,
            Source::Switch(sw) => self.dealt_by_switch(sw, column, row, &mut dealt)?,
            _ => false,
        };
        Ok(taken.then_some(dealt))
    }

    /// Whether the row takes a case at all; what that was dealt goes to `dealt`.
    fn dealt_by_mix(
        &self,
        mix: &Mix,
        column: &Column,
        row: i32,
        dealt: &mut Vec<DealtPart>,
    ) -> EngineResult<bool> {
        let Some((case, parts)) = self.body_at(column, row)? else {
            return Ok(false);
        };
        dealt.push(DealtPart {
            dealt: Dealt {
                pick: Some(case),
                held: None,
            },
            text: String::new(),
        });
        self.dealt_in_body(&mix.cases[case], parts, row, dealt)?;
        Ok(true)
    }

    fn dealt_by_switch(
        &self,
        sw: &Switch,
        column: &Column,
        row: i32,
        dealt: &mut Vec<DealtPart>,
    ) -> EngineResult<bool> {
        let Some((branch, parts)) = self.body_at(column, row)? else {
            return Ok(false);
        };
        if let Some((_, body)) = bodies(sw).nth(branch) {
            self.dealt_in_body(body, parts, row, dealt)?;
        }
        Ok(true)
    }

    fn dealt_in_body(
        &self,
        body: &Case,
        columns: &[Column],
        row: i32,
        dealt: &mut Vec<DealtPart>,
    ) -> EngineResult<()> {
        for (part, column) in body.parts.iter().zip(columns) {
            match part {
                CasePart::Text(_) => {}
                CasePart::Gen(_) => dealt.push(DealtPart {
                    dealt: self.dealt_at(column, row)?,
                    text: self.value_of(column, row)?.unwrap_or_default(),
                }),
                CasePart::Mix(mix) => {
                    self.dealt_by_mix(mix, column, row, dealt)?;
                }
                CasePart::Switch(sw) => {
                    self.dealt_by_switch(sw, column, row, dealt)?;
                }
            }
        }
        Ok(())
    }

    /// The case, or the branch, this row takes, with the columns of its body.
    fn body_at<'c>(
        &self,
        column: &'c Column,
        row: i32,
    ) -> EngineResult<Option<(usize, &'c [Column])>> {
        let Column::Cases { rows, cases } = column else {
            return Ok(None);
        };
        let part = self.part_at(rows, row)?;
        Ok(part.map(|k| (k, cases[k].as_slice())))
    }

    /// A member's cell drawn again, on the stream `tag` names, which is the one the in-memory
    /// engine redraws it on.
    fn redraw(
        &self,
        member: &GroupMember,
        stance: &Stance,
        tag: &str,
        keep: Keep,
        row: i32,
    ) -> EngineResult<Drawn> {
        let cell = Cell {
            seed: &self.drawing_seed(),
            stream_id: &format!("{}#{tag}", member.spec.name),
            row: row.max(0) as usize,
            env: &self.env,
            siblings: self,
        };
        self.settled(stance.redraw(&member.spec, &cell, self, keep))
    }

    /// What a row's cell was dealt before anything in it was drawn.
    fn dealt_at(&self, column: &Column, row: i32) -> EngineResult<Dealt> {
        Ok(Dealt {
            pick: self.pick_at(column, row)?,
            held: self.held_at(column, row)?.map(HeldAt::Known),
        })
    }

    /// What the elements of a cell were dealt; `None` when they were dealt nothing.
    fn held_at(&self, column: &Column, row: i32) -> EngineResult<Option<Held>> {
        match column {
            Column::Repeated {
                domain,
                deal,
                groups: Some(groups),
                ..
            } => {
                let slots = domain.slots_at(row, deal, &LiveRows { engine: self })?;
                Ok(slots.map(|(keep, start)| groups.held(start, keep)))
            }
            Column::PackBody {
                domain, redraws, ..
            } => {
                let place = self.pop_index_at(domain, row)?;
                let redraw = redraws.get(&self.env)?;
                Ok(redraw
                    .zip(place)
                    .map(|(of, place)| of.held(place as u64, 1)))
            }
            Column::RepeatedBody {
                domain,
                deal,
                redraws,
                ..
            } => {
                let slots = domain.slots_at(row, deal, &LiveRows { engine: self })?;
                let redraw = redraws.get(&self.env)?;
                Ok(redraw
                    .zip(slots)
                    .map(|(of, (keep, start))| of.held(start, keep)))
            }
            Column::Choices { walk, .. } => self.branches_dealt(walk, row),
            // As in `pick_at`: a member has one generator.
            Column::Branches { branches, .. } => match branches.first() {
                Some(branch) => self.held_at(branch, row),
                None => Ok(None),
            },
            Column::Composed { parts, .. } => match only_column(parts) {
                Some(column) => self.held_at(column, row),
                None => Ok(None),
            },
            Column::Distinct { group, at } => self.held_at(&group.members[*at].base, row),
            _ => Ok(None),
        }
    }

    /// What a deck chose for a row before the value was drawn: the case of a `<mix>`, the length
    /// group of a number, the length of a list.
    fn pick_at(&self, column: &Column, row: i32) -> EngineResult<Option<usize>> {
        let length_of = |domain: &Domain, deal: &repeat::Deal| {
            let keep = domain.keep_at(row, deal, &LiveRows { engine: self })?;
            Ok(keep.and_then(|keep| deal.pick(keep)))
        };
        match column {
            Column::Cases { rows, .. } => self.part_at(rows, row),
            // A group takes one generator per member (TDC129), so there is one branch.
            Column::Branches { branches, .. } => match branches.first() {
                Some(branch) => self.pick_at(branch, row),
                None => Ok(None),
            },
            // One generator with text around it.
            Column::Composed { parts, .. } => match only_column(parts) {
                Some(column) => self.pick_at(column, row),
                None => Ok(None),
            },
            Column::LengthGroups { domain, deck, .. } => match self.pop_index_at(domain, row)? {
                Some(r) => deck.card(r as u64, &LiveRows { engine: self }).map(Some),
                None => Ok(None),
            },
            Column::Quota(quota) => match &quota.deal {
                Some(deal) => length_of(&quota.domain, deal),
                None => Ok(None),
            },
            Column::Repeated { domain, deal, .. } | Column::RepeatedBody { domain, deal, .. } => {
                length_of(domain, deal)
            }
            Column::Choices { walk, .. } => self.length_dealt(walk, row),
            Column::ByAddress(by) => match self.address_at(by, row)? {
                Some(built) => self.pick_at(&built.column, row),
                None => Ok(None),
            },
            // Settled by another group already.
            Column::Distinct { group, at } => self.pick_at(&group.members[*at].base, row),
            _ => Ok(None),
        }
    }

    /// The group's row, its members reading one another as they were drawn.
    fn settled_row(
        &self,
        group: &DistinctGroup,
        row: i32,
    ) -> EngineResult<std::rc::Rc<Vec<Repaired>>> {
        if let Some((held, cells)) = group.last.borrow().as_ref() {
            if *held == row {
                return Ok(cells.clone());
            }
        }
        let cells = std::rc::Rc::new(self.as_drawn(group, || self.settle_group(group, row))?);
        *group.last.borrow_mut() = Some((row, cells.clone()));
        Ok(cells)
    }

    /// Read something while the members of an env-level group are what they were before it.
    fn as_drawn<T>(&self, group: &DistinctGroup, read: impl FnOnce() -> T) -> T {
        match &group.drawn {
            Some(drawn) => self.within(Scope::Fellows(drawn.clone()), read),
            None => read(),
        }
    }

    /// A case body: its pieces, concatenated. A piece that does not apply on
    /// this row contributes nothing rather than the whole case being absent.
    fn join_parts(&self, parts: &[Column], row: i32) -> EngineResult<String> {
        let mut text = String::new();
        for part in parts {
            text.push_str(&self.value_of(part, row)?.unwrap_or_default());
        }
        Ok(text)
    }

    /// The elements a repeating row was dealt, before any modifier touched them, or `None` when
    /// the row is not in the column.
    ///
    /// `distinct` cannot read a dealt slot — a row that must not repeat itself has to CHOOSE.
    /// One uniform per pick off the row's own `#dist` stream, budgeted at the maximum length, so
    /// the row still resolves alone and the in-memory engine lands on the same values. It
    /// chooses by the deck's integer weights, as that engine does. The value and its label both
    /// read this, so a label always describes the element that was actually chosen.
    fn quota_raws(
        &self,
        quota: &Quota,
        spec: &repeat::Spec,
        deal: &repeat::Deal,
        row: i32,
    ) -> EngineResult<Option<Vec<String>>> {
        let rows = LiveRows { engine: self };
        if spec.distinct {
            let Some(keep) = quota.domain.keep_at(row, deal, &rows)? else {
                return Ok(None);
            };
            let draws = seekable::uniforms(
                &self.drawing_seed(),
                &format!("{}#dist", quota.stream_id),
                row,
                spec.max as usize,
            );
            let weights: Vec<f64> = quota.weights.iter().map(|&w| w as f64).collect();
            let mut at = 0usize;
            let picked = repeat::draw_distinct(
                &quota.values,
                &weights,
                keep,
                || {
                    let u = draws.get(at).copied().unwrap_or(1.0);
                    at += 1;
                    u
                },
                "the value list",
            )?;
            return Ok(Some(picked));
        }
        let Some((keep, start)) = quota.domain.slots_at(row, deal, &rows)? else {
            return Ok(None);
        };
        let mut raws = Vec::with_capacity(keep);
        for slot in start..start + keep as u64 {
            raws.push(self.dealt_value(quota, slot)?);
        }
        Ok(Some(raws))
    }

    /// The flag beside a REPEATING quota column: a list parallel to the values, one label per
    /// element, because one boolean could not say which element of the batch spiked.
    ///
    /// Element k reads `true` when it was really spiked — selected on `#anom` and its printed
    /// value changed, since `anomaly` multiplies a number and leaves a word (and a `0`) as it
    /// was — and not then blanked on `#miss`. Those are the very draws `modify` takes for the
    /// element, and the in-memory engine labels the same element off the same ones. Without the
    /// blanking test a cell `missing=` had emptied was labelled an outlier.
    ///
    /// A column without `repeat` takes the keyed `AnomalyFlag` instead (see `quota_column`).
    fn quota_flag(&self, quota: &Quota, row: i32) -> EngineResult<Option<String>> {
        let (Some(spec), Some(deal)) = (&quota.repeat, &quota.deal) else {
            return Ok(None);
        };
        let Some(raws) = self.quota_raws(quota, spec, deal, row)? else {
            return Ok(None);
        };
        Ok(Some(self.element_labels(
            quota.modifier.as_ref(),
            row,
            &raws,
            &spec.separator,
        )))
    }

    /// One row's `anomaly_flag` labels for a repeating column, one per element of `raws` — the
    /// row's values before any modifier touched them.
    ///
    /// Element k reads `true` when it was really spiked — selected on `#anom` and its printed
    /// value changed (`imperfections::spike_of`) — and not then blanked on `#miss`: the very
    /// draws `modify` takes for that element. Joined by the separator alone, never accumulated:
    /// a running total of true/false would mean nothing.
    fn element_labels(
        &self,
        modifier: Option<&Modifier>,
        row: i32,
        raws: &[String],
        separator: &str,
    ) -> String {
        // `anomaly="0"` leaves no modifier behind; every element is then simply not an outlier.
        let Some((modifier, anomaly)) = modifier.and_then(|m| m.anomaly.as_ref().map(|a| (m, a)))
        else {
            let labels = vec![bool_text(false); raws.len()];
            return labels.join(separator);
        };
        let seed = self.drawing_seed();
        let anom = seekable::uniforms(
            &seed,
            &format!("{}#anom", modifier.stream),
            row,
            modifier.element_draws,
        );
        let miss = modifier.missing.as_ref().map(|m| {
            (
                m.probability,
                seekable::uniforms(
                    &seed,
                    &format!("{}#miss", modifier.stream),
                    row,
                    modifier.element_draws,
                ),
            )
        });
        let labels: Vec<String> = raws
            .iter()
            .enumerate()
            .map(|(k, raw)| {
                let spiked = anom.get(k).copied().unwrap_or(1.0) < anomaly.probability
                    && imperfections::spike_of(raw, anomaly.factor).is_some();
                let blanked = miss
                    .as_ref()
                    .is_some_and(|(p, drawn)| drawn.get(k).copied().unwrap_or(1.0) < *p);
                bool_text(spiked && !blanked)
            })
            .collect();
        labels.join(separator)
    }

    /// The value on the card a list's deck deals to number `p`.
    fn dealt_value(&self, quota: &Quota, p: u64) -> EngineResult<String> {
        let card = quota.deck.card(p, &LiveRows { engine: self })?;
        Ok(quota.values.get(card).cloned().unwrap_or_default())
    }

    fn quota_value(&self, quota: &Quota, row: i32) -> EngineResult<Option<String>> {
        let (Some(spec), Some(deal)) = (&quota.repeat, &quota.deal) else {
            let Some(r) = self.pop_index_at(&quota.domain, row)? else {
                return Ok(None);
            };
            let raw = self.dealt_value(quota, r as u64)?;
            return self.modify(&quota.modifier, row, Some(raw), 0);
        };
        let Some(raws) = self.quota_raws(quota, spec, deal, row)? else {
            return Ok(None);
        };
        self.joined(raws, spec, &quota.modifier, row).map(Some)
    }

    /// The elements of a repeating cell, each through the column's modifier, as the cell prints.
    fn joined(
        &self,
        raws: Vec<String>,
        spec: &repeat::Spec,
        modifier: &Option<Modifier>,
        row: i32,
    ) -> EngineResult<String> {
        let mut parts = Vec::with_capacity(raws.len());
        for (k, raw) in raws.into_iter().enumerate() {
            let dressed = self.modify(modifier, row, Some(raw), k)?;
            parts.push(dressed.unwrap_or_default());
        }
        repeat::join(&parts, spec)
    }

    /// One row's worth of an independently-drawn generator, and whether it spiked.
    ///
    /// Inside a pack body it is seeded by the BODY: the body's columns are evaluated here, by
    /// the engine that owns the body, and a pack the body names takes its own seed from this
    /// column's identity.
    fn one_value(&self, gen: &Gen, stream_id: &str, row: i32) -> EngineResult<(String, bool)> {
        self.dated_value(gen, stream_id, row, None)
    }

    /// The same cell, and the date it was printed from when `dates` asks: from the very build that
    /// made the text — same stream, same row — so an offset measures from the date the row shows.
    fn dated_value(
        &self,
        gen: &Gen,
        stream_id: &str,
        row: i32,
        dates: Option<&mut Vec<Instant>>,
    ) -> EngineResult<(String, bool)> {
        let cell = Cell {
            seed: &self.drawing_seed(),
            stream_id,
            row: row.max(0) as usize,
            env: &self.env,
            siblings: self,
        };
        self.settled(cell.of_gen(gen, &mut cell.generator(), dates))
    }

    /// The per-row passes an inline-built value still needs.
    ///
    /// Each draws on a stream of its own, so adding one never disturbs the
    /// values. With `repeat` a row needs one draw per element, so the row's
    /// draws are pulled at once and indexed — asking for one draw and asking for
    /// the first of many give the same number.
    fn modify(
        &self,
        modifier: &Option<Modifier>,
        row: i32,
        value: Option<String>,
        element: usize,
    ) -> EngineResult<Option<String>> {
        let (Some(modifier), Some(mut result)) = (modifier, value.clone()) else {
            return Ok(value);
        };
        if let Some(outlier) = self.spike(modifier, row, &result, element) {
            result = outlier;
        }
        if let Some(missing) = self.blanking(modifier, row, &result, element)? {
            result = missing.token.clone();
        }
        transforms::format_cell(modifier.mask.as_deref(), modifier.case.as_deref(), result)
            .map(Some)
    }

    /// What `anomaly=` made of a value, `None` when it left it alone.
    fn spike(&self, modifier: &Modifier, row: i32, value: &str, element: usize) -> Option<String> {
        let anomaly = modifier.anomaly.as_ref()?;
        let u = seekable::uniforms(
            &self.drawing_seed(),
            &format!("{}#anom", modifier.stream),
            row,
            modifier.element_draws,
        );
        (u[element] < anomaly.probability)
            .then(|| imperfections::spike_of(value, anomaly.factor))
            .flatten()
    }

    /// The `missing=` that blanks a value, `None` when the row keeps it.
    fn blanking<'m>(
        &self,
        modifier: &'m Modifier,
        row: i32,
        value: &str,
        element: usize,
    ) -> EngineResult<Option<&'m imperfections::Missing>> {
        let Some(missing) = &modifier.missing else {
            return Ok(None);
        };
        // The eligibility test comes BEFORE the draw and reads the SPIKED value, both
        // exactly as the in-memory pass does — see `apply_missing`.
        let here = [row.max(0) as usize];
        let eligible = self.settled(memory::missing_row_eligible(
            missing.when.as_deref(),
            Some(memory::Neighbours {
                siblings: self,
                rows: &here,
            }),
            here[0],
            value,
        ))?;
        let u = seekable::uniforms(
            &self.drawing_seed(),
            &format!("{}#miss", modifier.stream),
            row,
            modifier.element_draws,
        );
        Ok((eligible && u[element] < missing.probability).then_some(missing))
    }

    /// The date behind a cell printed from `date`, once the modifiers ran over its text: a cell
    /// `missing=` blanked holds none.
    fn unless_blanked(
        &self,
        modifier: &Option<Modifier>,
        row: i32,
        raw: String,
        date: i64,
    ) -> EngineResult<Instant> {
        let Some(modifier) = modifier else {
            return Ok(Some(date));
        };
        let value = self.spike(modifier, row, &raw, 0).unwrap_or(raw);
        let blanked = self.blanking(modifier, row, &value, 0)?.is_some();
        Ok(Some(if blanked { NO_DATE } else { date }))
    }
}

// ── writing ──────────────────────────────────────────────────────────────────

impl StreamEngine<'_> {
    fn text_result(&self) -> EngineResult<String> {
        let mut out = String::new();
        self.write_result(&mut out)?;
        Ok(out)
    }

    /// The run, written a record at a time into any sink that accepts text.
    ///
    /// The same code path `text_result` uses, so the bytes cannot differ between
    /// a run bound for a String and one bound for a file or stdout — the
    /// difference is only where each record goes once it exists. That is what
    /// lets `-o` and a pipe hold one row instead of the whole output, which is
    /// what "streaming" was supposed to mean here and did not.
    ///
    /// The sink is handed whole records — the `before` fixture, then each row
    /// with its block fixtures and delimiter, then `after` — never a part of
    /// one. A row that fails halfway is built in a buffer of its own and never
    /// reaches the sink, so stdout, which cannot take anything back, holds
    /// exactly the rows before the failing one.
    pub fn write_result<W: std::fmt::Write>(&self, sink: &mut W) -> EngineResult<()> {
        let fx = &self.env.config.fixtures;
        let each = memory::each_info(self.env.config);

        // One buffer for the whole run, cleared per record: the copy into the
        // sink is a memcpy, and an allocation per row would not be.
        let mut record = String::new();
        self.emit(&mut record, &fx.before, 0, &each)?;
        write_all(sink, &record)?;
        // About one report per half-percent: cheap enough to leave on always.
        let total = self.count.max(0) as usize;
        let report_every = (total / 200).max(1);
        for row in 0..self.count {
            record.clear();
            let out = &mut record;
            if let Some(report) = self.on_progress {
                let done = row.max(0) as usize;
                if done % report_every == 0 {
                    report("render", done, total);
                }
            }
            // Before the row is written, not after: a row that fails its own
            // config's claim should not reach the file when the engine can
            // still help it.
            self.check_row_assertions(row.max(0) as usize)?;
            self.emit(out, &fx.before_block, row, &each)?;

            let mut active = Vec::new();
            for line in &self.env.config.block {
                // An each= line asks its if= of every element instead, with the element in
                // scope, and a <group> decides its own if= as a whole.
                let keep = match &line.if_expr {
                    None => true,
                    Some(_) if line.each.is_some() || line.items.is_some() => true,
                    Some(expr) => self.condition(expr, row)?,
                };
                if keep {
                    active.push(line);
                }
            }

            // The OUTPUT lines, not the <line> ELEMENTS — see the note in the
            // in-memory engine. The two must agree byte for byte, so they count
            // the same thing.
            let mut emitted: Vec<String> = Vec::new();
            for line in &active {
                emitted.extend(self.render_line(line, row, &each)?);
            }
            for (i, text) in emitted.iter().enumerate() {
                self.emit(out, &fx.before_line, row, &each)?;
                write_all(out, text)?;
                self.emit(out, &fx.after_line, row, &each)?;
                if i + 1 < emitted.len() {
                    self.emit(out, &fx.delimiter_line, row, &each)?;
                }
            }

            self.emit(out, &fx.after_block, row, &each)?;
            if row + 1 < self.count {
                self.emit(out, &fx.delimiter_block, row, &each)?;
            }
            write_all(sink, &record)?;
        }
        record.clear();
        self.emit(&mut record, &fx.after, (self.count - 1).max(0), &each)?;
        write_all(sink, &record)?;
        // Said at the end as well as along the way: a phase a watcher sees CLOSE
        // is a phase it can tell from a stall. The sweep above reports every
        // half-percent and so stops short.
        if let Some(report) = self.on_progress {
            report("render", total, total);
        }
        Ok(())
    }

    fn emit<W: std::fmt::Write>(
        &self,
        to: &mut W,
        lines: &[Line],
        row: i32,
        each_info: &[(String, i32)],
    ) -> EngineResult<()> {
        for line in lines {
            // Its if= is read on the row the fixture stands beside — see the in-memory engine.
            if line.items.is_none() && line.each.is_none() {
                if let Some(expr) = &line.if_expr {
                    if !self.condition(expr, row)? {
                        continue;
                    }
                }
            }
            // A fixture line is one output line, and `render_line` hands back the LINES.
            for text in self.render_line(line, row, each_info)? {
                write_all(to, &text)?;
            }
        }
        Ok(())
    }

    fn render_line(
        &self,
        line: &Line,
        row: i32,
        each_info: &[(String, i32)],
    ) -> EngineResult<Vec<String>> {
        let inject = self.env.config.inject.as_deref();
        let lookup = StreamLookup { engine: self, row };
        // A per-row pool walks THIS row's table, its `_item_id`s in a block of their own per
        // row — see the in-memory engine.
        let pools = |name: &str, at: usize| -> Option<super::each::Walked<'_>> {
            if let Some(access) = self.row_pools.get(name) {
                if self.count <= 0 {
                    return None;
                }
                return match self.row_pool_table(access, at as i32) {
                    Ok(table) => Some(super::each::Walked::Row(table, at * access.max_members)),
                    Err(e) => {
                        self.remember(e);
                        None
                    }
                };
            }
            self.pool_tables
                .get(name)
                .map(|t| super::each::Walked::Run(t.as_ref()))
        };
        if line.items.is_some() {
            return self.settled(super::each::render_group(
                line,
                row.max(0) as usize,
                inject,
                each_info,
                &pools,
                &lookup,
            ));
        }
        if let Some(name) = trim_to_none(line.each.as_deref()) {
            return self.settled(super::each::render(
                line,
                name,
                row.max(0) as usize,
                inject,
                each_info,
                &pools,
                &lookup,
            ));
        }
        let mut template = String::new();
        for part in &line.parts {
            let keep = match &part.if_expr {
                None => true,
                Some(expr) => self.condition(expr, row)?,
            };
            if keep {
                template.push_str(&part.text);
            }
        }
        let mut text = self.settled(interpolate::apply(&template, inject, &lookup))?;
        text.push('\n');
        Ok(vec![text])
    }

    fn condition(&self, expression: &str, row: i32) -> EngineResult<bool> {
        let scope = StreamLookup { engine: self, row };
        self.settled(evaluate::as_condition(expression, &scope).map_err(EngineError::from))
    }

    /// A reader's answer, unless a cell it read could not be made. That is the reason then,
    /// whatever the reader made of the blank left in its place.
    fn settled<T>(&self, answer: EngineResult<T>) -> EngineResult<T> {
        self.raise_pending()?;
        answer
    }

    /// A cell for a reader that has nowhere to put an error: blank, with the failure kept for
    /// [`Self::raise_pending`].
    fn made<T>(&self, cell: EngineResult<Option<T>>) -> Option<T> {
        cell.unwrap_or_else(|e| {
            self.remember(e);
            None
        })
    }

    fn remember(&self, error: EngineError) {
        let mut slot = self.failure.borrow_mut();
        if slot.is_none() {
            *slot = Some(error);
        }
    }

    /// Re-raise whatever a lookup swallowed, if anything did.
    fn raise_pending(&self) -> EngineResult<()> {
        match self.failure.borrow_mut().take() {
            Some(e) => Err(e),
            None => Ok(()),
        }
    }
}

/// What a name resolves to on one row.
///
/// A cell that fails reads as empty HERE and is recorded on the engine, because
/// this layer answers a name with a string and has nowhere to put a `Result`.
/// [`StreamEngine::raise_pending`] is what turns it back into one.
struct StreamLookup<'a, 'b> {
    engine: &'a StreamEngine<'b>,
    row: i32,
}

/// The lazy registry as a pool with a lifetime reads it: any row of any column above the pool,
/// computed when asked.
struct LiveRows<'a, 'b> {
    engine: &'a StreamEngine<'b>,
}

impl row_pool::Rows for LiveRows<'_, '_> {
    fn has(&self, name: &str) -> bool {
        self.engine.has_column(name)
    }

    fn cell(&self, name: &str, row: usize) -> EngineResult<Option<String>> {
        self.engine.value_at(name, row as i32)
    }

    fn instant(&self, name: &str, row: usize) -> EngineResult<Instant> {
        self.engine.instant_at(name, row as i32)
    }

    fn list(&self, name: &str, row: usize) -> EngineResult<Option<Vec<String>>> {
        self.engine.elements_at(name, row as i32)
    }

    fn holds(&self, condition: &str, row: usize) -> EngineResult<bool> {
        self.engine.condition(condition, row as i32)
    }
}

impl Lookup for StreamLookup<'_, '_> {
    fn has(&self, name: &str) -> bool {
        self.engine.has_column(name)
    }

    fn list(&self, name: &str) -> Option<Vec<String>> {
        self.engine.list_at(name, self.row)
    }

    fn value(&self, name: &str) -> String {
        match self.engine.value_at(name, self.row) {
            Ok(value) => value.unwrap_or_default(),
            Err(e) => {
                self.engine.remember(e);
                String::new()
            }
        }
    }
}

/// The streaming half of the sibling seam: a column is asked for a value at a row, and
/// the lazy registry computes exactly that row of exactly that column.
///
/// A forward reference cannot arrive here — TDC240 refuses a parameter naming a column
/// declared below it — so this never asks the registry to build a column that is asking
/// for this one.
/// The columns before an env-level `<uniq>` moves its members, as the group asks about them.
struct AsDrawn<'a, 'e> {
    engine: &'a StreamEngine<'e>,
    failure: &'a RefCell<Option<EngineError>>,
}

impl RowReader for AsDrawn<'_, '_> {
    fn is_column(&self, name: &str) -> bool {
        self.engine.columns.contains_key(name)
    }

    fn value(&self, name: &str, row: usize) -> String {
        self.engine.value_or_note(name, row as i32, self.failure)
    }

    fn holds(&self, when: &str, row: usize) -> bool {
        let beside = memory::Neighbours {
            siblings: self.engine,
            rows: &[row],
        };
        let answer = memory::missing_row_eligible(Some(when), Some(beside), row, "");
        self.engine.settled(answer).unwrap_or_else(|error| {
            self.failure.borrow_mut().get_or_insert(error);
            false
        })
    }
}

impl memory::Siblings for StreamEngine<'_> {
    fn has(&self, name: &str) -> bool {
        self.has_column(name)
    }

    fn at(&self, name: &str, row: usize) -> Option<String> {
        match self.value_at(name, row as i32) {
            Ok(value) => value,
            Err(e) => {
                self.remember(e);
                None
            }
        }
    }

    fn list(&self, name: &str, row: usize) -> Option<Vec<String>> {
        self.list_at(name, row as i32)
    }

    fn instant(&self, name: &str, row: usize) -> Instant {
        self.instant_at(name, row as i32).unwrap_or_else(|e| {
            self.remember(e);
            None
        })
    }
}

/// The columns beside a `<case>` a `<distinct>` draws again.
impl memory::Beside for StreamEngine<'_> {
    fn has(&self, name: &str) -> bool {
        self.has_column(name)
    }

    fn text(&self, name: &str, row: usize) -> Option<Cow<'_, str>> {
        memory::Siblings::at(self, name, row).map(Cow::Owned)
    }
}

impl evaluate::Scope for StreamLookup<'_, '_> {
    fn has(&self, name: &str) -> bool {
        Lookup::has(self, name)
    }

    fn value(&self, name: &str) -> String {
        Lookup::value(self, name)
    }

    fn list(&self, name: &str) -> Option<Vec<String>> {
        Lookup::list(self, name)
    }
}

/// The same row, seen by the compute layer.
struct StreamFields<'a, 'b> {
    engine: &'a StreamEngine<'b>,
    row: i32,
}

/// One row of a pack body's own columns, for the text they assemble into.
///
/// A body's names are private to it, so they are resolved against the body's map
/// rather than the run's. A column that reads a sibling finds it through
/// [`Scope::Body`], which stands while the text is put together.
struct BodyLookup<'a, 'b> {
    engine: &'a StreamEngine<'b>,
    columns: &'a BTreeMap<String, Column>,
    row: i32,
}

impl BodyLookup<'_, '_> {
    fn value(&self, name: &str) -> Option<String> {
        let column = self.columns.get(name)?;
        self.engine.made(self.engine.value_of(column, self.row))
    }
}

impl interpolate::Lookup for BodyLookup<'_, '_> {
    fn has(&self, name: &str) -> bool {
        self.columns.contains_key(name)
    }

    fn value(&self, name: &str) -> String {
        BodyLookup::value(self, name).unwrap_or_default()
    }
}

impl compute::Fields for StreamFields<'_, '_> {
    fn get(&self, name: &str) -> Option<String> {
        // An empty cell is empty text; `None` means there is no such column.
        self.engine.has_column(name).then(|| {
            self.engine
                .made(self.engine.value_at(name, self.row))
                .unwrap_or_default()
        })
    }
}

// ── small helpers ────────────────────────────────────────────────────────────

fn bool_text(value: bool) -> String {
    if value { "true" } else { "false" }.to_string()
}

fn trim_to_none(value: Option<&str>) -> Option<&str> {
    let trimmed = value?.trimmed();
    (!trimmed.is_empty()).then_some(trimmed)
}

/// The step of a walked date axis that row `r` of the column takes. An OPEN axis has no size and
/// never wraps: row r is simply the r-th step.
fn walked_step(axis: &date::gen::Axis, r: i32, cycle: bool) -> EngineResult<i64> {
    Ok(match axis.size {
        None => i64::from(r),
        Some(size) => memory::sequential_index(size as usize, r as usize, cycle)? as i64,
    })
}

/// The part of a `<case>` that makes the whole of its value, when there is one. A `<data>` with no
/// text adds nothing to it.
fn whole_part(parts: &[Column]) -> Option<&Column> {
    let mut own = parts
        .iter()
        .filter(|part| !matches!(part, Column::Text(text) if text.is_empty()));
    match (own.next(), own.next()) {
        (Some(part), None) => Some(part),
        _ => None,
    }
}

/// A candidate member's fields first, then the row's columns — for a filter the
/// streaming engine evaluates per candidate.
///
/// A qualified `Pool.field` always means the member's field. A name that is both
/// a field and a column is refused by the validator, so this never has to guess.
struct StreamMemberScope<'a> {
    engine: &'a StreamEngine<'a>,
    table: &'a PoolTable,
    member: usize,
    row: i32,
    /// The ROW columns the filter actually read, and what they held — see
    /// [`pool::row_values_detail`]. Handed in from the caller so the values
    /// survive the per-candidate scope.
    read: &'a std::cell::RefCell<std::collections::BTreeMap<String, String>>,
}

impl StreamMemberScope<'_> {
    /// The member's field `name` stands for, qualified or not.
    fn field_name<'n>(&self, name: &'n str) -> Option<&'n str> {
        let field = name
            .strip_prefix(self.table.name.as_str())
            .and_then(|rest| rest.strip_prefix('.'))
            .unwrap_or(name);
        self.table.columns.contains_key(field).then_some(field)
    }

    fn field(&self, name: &str) -> Option<String> {
        let column = self.table.columns.get(self.field_name(name)?)?;
        Some(column.get(self.member).cloned().unwrap_or_default())
    }
}

impl evaluate::Scope for StreamMemberScope<'_> {
    fn has(&self, name: &str) -> bool {
        self.field(name).is_some() || self.engine.columns.contains_key(name)
    }

    fn value(&self, name: &str) -> String {
        if let Some(found) = self.field(name) {
            return found;
        }
        let value = self
            .engine
            .made(self.engine.value_at(name, self.row))
            .unwrap_or_default();
        if self.engine.columns.contains_key(name) {
            self.read
                .borrow_mut()
                .insert(name.to_string(), value.clone());
        }
        value
    }

    /// The same places, asked for the elements. The row's column is read as text too, so that the
    /// refusal for "nobody matched" can say what it held.
    fn list(&self, name: &str) -> Option<Vec<String>> {
        if let Some(field) = self.field_name(name) {
            return self.table.items(field, self.member);
        }
        let items = self.engine.made(self.engine.elements_at(name, self.row))?;
        self.value(name);
        Some(items)
    }
}
