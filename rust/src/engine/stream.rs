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

use std::cell::RefCell;
use std::collections::{BTreeMap, HashMap};
use std::sync::Arc;

use super::memory::{self, Env};
use super::per_row;
use super::row_pool;
use super::{branch_derived, if_branch_key};
use super::{invalid, unsupported, EngineError, EngineResult, RowSource};
use crate::compute;
use crate::date;
use crate::distribution::deck::{self, Deck};
use crate::engine::exact_uniq;
use crate::expr::evaluate;
use crate::expr::match_key::match_key;
use crate::format::interpolate::{self, Lookup};
use crate::format::{mask, transforms};
use crate::generators::{date_offset, file, formula, imperfections, number, quantile, repeat};
use crate::model::{
    Branch, Case, CasePart, Config, Field, Gen, Item, Line, Mix, RowPoolSpec, SequenceSpec, Source,
    Switch,
};
use crate::numbers;
use crate::packs::DataPacks;
use crate::parser::ast::Element;
use crate::pattern::PatternGen;
use crate::prng::{self, seekable};
use crate::sequence::pool::{self, PoolTable};
use crate::stats::timeseries;

/// How many redraws `<distinct>` gets before it gives up.
///
/// A fuse, not a tuning knob. Without one, three fields over a pool of two
/// values would loop for as long as the run lasts and look like a hang rather
/// than the impossible request it is.
const DISTINCT_FUSE: usize = 64;

/// What an env-level `<uniq>` hands a row that is not in the group: a control character no
/// generated value can hold, so the row's tuple and block are its own.
const PRIVATE: char = '\u{0}';

// ── the pieces a column is made of ───────────────────────────────────────────

/// The rows a sequence covers, and where each row's POPULATION index comes from.
///
/// A child of `parent="Gender.Male"` exists only on the male rows, and its own draws are numbered
/// by each row's rank in the parent's deck — the number the in-memory engine hands the same cell,
/// and one that does not move when the run grows. There is deliberately no size here: a deck has
/// no use for the number of rows it will be asked about, and a layout that read it would move
/// every row the moment the run grew.
#[derive(Clone, Debug)]
struct Domain {
    of: DomainOf,
    /// Set when the column takes part in a uniq: its layouts are dealt whole-run
    /// ([`deck::deck_for_whole_run`]) over this many rows, and the population indices are exactly
    /// `0 … whole_run − 1`. The one place a size is a layout input.
    whole_run: Option<u64>,
}

#[derive(Clone, Debug)]
enum DomainOf {
    /// Every row of the run.
    All,
    /// A child of `parent="Gender.Male"`, or a `<switch>` branch keyed `Male`: the parent
    /// sequence and the value it filters on. A row's index is its rank in the parent's deck.
    Child(String, String),
    /// The rows one case of a `<mix>` was dealt: a row's index is its rank among them.
    ///
    /// A case gets a domain of its own so a generator inside it is numbered within the rows that
    /// chose that case. Without it, two cases drawing from the same pack would take the same
    /// values in the same order.
    MixCase {
        outer: Box<Domain>,
        deck: Deck,
        case: usize,
    },
    /// The same rows as `inner`, renumbered `0 … size − 1` so a whole-run deck can be dealt over
    /// them.
    Dense {
        inner: Box<Domain>,
        dense: std::rc::Rc<DenseRanks>,
    },
}

impl Domain {
    /// The whole run, every row its own population index.
    fn all() -> Self {
        Self {
            of: DomainOf::All,
            whole_run: None,
        }
    }

    /// The whole run of `count` rows, dealt whole-run when `whole_run` is set.
    fn full(count: i32, whole_run: bool) -> Self {
        Self {
            of: DomainOf::All,
            whole_run: whole_run.then_some(count.max(0) as u64),
        }
    }

    /// Is this the whole run, dealt in windows — the domain a windowed parent can number its
    /// values' rows densely over?
    fn is_full(&self) -> bool {
        matches!(self.of, DomainOf::All) && self.whole_run.is_none()
    }
}

/// A value's rows numbered `0 … size − 1`, from the ranks the parent deals them.
///
/// A parent dealt whole-run ranks them so already. A windowed one deals every full window all
/// `q_v` of its ranks, so a rank there keeps its number; the last, partial window holds whichever
/// of its ranks its rows were dealt, and those are numbered after the full windows in rank order —
/// the order the in-memory engine numbers the same rows in.
#[derive(Debug)]
struct DenseRanks {
    size: u64,
    /// Ranks below this keep their number.
    base: u64,
    /// The ranks of the last, partial window, ascending.
    tail: Vec<u64>,
}

impl DenseRanks {
    fn identity(size: u64) -> Self {
        Self {
            size,
            base: size,
            tail: Vec::new(),
        }
    }

    /// The rows of a windowed column over `[0, n)` that hold value `v`, numbered densely.
    fn windowed(dealt: &Deck, v: usize, n: u64) -> Self {
        let window = dealt.window();
        let full = n / window;
        let base = full * dealt.quota(v);
        let mut tail: Vec<u64> = (full * window..n)
            .map(|idx| dealt.rank_at(idx))
            .filter(|card| card.v == v)
            .map(|card| card.r)
            .collect();
        tail.sort_unstable();
        Self {
            size: base + tail.len() as u64,
            base,
            tail,
        }
    }

    fn at(&self, r: u64) -> u64 {
        if r < self.base {
            return r;
        }
        self.base + self.tail.partition_point(|&t| t < r) as u64
    }
}

/// A subset's rows renumbered `0 … size − 1` and dealt whole-run over them.
fn dense_domain(inner: Domain, dense: std::rc::Rc<DenseRanks>) -> Domain {
    let size = dense.size;
    Domain {
        of: DomainOf::Dense {
            inner: Box::new(inner),
            dense,
        },
        whole_run: Some(size),
    }
}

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

/// What a share-declaring pack body is planned from: its sequences, and the text they are
/// assembled into under `inject` (`None` for the default markers).
struct PackBodyPlan {
    sequences: Vec<SequenceSpec>,
    output: String,
    inject: Option<String>,
}

/// A LISTED column — a `text` list, a weighted or plain pack, a weighted or plain file — dealt
/// from a deck, resolved one row at a time.
///
/// Row `i` is dealt the card at its population index; nothing about the run's length enters it,
/// so the first N rows of a longer run are the rows of a run of N. It is also the one column that
/// is both a value and a parent: the rank a row holds in its value's sub-population is the
/// population index a `parent=` child, a `<switch>` branch and a `<mix>` case are numbered by.
#[derive(Clone, Debug)]
struct Quota {
    /// Needed by `distinct`, whose per-row draw comes off a `#dist` sub-stream of this id —
    /// the same one the in-memory engine uses, which is what makes the two agree.
    stream_id: String,
    values: Vec<String>,
    /// The deck's integer weights, which a `distinct` row also draws by, exactly as the
    /// in-memory engine does.
    weights: Arc<[u64]>,
    deck: Deck,
    domain: Domain,
    repeat: Option<repeat::Spec>,
    /// The lengths of a repeating column, dealt in windows of their own.
    deal: Option<repeat::Deal>,
    modifier: Option<Modifier>,
    /// Set when the column is over every row of a run this long and dealt in windows, which is
    /// what lets it number a value's rows densely for a uniq member under it.
    run_count: Option<u64>,
    /// Each value's rows numbered densely, worked out once on first use.
    dense: RefCell<HashMap<usize, std::rc::Rc<DenseRanks>>>,
}

impl Quota {
    /// The rows dealt `value`, numbered densely, or `None` when they cannot be numbered a row
    /// at a time — the in-memory engine then runs the config.
    fn dense_of(&self, value: &str) -> Option<std::rc::Rc<DenseRanks>> {
        let at = self.values.iter().position(|v| v == value)?;
        // A value listed twice is two values' worth of ranks, which never number its rows
        // densely.
        if self.values.iter().rposition(|v| v == value) != Some(at) {
            return None;
        }
        if self.domain.whole_run.is_some() {
            return Some(std::rc::Rc::new(DenseRanks::identity(self.deck.quota(at))));
        }
        let n = self.run_count?;
        let mut cache = self.dense.borrow_mut();
        Some(
            cache
                .entry(at)
                .or_insert_with(|| std::rc::Rc::new(DenseRanks::windowed(&self.deck, at, n)))
                .clone(),
        )
    }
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
        strata: Deck,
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
        deck: Deck,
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
        deal: repeat::Deal,
        stream: String,
        /// `distinct="true"`: the row's values are drawn without replacement. A drawn
        /// generator has no pool to draw down, so this is bounded rejection sampling.
        distinct: bool,
        /// The flag column rather than the value column: a parallel LIST of
        /// booleans, because one boolean could not say which element spiked.
        flags: bool,
    },
    /// `row="key"` — one record of a CSV, the same one for every field on the key.
    LinkedFile {
        domain: Domain,
        source: Box<file::RowSource>,
        stream: String,
        modifier: Option<Modifier>,
    },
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
        tree: Box<Element>,
    },
    /// `<gen type="formula">` — arithmetic over this row's other columns.
    ///
    /// Lazy like `Compute`, and for the same reason: it reads siblings and draws nothing,
    /// so the row it belongs to is the only row it needs.
    Formula {
        expr: String,
        decimals: Option<usize>,
        /// `parent=` as a question about the row: the parent's name, and the value it must
        /// have produced (`None` for a bare `parent="Name"`, which asks for any value).
        parent: Option<(String, Option<String>)>,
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
        columns: BTreeMap<String, Column>,
        output: String,
        inject: Option<String>,
        /// The seed the nested engine BUILT these columns with. Carried because they are
        /// evaluated by the outer engine, which has a different one — see `body_seeds`.
        seed: std::rc::Rc<str>,
        /// The naming `<gen>`'s own `missing=`/`anomaly=`/`mask=`/`case=`, applied to the
        /// assembled value under the OUTER seed, as for any column this engine lays out.
        modifier: Option<Modifier>,
    },
    /// A literal piece of a `<case>` body.
    Text(String),
    /// A `<data>` inside a `<case>` that holds `${{…}}`: resolved per row against
    /// the row's own columns, the way the in-memory engine resolves it.
    CaseText(String),
    /// One column of an exact-uniq arrangement: its quota walk, plus whatever
    /// the collision repair moved.
    ExactUniq(Box<exact_uniq::Resolver>),
    /// A column an env-level `<uniq>` repaired: the column as it was drawn, plus
    /// the handful of rows the repair moved.
    ///
    /// A wrapper rather than a rebuild, because the members of an env-level
    /// group are ordinary sequences built by every other path in this engine —
    /// the repair changes a few hundred values, not how a column is made.
    EnvUniq {
        base: Box<Column>,
        overrides: std::rc::Rc<BTreeMap<i32, String>>,
    },
    /// A value the whole domain shares — an empty `<mix>`, and its flag.
    Constant {
        domain: Domain,
        text: String,
    },
    /// `<mix percent="80,20">` — several ways to build one value, in stated
    /// proportions.
    ///
    /// The same shape as a weighted text column: the cases are dealt from a deck
    /// and the card at the row's population index decides its case.
    Mix {
        domain: Domain,
        deck: Deck,
        cases: Vec<Vec<Column>>,
        /// Which cases declared themselves anomalous — this column is the flag
        /// rather than the value.
        anomaly: Option<Vec<bool>>,
    },
    /// `<gen if="…">` branches: the first arm whose condition holds produces the row.
    Conditional {
        arms: Vec<(Option<String>, Box<Column>)>,
        /// `parent=` as a question about the row, asked before any arm: a row outside the
        /// parent's rows takes none, the fallback included — as for `Formula`.
        parent: Option<(String, Option<String>)>,
    },
    /// A member of a `<distinct>` group, repaired against the others.
    Distinct {
        members: Vec<DistinctMember>,
        groups: Vec<Vec<usize>>,
        at: usize,
        /// The first half of the complaint, which differs between a compound's
        /// group and an env-level one.
        complaint: String,
    },
    Switch {
        on: String,
        entries: Vec<(Vec<String>, Vec<Column>)>,
        fallback: Option<Vec<Column>>,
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
    },
    /// `<gen type="date" of="…">` — a date measured from row `i` of another column and nothing
    /// else, so it is answered a row at a time like a formula.
    DateOffset(Box<Offset>),
    /// A whole column of templates whose address interpolates a field: each row resolves its
    /// own address and draws from the stream keyed by the row — the call the in-memory engine
    /// makes for the same row, so the bytes are the same.
    DynamicTemplate {
        domain: Domain,
        gen: Gen,
        name: String,
    },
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
    /// A whole column's `parent=`, as a question about the row — the in-memory engine's mask.
    parent: Option<(String, Option<String>)>,
    /// The rows a branch covers; every row for a whole column.
    domain: Domain,
    /// The last row measured and where it landed, so the text and the instant a later offset
    /// reads cost one measurement between them.
    last: RefCell<Option<(i32, Option<date::PlainDateTime>)>>,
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

/// One member of a `<distinct>` group: the column it would have had, and the
/// generator it redraws from when it collides.
#[derive(Clone, Debug)]
struct DistinctMember {
    name: String,
    base: Box<Column>,
    gen: Gen,
    /// The stream a redraw takes, with the attempt number appended.
    stream: String,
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
    body_seeds: std::cell::RefCell<Vec<std::rc::Rc<str>>>,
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
    /// The columns a child may filter on: a finite set of values with known
    /// quotas.
    parents: BTreeMap<String, Quota>,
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
    /// The `repeat=` columns, whose cell a list function reads as its elements.
    lists: row_pool::Lists,
    /// For a reference inside a config-level `<distinct>`, the whole group in
    /// declaration order — including itself.
    ///
    /// A record has no value of its own to compare, so the group keeps its
    /// promise by IDENTITY: no two of its references hand one row the same
    /// member. Replayed per row rather than materialised, because a pick is a
    /// pure function of the row and bounded memory is the whole point here.
    pool_groups: BTreeMap<String, std::rc::Rc<Vec<PoolRefParams>>>,
    /// The date columns some offset measures from, which answer their instants row by row —
    /// see [`StreamEngine::instant_at`].
    instant_sources: std::collections::BTreeSet<String>,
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
fn here<T>(feature: &str, name: &str) -> EngineResult<T> {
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
    let engine = StreamEngine::build_with(config, packs, now_millis, base_dir, false, on_progress)?;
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
    let engine = StreamEngine::build_with(config, packs, now_millis, base_dir, true, on_progress)?;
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
    /// A per-row pool field's members on every row, kept beside its joined text.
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
            if let Column::RowPoolField { pool, field } = column {
                let mut members = Vec::with_capacity(engine.count.max(0) as usize);
                for row in 0..engine.count {
                    let table = engine.row_pool_table(pool, row)?;
                    members.push(table.columns.get(field).cloned().unwrap_or_default());
                }
                items.insert(name.clone(), members);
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
        let mut engine = StreamEngine {
            env: Env::new(config, packs, now_millis, base_dir),
            on_progress,
            seed: std::rc::Rc::from(config.seed.as_str()),
            body_seeds: std::cell::RefCell::new(Vec::new()),
            last_read: std::cell::RefCell::new(HashMap::new()),
            input_rings: crate::generators::http_column::input_windows(config)
                .into_iter()
                .map(|(name, window)| (name, std::cell::RefCell::new(vec![(-1, None); window])))
                .collect(),
            count: config.count,
            columns: BTreeMap::new(),
            order: Vec::new(),
            parents: BTreeMap::new(),
            sequence_names: Vec::new(),
            exact_uniq,
            // Pools are computed before anything streams — small, and off a
            // derived seed, so bounded memory is untouched and no other column
            // moves.
            pool_groups: BTreeMap::new(),
            row_pools: BTreeMap::new(),
            lists: row_pool::Lists::of(config),
            pool_tables: super::memory::build_pool_tables(&Env::new(
                config, packs, now_millis, base_dir,
            ))?
            .into_iter()
            .map(|(k, v)| (k, std::rc::Rc::new(v)))
            .collect(),
            instant_sources: instant_sources(config),
            failure: RefCell::new(None),
        };
        engine.build_columns()?;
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
            &|name, row| engine.value_at(name, row as i32).ok().flatten(),
            &|name| engine.columns.contains_key(name),
            config.count.max(0) as usize,
        )?;
        engine.sequence_names = engine
            .order
            .iter()
            .filter(|n| !n.starts_with('_'))
            .cloned()
            .collect();
        Ok(engine)
    }

    fn put(&mut self, name: &str, column: Column) {
        if !self.columns.contains_key(name) {
            self.order.push(name.to_string());
        }
        self.columns.insert(name.to_string(), column);
    }

    fn build_columns(&mut self) -> EngineResult<()> {
        self.put("_count", Column::Count);
        self.put("_first", Column::First);
        self.put("_last", Column::Last);
        self.put("_total", Column::Total);

        let config = self.env.config;
        let by_name: BTreeMap<&str, &SequenceSpec> = config
            .sequences
            .iter()
            .map(|s| (s.name.as_str(), s))
            .collect();

        for spec in &config.sequences {
            // A per-row pool: its fields and its length, each built from the row's own table
            // when a row asks.
            if let Source::RowPool(row_pool_spec) = &spec.source {
                self.build_row_pool(row_pool_spec, config)?;
                continue;
            }
            // An http column's uniq is a check of its answers, not an arrangement.
            let http = matches!(&spec.source, crate::model::config::Source::Gen(g) if g.gen_type == "http");
            if spec.uniq && !http {
                self.build_uniq(spec)?;
                continue;
            }
            // A column that takes part in a `<uniq>` group is dealt whole-run over its rows, as
            // the in-memory engine deals it — see `Domain::whole_run`.
            let uniq_member = config
                .env_uniq_groups
                .iter()
                .any(|g| g.contains(&spec.name));
            // A reference to a <pool>. A reference under a parent needs the
            // parent's materialised column to know which rows exist at all, so
            // that one goes to the in-memory engine rather than being guessed at.
            if let Source::Gen(gen) = &spec.source {
                if gen.gen_type == "pool" {
                    if spec.parent.is_some() {
                        return here("a pool reference with parent=", &spec.name);
                    }
                    // A `<uniq>` over references keeps its promise by REARRANGING
                    // the picks, and an arrangement cannot be found a row at a
                    // time — it needs the whole column. `<distinct>` is settled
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
                    // that row — asked of the lazy registry, as the reference does, not a
                    // quota of a finite parent, which a bare parent= does not have.
                    let parent = trim_to_none(spec.parent.as_deref()).map(|p| match p.find('.') {
                        Some(dot) => (p[..dot].to_string(), Some(p[dot + 1..].to_string())),
                        None => (p.to_string(), None),
                    });
                    self.put(
                        &spec.name,
                        Column::Formula {
                            expr: formula::expression_of(&gen.attrs)?,
                            decimals: formula::decimals_of(&gen.attrs)?,
                            parent,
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
                    let parent = trim_to_none(spec.parent.as_deref()).map(|p| match p.find('.') {
                        Some(dot) => (p[..dot].to_string(), Some(p[dot + 1..].to_string())),
                        None => (p.to_string(), None),
                    });
                    self.put(
                        &spec.name,
                        Column::DateOffset(Box::new(Offset {
                            name: spec.name.clone(),
                            stream: spec.name.clone(),
                            gen: gen.clone(),
                            parent,
                            domain: Domain::all(),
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
                    self.put(
                        &spec.name,
                        Column::Compute {
                            name: spec.name.clone(),
                            tree: tree.clone(),
                        },
                    );
                }
                Source::Mix(mix) => {
                    // "#switch" is what the reference keys a top-level mix by —
                    // the construct was named that before it was named <mix>,
                    // and the stream id is part of the seed contract.
                    let domain = self.column_domain(spec, uniq_member)?;
                    let built = self.build_mix(&format!("{}#switch", spec.name), mix, domain)?;
                    self.put(&spec.name, built.column);
                    if let (Some(name), Some(flag)) = (built.flag_name, built.flag) {
                        self.put(&name, flag);
                    }
                }
                Source::Switch(sw) => {
                    let column = self.build_switch(&spec.name, sw, uniq_member)?;
                    self.put(&spec.name, column);
                }
                Source::Branches(branches, constants) => {
                    // Without the parent's domain — matching the reference: a row inside the
                    // parent keeps the value it has without one. `parent=` is asked of the row
                    // instead, before any branch, so a row outside takes none, as the in-memory
                    // engine's mask leaves it.
                    // A branch with no subset of its own draws over the whole run, so inside a
                    // uniq it is dealt whole-run over it.
                    let full = Domain::full(self.count, uniq_member);
                    let parent = trim_to_none(spec.parent.as_deref()).map(|p| match p.find('.') {
                        Some(dot) => (p[..dot].to_string(), Some(p[dot + 1..].to_string())),
                        None => (p.to_string(), None),
                    });
                    let mut built = Vec::with_capacity(branches.len());
                    let mut flags: Vec<(Option<String>, Option<Column>)> =
                        Vec::with_capacity(branches.len());
                    for (b, branch) in branches.iter().enumerate() {
                        let stream = format!("{}#if{b}", spec.name);
                        let domain =
                            self.if_branch_domain(spec, branches, b, &full, uniq_member)?;
                        let made = self.build_gen(&stream, &branch.gen, domain)?;
                        built.push((branch.if_expr.clone(), Box::new(made.column)));
                        flags.push((made.flag_name, made.flag));
                    }
                    self.put(
                        &spec.name,
                        Column::Conditional {
                            arms: built.clone(),
                            parent: parent.clone(),
                        },
                    );

                    // A branch carrying `anomaly_flag="NAME"` mints the companion
                    // ground-truth column. It is a conditional in its own right, over
                    // the SAME conditions: the row's flag comes from whichever branch
                    // produced the row's value. A branch that did not declare this
                    // name answers `false` — not empty — because the row IS covered
                    // and "no outlier" is the truth about it. Rows no branch matched
                    // fall out of Conditional as absent, masking the flag exactly
                    // like the value.
                    let mut named: Vec<String> = Vec::new();
                    for (flag_name, _) in &flags {
                        if let Some(n) = flag_name {
                            if !named.contains(n) {
                                named.push(n.clone());
                            }
                        }
                    }
                    for flag_name in named {
                        let arms = built
                            .iter()
                            .zip(flags.iter())
                            .map(|((cond, _), (owner, flag))| {
                                let column = match (owner.as_ref(), flag) {
                                    (Some(o), Some(f)) if *o == flag_name => f.clone(),
                                    _ => Column::Constant {
                                        domain: full.clone(),
                                        text: "false".to_string(),
                                    },
                                };
                                (cond.clone(), Box::new(column))
                            })
                            .collect();
                        self.put(
                            &flag_name,
                            Column::Conditional {
                                arms,
                                parent: parent.clone(),
                            },
                        );
                    }

                    // A constant field is the same on every row, whichever branch
                    // fired or none, exactly as the in-memory engine fills it — and,
                    // like the value, empty outside the parent's rows.
                    for constant in constants {
                        let text = Column::Constant {
                            domain: full.clone(),
                            text: constant.text.clone(),
                        };
                        let column = match &parent {
                            None => text,
                            Some(_) => Column::Conditional {
                                arms: vec![(None, Box::new(text))],
                                parent: parent.clone(),
                            },
                        };
                        self.put(&format!("{}.{}", spec.name, constant.name), column);
                    }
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
                    let mut field_parents: Vec<(String, Quota)> = Vec::new();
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
                    self.advertise_fields(spec, field_parents);
                    if memory::composes_own_value(items) {
                        // The witness is kept only when nothing unnamed draws;
                        // otherwise the unnamed parts already answer for the row.
                        let witness = (unnamed == 0).then_some(witness).flatten();
                        self.put(&spec.name, Column::Composed { parts, witness });
                    }
                }

                Source::Fields(fields) => {
                    let domain = self.column_domain(spec, uniq_member)?;
                    let mut field_parents: Vec<(String, Quota)> = Vec::new();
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
                    }
                    self.apply_distinct(spec, fields)?;
                    self.advertise_fields(spec, field_parents);
                }
                // A template whose address interpolates a field, as a whole column: each row
                // resolves its own address. Inside a `<case>` or a compound it is still refused
                // (see `build_gen`).
                Source::Gen(gen)
                    if gen.gen_type == "template" && gen.attr_or("value", "").contains("${{") =>
                {
                    let domain = self.column_domain(spec, uniq_member)?;
                    self.put(
                        &spec.name,
                        Column::DynamicTemplate {
                            domain,
                            gen: gen.clone(),
                            name: spec.name.clone(),
                        },
                    );
                }
                Source::Gen(gen) => {
                    let domain = self.column_domain(spec, uniq_member)?;
                    let built = self.build_gen(&spec.name, gen, domain)?;
                    self.put(&spec.name, built.column);
                    if let Some(parent) = built.parent {
                        self.parents.insert(spec.name.clone(), parent);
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

        // Env-level <uniq> comes last, for the same reason <distinct> comes
        // second-to-last: the constraint is about a tuple, so every member has
        // to exist before it can be looked at.
        for group in &config.env_uniq_groups {
            self.apply_env_uniq(group, &by_name)?;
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
        let access = std::rc::Rc::new(row_pool::Access::new(
            spec,
            config,
            tables,
            self.order.clone(),
        ));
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

    /// Row `row`'s elements of a list column — a per-row pool's field, or a `repeat=` column's
    /// cell split on its separator. `None` for anything that is not a list.
    ///
    /// A failure is recorded and raised by the caller that can report it, as a lookup's is.
    fn list_at(&self, name: &str, row: i32) -> Option<Vec<String>> {
        if let Some((pool, field)) = name.split_once('.') {
            if let Some(access) = self.row_pools.get(pool) {
                if access.fields.iter().any(|f| f == field) {
                    return Some(match self.row_pool_table(access, row) {
                        Ok(table) => table.columns.get(field).cloned().unwrap_or_default(),
                        Err(e) => {
                            self.remember(e);
                            Vec::new()
                        }
                    });
                }
            }
        }
        let separator = self.lists.separator(name)?;
        if !self.columns.contains_key(name) {
            return None;
        }
        let cell = match self.value_at(name, row) {
            Ok(value) => value.unwrap_or_default(),
            Err(e) => {
                self.remember(e);
                String::new()
            }
        };
        Some(row_pool::split_cell(&cell, separator))
    }

    /// The domain a top-level column is built over: dealt whole-run inside a uniq.
    fn column_domain(&self, spec: &SequenceSpec, uniq_member: bool) -> EngineResult<Domain> {
        if uniq_member {
            self.whole_run_domain_of(spec)
        } else {
            self.domain_of(spec)
        }
    }

    fn domain_of(&self, spec: &SequenceSpec) -> EngineResult<Domain> {
        let Some(reference) = trim_to_none(spec.parent.as_deref()) else {
            return Ok(Domain::all());
        };

        let Some(dot) = reference.find('.') else {
            return here(
                &format!("bare parent=\"{reference}\" (use parent=\"Name.Value\")"),
                &spec.name,
            );
        };
        let (parent_name, parent_value) = (&reference[..dot], &reference[dot + 1..]);

        let Some(parent) = self.parents.get(parent_name) else {
            return here(
                &format!(
                    "parent \"{parent_name}\" (the parent must be a finite-value <sequence> \
                     declared earlier)"
                ),
                &spec.name,
            );
        };
        if !parent.values.iter().any(|v| v == parent_value) {
            return invalid(&format!(
                "sequence \"{}\" filters on parent value \"{reference}\", which the parent never \
                 produces.",
                spec.name
            ));
        }
        Ok(Domain {
            of: DomainOf::Child(parent_name.to_string(), parent_value.to_string()),
            whole_run: None,
        })
    }

    /// The domain of a column that takes part in a uniq: the same rows, dealt whole-run.
    ///
    /// Over the whole run that is every row; under `parent="P.v"` it is the rows dealt `v`,
    /// numbered densely by the parent. A parent that cannot number them a row at a time is
    /// refused rather than dealt from a deck of the wrong size, and the in-memory engine runs
    /// the config.
    fn whole_run_domain_of(&self, spec: &SequenceSpec) -> EngineResult<Domain> {
        let Some(reference) = trim_to_none(spec.parent.as_deref()) else {
            return Ok(Domain::full(self.count, true));
        };
        let domain = self.domain_of(spec)?;
        let DomainOf::Child(parent_name, parent_value) = &domain.of else {
            unreachable!("a parent= domain is a child domain");
        };
        match self
            .parents
            .get(parent_name)
            .and_then(|p| p.dense_of(parent_value))
        {
            Some(dense) => Ok(dense_domain(domain, dense)),
            None => here(
                &format!(
                    "a uniq member under parent=\"{reference}\", whose rows cannot be numbered a \
                     row at a time"
                ),
                &spec.name,
            ),
        }
    }

    /// Where a row sits among the rows its sequence covers, or `None` when the
    /// sequence does not apply to it.
    fn pop_index_at(&self, domain: &Domain, row: i32) -> EngineResult<Option<i32>> {
        match &domain.of {
            DomainOf::All => Ok(Some(row)),
            DomainOf::Child(name, value) => {
                let parent = self.parents.get(name).expect("checked when built");
                self.child_rank_at(parent, value, row)
            }
            DomainOf::MixCase { outer, deck, case } => {
                let Some(r) = self.pop_index_at(outer, row)? else {
                    return Ok(None);
                };
                let dealt = deck.rank_at(r as u64);
                Ok((dealt.v == *case).then_some(dealt.r as i32))
            }
            DomainOf::Dense { inner, dense } => Ok(self
                .pop_index_at(inner, row)?
                .map(|r| dense.at(r as u64) as i32)),
        }
    }

    /// Row `row`'s rank within `value`'s sub-population of `parent` — its rank in the parent's
    /// deck — or `None` when the row is not in it.
    fn child_rank_at(&self, parent: &Quota, value: &str, row: i32) -> EngineResult<Option<i32>> {
        let Some(r) = self.pop_index_at(&parent.domain, row)? else {
            return Ok(None);
        };
        let dealt = parent.deck.rank_at(r as u64);
        Ok((parent.values[dealt.v] == value).then_some(dealt.r as i32))
    }

    /// Advertise a compound's fields as parents under their dotted names (`P.g`), so a
    /// `<switch on="P.g">` or an `if="P.g == 'M'"` branch is numbered by the field's deck — the
    /// same ranks the in-memory engine keeps for the field. A compound with `<distinct>` or
    /// `uniq="true"` rearranges its fields after the draw, so the deck no longer says which row
    /// holds which value, and none of its fields is advertised. The in-memory engine forgets the
    /// same decks (`per_row::forget_field_layouts`).
    fn advertise_fields(&mut self, spec: &SequenceSpec, fields: Vec<(String, Quota)>) {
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
struct Built {
    column: Column,
    parent: Option<Quota>,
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

    fn build_gen(&self, stream_id: &str, gen: &Gen, domain: Domain) -> EngineResult<Built> {
        let attrs = &gen.attrs;
        let gen_type = gen.gen_type.as_str();

        if gen_type == "advanced_regex"
            && crate::generators::advanced_regex::has_weighted_choice(gen.attr_or("value", ""))
        {
            // Its shares are exact over a whole column; a per-row draw would send
            // every row to the largest branch and look plausible doing it.
            return here("advanced_regex weighted choice \"(?%{…})\"", stream_id);
        }
        if gen_type == "template" && gen.attr_or("value", "").contains("${{") {
            return unsupported(&format!(
                "template value \"{}\" interpolates a field; the in-memory engine resolves it per row",
                gen.attr_or("value", "")
            ));
        }
        // A date offset inside a `<case>` or an `if=` branch reads only its own row, as the
        // whole-column form does: the same measurement, its step drawn from the branch's stream
        // keyed by the row — the draw the in-memory engine's branch makes.
        if date_offset::is_offset(gen_type, attrs) {
            return Ok(Built::plain(Column::DateOffset(Box::new(Offset {
                name: stream_id.split('#').next().unwrap_or("").to_string(),
                stream: stream_id.to_string(),
                gen: gen.clone(),
                parent: None,
                domain,
                last: RefCell::new(None),
            }))));
        }
        // A formula in a branch reads only its own row: the same lazy column a whole-column
        // formula is, asked only for the rows the branch holds.
        if gen_type == "formula" {
            return Ok(Built::plain(Column::Formula {
                expr: formula::expression_of(attrs)?,
                decimals: formula::decimals_of(attrs)?,
                parent: None,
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
                && self
                    .env
                    .packs
                    .needs_whole_column(address, self.locale_of(attrs))
            {
                // …unless this engine can plan the body over the column itself,
                // which it now can: the body's own sequences are built over the
                // run and dealt from decks, and each cell reads the body at its
                // population index, exactly as a top-level `percent=` sequence is.
                //
                // With `repeat=` the body is not planned over the column at all: each
                // element is built alone off the row's own `#e{k}` stream below, as on any
                // other generator pack. Planned here, the attribute was dropped without a
                // word — one value a row, where the in-memory engine printed the list.
                match self.pack_body_plan(gen) {
                    Some(plan) if repeat.is_none() => {
                        return self.whole_column_pack_body(plan, gen, stream_id, domain, modifier);
                    }
                    Some(_) => {}
                    None => {
                        return unsupported(&format!(
                            "a pack generator (\"{stream_id}\") whose value is apportioned across \
                             the whole column — by its own percent=, or by the weighted list its \
                             body draws from — cannot be resolved one row at a time: every row \
                             would take the largest share; the in-memory engine handles it (run \
                             without a forced streaming engine)"
                        ));
                    }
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
        // plans that for the whole column; here the index is re-derived from a
        // stream keyed by the LINK, so the fields agree without one.
        if gen_type == "file" && quantile::is_quantile(attrs) && quantile::is_exact_sample(attrs) {
            let values = file::load(attrs, self.env.base_dir, self.env.packs.data_roots())?;
            let src = attrs.get("src").map(|s| s.trim()).unwrap_or_default();
            let source = quantile::source(&values, src)?;
            let decimals = quantile::decimals_for(attrs, &source);
            // The row's stratum is dealt from the column's deck at its population index.
            let source = std::rc::Rc::new(source);
            let strata = quantile::exact_strata(&self.seed, stream_id)?;
            let sweep = |modifier: Option<Modifier>| Column::QuantileSweep {
                domain: domain.clone(),
                source: source.clone(),
                decimals,
                strata: strata.clone(),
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
                    stream: format!("filerowlink|{row_key}"),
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
            // Over every row of the run and dealt in windows, the column can number a value's
            // rows densely for a uniq member under it.
            let run_count = domain.is_full().then_some(self.count.max(0) as u64);
            return self.quota_column(
                stream_id, gen, values, weights, domain, repeat, modifier, run_count,
            );
        }

        // `length="2,10-12" percent="85,15"`: the LENGTH GROUP is dealt from a deck on
        // `#lenpct` at the row's population index; the digits still come from the row's own
        // seekable draw, through the per-row builder handed a spec pinned to that one group —
        // bare, so the modifiers below are applied once. The in-memory engine deals it the same
        // way.
        //
        // With `repeat=` each element is drawn on its own stream below, as for any number. Taken
        // here, the attribute rode into the one-row build of the digits, and every element of a
        // row came out of the one length group the row was dealt.
        let length_choices = repeat
            .is_none()
            .then(|| number::weighted_length_choices(attrs))
            .flatten();
        if let Some(choices) = length_choices {
            let weights =
                deck::percent_weights(attrs.get("percent").map(String::as_str), choices.len())?;
            let lengths_id = format!("{stream_id}#lenpct");
            let dealt = match domain.whole_run {
                Some(n) => deck::deck_for_whole_run(n as usize, &weights, &self.seed, &lengths_id)?,
                None => deck::deck_with(&weights, deck::permute_key(&self.seed, &lengths_id))?,
            };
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
            let deal = repeat::deal(&spec, &self.seed, stream_id)?;
            let column = Column::Repeated {
                domain: domain.clone(),
                gen: Gen::new(gen_type, repeat::without(attrs)),
                separator: spec.separator.clone(),
                accumulate: spec.accumulate.clone(),
                deal: deal.clone(),
                stream: stream_id.to_string(),
                distinct: spec.distinct,
                flags: false,
            };
            let flag_name = trim_to_none(attrs.get("anomaly_flag").map(String::as_str))
                .filter(|_| imperfections::parse_anomaly(attrs).ok().flatten().is_some())
                .map(str::to_string);
            let flag = flag_name.as_ref().map(|_| Column::Repeated {
                domain,
                gen: Gen::new(gen_type, repeat::without(attrs)),
                separator: spec.separator,
                accumulate: None,
                deal,
                stream: stream_id.to_string(),
                distinct: spec.distinct,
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

    fn build_mix(&self, stream_id: &str, mix: &Mix, domain: Domain) -> EngineResult<Built> {
        let flag_name = trim_to_none(mix.flag.as_deref()).map(str::to_string);

        if mix.cases.is_empty() {
            let flag = flag_name.as_ref().map(|_| Column::Constant {
                domain: domain.clone(),
                text: "false".to_string(),
            });
            return Ok(Built {
                column: Column::Constant {
                    domain,
                    text: String::new(),
                },
                parent: None,
                flag_name,
                flag,
            });
        }

        let weights = deck::percent_weights(mix.percent.as_deref(), mix.cases.len())?;
        // Inside a uniq the cases are dealt whole-run, and each case's rows are then numbered
        // 0 … q_c − 1 — the whole-run domain its own body deals over.
        let dealt = match domain.whole_run {
            Some(n) => deck::deck_for_whole_run(n as usize, &weights, &self.seed, stream_id)?,
            None => deck::deck_with(&weights, deck::permute_key(&self.seed, stream_id))?,
        };

        let mut cases = Vec::with_capacity(mix.cases.len());
        for (c, case) in mix.cases.iter().enumerate() {
            let case_domain = Domain {
                of: DomainOf::MixCase {
                    outer: Box::new(domain.clone()),
                    deck: dealt.clone(),
                    case: c,
                },
                whole_run: domain.whole_run.map(|_| dealt.quota(c)),
            };
            cases.push(self.case_parts(case, &format!("{stream_id}#c{c}"), case_domain)?);
        }

        // The label reads the SAME deal the value does, so the two cannot disagree on any row —
        // that is the point of a ground-truth column.
        let flag = flag_name.as_ref().map(|_| Column::Mix {
            domain: domain.clone(),
            deck: dealt.clone(),
            cases: Vec::new(),
            anomaly: Some(mix.cases.iter().map(|c| c.anomaly).collect()),
        });
        Ok(Built {
            column: Column::Mix {
                domain,
                deck: dealt,
                cases,
                anomaly: None,
            },
            parent: None,
            flag_name,
            flag,
        })
    }

    /// A case body assembled from its pieces: literal text, a generator, or a
    /// nested mix.
    fn case_parts(
        &self,
        case: &Case,
        stream_id: &str,
        domain: Domain,
    ) -> EngineResult<Vec<Column>> {
        let mut parts = Vec::with_capacity(case.parts.len());
        for (p, part) in case.parts.iter().enumerate() {
            let stream = format!("{stream_id}#p{p}");
            parts.push(match part {
                // `${{Name}}` in a case body reads the row the case is on. A plain
                // literal keeps the cheaper variant.
                CasePart::Text(text) => {
                    if interpolate::has_reference(text, self.env.config.inject.as_deref()) {
                        Column::CaseText(text.clone())
                    } else {
                        Column::Text(text.clone())
                    }
                }
                CasePart::Gen(gen) => self.build_gen(&stream, gen, domain.clone())?.column,
                // A nested mix contributes its value only; `flag=` is a
                // top-level idea.
                CasePart::Mix(mix) => self.build_mix(&stream, mix, domain.clone())?.column,
                CasePart::Switch(sw) => self.nested_switch(&stream, sw, domain.clone())?,
            });
        }
        Ok(parts)
    }

    /// A `<switch>` written inside a `<case>` — the nested form.
    ///
    /// Every branch resolves over the SAME domain as the case it sits in. A branch's own rows
    /// are an intersection of two partitions — the enclosing branch's and the inner subject's —
    /// and there is no O(1) rank inside an intersection, which is what an exact share would
    /// need. So a nested branch that declares one is refused here and the router sends the
    /// config to the in-memory engine. A branch that declares none needs no rank: the row
    /// decides which branch answers, and both engines read the same row.
    fn nested_switch(&self, stream_id: &str, sw: &Switch, domain: Domain) -> EngineResult<Column> {
        let mut entries = Vec::with_capacity(sw.entries.len());
        for (e, entry) in sw.entries.iter().enumerate() {
            if Self::carries_percent(Some(&entry.value)) {
                return here(
                    &format!(
                        "a percentage inside <case is=\"{}\"> of a nested <switch on=\"{}\">",
                        entry.keys.join("|"),
                        sw.on
                    ),
                    stream_id,
                );
            }
            entries.push((
                entry.keys.clone(),
                self.case_parts(&entry.value, &format!("{stream_id}#sw{e}"), domain.clone())?,
            ));
        }
        if Self::carries_percent(sw.fallback.as_ref()) {
            return here(
                &format!(
                    "a percentage inside <default> of a nested <switch on=\"{}\">",
                    sw.on
                ),
                stream_id,
            );
        }
        let fallback = match &sw.fallback {
            Some(case) => Some(self.case_parts(case, &format!("{stream_id}#swdef"), domain)?),
            None => None,
        };
        Ok(Column::Switch {
            on: sw.on.clone(),
            entries,
            fallback,
        })
    }

    /// The rows that chose one branch, numbered within themselves.
    ///
    /// Every branch used to get the whole run, which made a `<mix percent="20,80">`
    /// inside `<case is="Male">` apportion its 20% over ALL the rows; the ones
    /// that landed on female rows were then discarded. The subset was never out
    /// of reach — a branch of `<switch on="Gender">` keyed `Male` wants exactly
    /// the domain `parent="Gender.Male"` already gets.
    ///
    /// One key only. A multi-key entry (`US|CA|MX`) is the union of subsets, and
    /// ranks across a union do not compose from the per-value ranks — the
    /// interleaving is what decides them. Refused rather than approximated.
    fn branch_domain(
        &self,
        name: &str,
        on: &str,
        keys: &[String],
        whole_run: bool,
    ) -> EngineResult<Option<Domain>> {
        if keys.len() != 1 {
            return Ok(None);
        }
        let Some(parent) = self.parents.get(on) else {
            return Ok(None);
        };
        if !parent.values.contains(&keys[0]) {
            return Ok(None);
        }
        let domain = Domain {
            of: DomainOf::Child(on.to_string(), keys[0].clone()),
            whole_run: None,
        };
        if !whole_run {
            return Ok(Some(domain));
        }
        // Inside a uniq the branch is dealt whole-run over its rows, numbered densely.
        match parent.dense_of(&keys[0]) {
            Some(dense) => Ok(Some(dense_domain(domain, dense))),
            None => here(
                &format!(
                    "a <uniq> member switched on \"{on}\", whose rows cannot be numbered a row at \
                     a time"
                ),
                name,
            ),
        }
    }

    /// The rows branch `k` of a conditional sequence draws over.
    ///
    /// A branch keyed on ONE value of a plain list takes that value's rows — the subset
    /// `parent="G.Male"` names — and draws over them, numbered by their rank in the subject's
    /// deck, as the in-memory engine numbers them. A share in any other branch needs the branch's
    /// rows counted in row order, which no engine can do a row at a time: refused, and the router
    /// sends it to memory. Every other branch draws over the whole run.
    fn if_branch_domain(
        &self,
        spec: &SequenceSpec,
        branches: &[Branch],
        k: usize,
        full: &Domain,
        whole_run: bool,
    ) -> EngineResult<Domain> {
        let branch = &branches[k];
        if branch_derived::is_row_local(&branch.gen) {
            return Ok(full.clone());
        }
        let key = if spec.parent.as_deref().is_some_and(|p| !p.is_empty()) {
            None
        } else {
            if_branch_key::if_branch_key(
                branches,
                k,
                |n| self.parents.get(n).map(|q| q.values.clone()),
                |n| self.columns.contains_key(n),
            )
        };
        if let Some(key) = key.filter(|key| self.parents.contains_key(&key.on)) {
            let domain = Domain {
                of: DomainOf::Child(key.on.clone(), key.key.clone()),
                whole_run: None,
            };
            if !whole_run {
                return Ok(domain);
            }
            // Inside a uniq the branch is dealt whole-run over its rows, numbered densely.
            return match self.parents.get(&key.on).and_then(|q| q.dense_of(&key.key)) {
                Some(dense) => Ok(dense_domain(domain, dense)),
                None => here(
                    &format!(
                        "a <uniq> member whose if= branch tests \"{}\", whose rows cannot be \
                         numbered a row at a time",
                        key.on
                    ),
                    &spec.name,
                ),
            };
        }
        if if_branch_key::gen_carries_percent(&branch.gen) {
            let which = match &branch.if_expr {
                None => "the branch with no if=".to_string(),
                Some(cond) => format!("the if= branch if=\"{cond}\""),
            };
            return here(&format!("a percentage inside {which}"), &spec.name);
        }
        Ok(full.clone())
    }

    /// Does this branch declare a share that the domain has to be right for?
    fn carries_percent(case: Option<&Case>) -> bool {
        case.is_some_and(|c| {
            c.parts.iter().any(|part| match part {
                CasePart::Mix(mix) => !mix.percent.as_deref().unwrap_or("").trim().is_empty(),
                CasePart::Gen(gen) => !gen.attr_or("percent", "").trim().is_empty(),
                // A nested switch declares no share of its own; each of ITS branches is
                // judged in `nested_switch`, where the refusal is raised.
                CasePart::Text(_) | CasePart::Switch(_) => false,
            })
        })
    }

    fn build_switch(&self, name: &str, sw: &Switch, whole_run: bool) -> EngineResult<Column> {
        let full = Domain::full(self.count, whole_run);
        let mut entries = Vec::with_capacity(sw.entries.len());
        for (e, entry) in sw.entries.iter().enumerate() {
            let domain = self.branch_domain(name, &sw.on, &entry.keys, whole_run)?;
            if domain.is_none() && Self::carries_percent(Some(&entry.value)) {
                // Cannot be resolved lazily over the right subset, and resolving it over the
                // wrong one is what this change exists to stop. Refuse, and the run falls back
                // to the in-memory engine, which can.
                return here(
                    &format!(
                        "a percentage inside <case is=\"{}\"> of <switch on=\"{}\">",
                        entry.keys.join("|"),
                        sw.on
                    ),
                    name,
                );
            }
            entries.push((
                entry.keys.clone(),
                self.case_parts(
                    &entry.value,
                    &format!("{name}#sw{e}"),
                    domain.unwrap_or_else(|| full.clone()),
                )?,
            ));
        }
        if Self::carries_percent(sw.fallback.as_ref()) {
            // <default> holds the rows no entry matched — a complement, which the quota table
            // does not enumerate. Same refusal, same fallback.
            return here(
                &format!("a percentage inside <default> of <switch on=\"{}\">", sw.on),
                name,
            );
        }
        let fallback = match &sw.fallback {
            Some(case) => Some(self.case_parts(case, &format!("{name}#swdef"), full)?),
            None => None,
        };
        Ok(Column::Switch {
            on: sw.on.clone(),
            entries,
            fallback,
        })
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
        let Source::Fields(fields) = &spec.source else {
            return here(
                "uniq on a simple sequence (a whole-column draw)",
                &spec.name,
            );
        };
        if fields.is_empty() {
            return here(
                "uniq on a simple sequence (a whole-column draw)",
                &spec.name,
            );
        }
        if trim_to_none(spec.parent.as_deref()).is_some() {
            return here("uniq combined with a parent", &spec.name);
        }

        self.build_exact_uniq(spec, fields)
    }

    /// The exact-engine version: each column built to its declared shares, then
    /// verified distinct.
    ///
    /// Where the streaming version trades exact percentages for uniqueness, this
    /// one keeps both — at the cost of a pass over the run to check, and a
    /// repair when the check finds collisions.
    fn build_exact_uniq(&mut self, spec: &SequenceSpec, fields: &[Field]) -> EngineResult<()> {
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

        // The run's own folder when there is one, so a temp file lands beside
        // the work rather than wherever the shell happens to point.
        let tmp = self
            .env
            .base_dir
            .map_or_else(std::env::temp_dir, std::path::PathBuf::from);
        let arranged = exact_uniq::arrange(
            &built,
            self.count,
            &self.seed,
            &format!("\"{}\"", spec.name),
            &tmp,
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
    /// through a sort to find them, which is bounded memory, then rearranges the
    /// few offenders in RAM. Its own refusal hands a pathologically tight config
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
        let members: Vec<String> = group
            .iter()
            .filter(|name| self.columns.contains_key(name.as_str()))
            .cloned()
            .collect();
        if members.len() < 2 {
            return Ok(());
        }
        let label = members.join(" \u{d7} ");

        // The columns a switch member is keyed by. Empty for an ordinary group,
        // and then every row may trade with every other, as it always could.
        let mut subjects: Vec<String> = Vec::new();
        for name in &members {
            let Some(spec) = by_name.get(name.as_str()) else {
                continue;
            };
            if let Source::Switch(switch) = &spec.source {
                if !subjects.contains(&switch.on) && self.columns.contains_key(&switch.on) {
                    subjects.push(switch.on.clone());
                }
            }
        }

        // A row where some member has no value — outside a `parent=` child's rows, or where no
        // branch fired — is not in the group at all, exactly as the in-memory engine leaves it
        // (it takes only the rows every member fills). Such a row is given a tuple of its own,
        // so it never repeats, and a block of its own, so it is never taken to donate a value:
        // without both, an empty child cell counted as a value and the repair moved a child's
        // value onto a row its parent never chose. Only a group with a member that can be empty
        // pays for it.
        //
        // The private tuple rides on one member that can be empty — never on a switch subject,
        // because a switch reads its subject back from the registry while the row is being
        // asked about, and the subject would then ask about the row again.
        let can_be_empty = |name: &str| -> bool {
            by_name.get(name).is_some_and(|spec| {
                spec.parent.is_some()
                    || matches!(spec.source, Source::Branches(..) | Source::Switch(_))
            })
        };
        let carrier: Option<String> = members
            .iter()
            .find(|name| can_be_empty(name) && !subjects.contains(name))
            .cloned();
        // The members that can be empty, as drawn — read before the repaired columns replace
        // them.
        let drawn: Vec<String> = members
            .iter()
            .filter(|name| can_be_empty(name))
            .cloned()
            .collect();

        // The run's own folder when there is one, so a temp file lands beside
        // the work rather than wherever the shell happens to point.
        let tmp = self
            .env
            .base_dir
            .map_or_else(std::env::temp_dir, std::path::PathBuf::from);

        // A column here can fail where a quota walk cannot — these are ordinary
        // sequences, and one of them may be a compute tree over a bad
        // expression. The repair asks for a string, so the first failure is put
        // aside and raised the moment it returns, rather than silently becoming
        // an empty value that changes which tuples collide.
        let failure: std::cell::RefCell<Option<EngineError>> = std::cell::RefCell::new(None);
        let repaired = {
            // Shared, not moved: a closure that took `self` would take the
            // engine's `&mut` with it and nothing after this block could touch
            // it. Both of these are plain references, which copy.
            let engine: &StreamEngine<'_> = self;
            let held = &failure;
            let keyed = &subjects;
            let drawn = &drawn;
            let carrier = carrier.as_deref();
            let outside = move |row: i32| -> bool {
                drawn
                    .iter()
                    .any(|name| engine.value_or_absent(name, row, held).is_none())
            };
            let sources: Vec<exact_uniq::Source<'_>> = members
                .iter()
                .map(|name| {
                    let carries = carrier == Some(name.as_str());
                    Box::new(move |row: i32| {
                        if carries && outside(row) {
                            format!("{PRIVATE}{row}")
                        } else {
                            engine.value_or_note(name, row, held)
                        }
                    }) as exact_uniq::Source<'_>
                })
                .collect();
            // Any injective key groups the same rows; the separator cannot appear in a value.
            let subject_of = move |row: i32| -> String {
                keyed
                    .iter()
                    .map(|name| engine.value_or_note(name, row, held))
                    .collect::<Vec<String>>()
                    .join(&exact_uniq::JOIN.to_string())
            };
            let block: Option<Box<dyn Fn(i32) -> String + '_>> = match (carrier, keyed.is_empty()) {
                (None, true) => None,
                (None, false) => Some(Box::new(subject_of)),
                (Some(_), _) => Some(Box::new(move |row: i32| {
                    if outside(row) {
                        PRIVATE.to_string()
                    } else {
                        subject_of(row)
                    }
                })),
            };
            exact_uniq::repair(
                &sources,
                self.count,
                &format!("\"{label}\""),
                &tmp,
                block.as_deref(),
                self.on_progress,
            )
        };
        if let Some(error) = failure.into_inner() {
            return Err(error);
        }
        let overrides = repaired?;
        if overrides.is_empty() {
            return Ok(());
        }

        for (j, name) in members.iter().enumerate() {
            let mut moved: BTreeMap<i32, String> = BTreeMap::new();
            for (row, values) in &overrides {
                // The carrier hands an outside row its own value back in place of the private
                // tuple — the only rows that hold one, since a unique tuple is never moved.
                if values[j].starts_with(PRIVATE) {
                    continue;
                }
                moved.insert(*row, values[j].clone());
            }
            let base = self.columns[name].clone();
            self.put(
                name,
                Column::EnvUniq {
                    base: Box::new(base),
                    overrides: std::rc::Rc::new(moved),
                },
            );
        }
        Ok(())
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
    /// Two independent draws from the same pool collide about as often as chance
    /// says they should, which reads as a bug in a record where a person cannot
    /// be their own manager. The repair is per row and needs nothing else: a
    /// colliding field redraws on a fresh stream until it differs, and every
    /// implementation redraws in the same order on the same streams.
    fn apply_distinct(&mut self, spec: &SequenceSpec, fields: &[Field]) -> EngineResult<()> {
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

        let members: Vec<DistinctMember> = names
            .iter()
            .map(|name| {
                let gen = fields
                    .iter()
                    .find(|f| f.name == *name)
                    .expect("filtered to present fields")
                    .gen
                    .clone();
                DistinctMember {
                    base: Box::new(self.columns[&format!("{}.{name}", spec.name)].clone()),
                    stream: format!("{}.{name}#d", spec.name),
                    name: name.clone(),
                    gen,
                }
            })
            .collect();
        let complaint = format!(
            "stream mode: <distinct> in sequence \"{}\": could not find a value for field",
            spec.name
        );
        self.put_distinct(&members, &groups, &names, &complaint, |n| {
            format!("{}.{n}", spec.name)
        });
        Ok(())
    }

    /// Env-level `<distinct>`: the named sequences differ from each other on
    /// every row.
    ///
    /// Layered over the columns already built rather than folded into them,
    /// because the constraint is between sequences that are otherwise
    /// independent.
    fn apply_env_distinct(
        &mut self,
        group: &[String],
        by_name: &BTreeMap<&str, &SequenceSpec>,
    ) -> EngineResult<()> {
        let mut names = Vec::new();
        let mut members = Vec::new();
        for name in group {
            let Some(member) = by_name.get(name.as_str()) else {
                continue;
            };
            if !self.columns.contains_key(name) {
                continue;
            }
            match &member.source {
                Source::Mix(_) => {
                    return here(&format!("<distinct> member \"{name}\" is a <mix>"), name)
                }
                Source::Switch(_) => {
                    return here(&format!("<distinct> member \"{name}\" is a <switch>"), name)
                }
                _ => {}
            }
            let Some(gen) = member.gen() else {
                return here(
                    &format!("<distinct> member \"{name}\" (must be a simple sequence)"),
                    name,
                );
            };
            members.push(DistinctMember {
                name: name.clone(),
                base: Box::new(self.columns[name].clone()),
                gen: gen.clone(),
                stream: format!("{name}#ed"),
            });
            names.push(name.clone());
        }
        if members.len() < 2 {
            return Ok(());
        }

        let groups = vec![names.clone()];
        let complaint =
            "stream mode: <distinct> across sequences: could not find a value for sequence"
                .to_string();
        self.put_distinct(&members, &groups, &names, &complaint, |n| n.to_string());
        Ok(())
    }

    fn put_distinct(
        &mut self,
        members: &[DistinctMember],
        groups: &[Vec<String>],
        names: &[String],
        complaint: &str,
        column_name: impl Fn(&str) -> String,
    ) {
        let indexed: Vec<Vec<usize>> = groups
            .iter()
            .map(|g| {
                g.iter()
                    .map(|n| names.iter().position(|m| m == n).expect("a member"))
                    .collect()
            })
            .collect();
        for (at, name) in names.iter().enumerate() {
            self.put(
                &column_name(name),
                Column::Distinct {
                    members: members.to_vec(),
                    groups: indexed.clone(),
                    at,
                    complaint: complaint.to_string(),
                },
            );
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
        values: Vec<String>,
        weights: Arc<[u64]>,
        domain: Domain,
        repeat: Option<repeat::Spec>,
        modifier: Option<Modifier>,
        run_count: Option<u64>,
    ) -> EngineResult<Built> {
        // A repeating column deals its slots in windows on either engine, uniq or not: its rows
        // read a variable number of slots each, which no whole-run deck of rows describes.
        let dealt = match domain.whole_run {
            Some(n) if repeat.is_none() => {
                deck::deck_for_whole_run(n as usize, &weights, &self.seed, stream_id)?
            }
            _ => deck::deck_with(&weights, deck::permute_key(&self.seed, stream_id))?,
        };
        let deal = match &repeat {
            Some(spec) => Some(repeat::deal(spec, &self.seed, stream_id)?),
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
            run_count: if repeat.is_none() { run_count } else { None },
            repeat,
            dense: RefCell::new(HashMap::new()),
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
            // A finite set of values dealt from a deck is exactly what a child can filter on.
            return Ok(Built {
                parent: Some(quota),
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
                return Ok(Some((weighted.values, Arc::from(weighted.weights))));
            }
            if gen.attr("row").map(str::trim).unwrap_or("").is_empty()
                && gen.attr("read").map(str::trim) != Some("quantile")
                && gen.attr("order") != Some("sequential")
            {
                return Ok(
                    file::load(attrs, self.env.base_dir, self.env.packs.data_roots())
                        .ok()
                        .map(|values| {
                            let weights = deck::equal_weights(values.len());
                            (values, weights)
                        }),
                );
            }
            return Ok(None);
        }
        if gen.gen_type == "text" {
            let values = memory::split_text(gen.attr_or("value", ""));
            let weights =
                deck::percent_weights(attrs.get("percent").map(String::as_str), values.len())?;
            return Ok(Some((values, weights)));
        }
        Ok(None)
    }

    fn locale_of<'b>(&'b self, attrs: &'b BTreeMap<String, String>) -> &'b str {
        match trim_to_none(attrs.get("local").map(String::as_str)) {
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
            &|name, at| self.value_at(name, at as i32).ok().flatten(),
            &|name| self.columns.contains_key(name),
            row,
        )
    }

    /// A per-row pool field's members on one row — the elements its cell joins with a comma.
    /// `None` for any other column.
    pub fn members(&self, name: &str, row: usize) -> EngineResult<Option<Vec<String>>> {
        let Some(Column::RowPoolField { pool, field }) = self.columns.get(name) else {
            return Ok(None);
        };
        let table = self.row_pool_table(pool, row as i32)?;
        Ok(Some(table.columns.get(field).cloned().unwrap_or_default()))
    }

    /// The parts a share-declaring pack body is planned from: its own sequences and the text
    /// they are assembled into, or `None` for the shapes still left to the in-memory engine.
    ///
    /// A body of one `<gen percent=…>` comes back as a one-sequence body named `value` whose
    /// only part is that gen — part 0, stream `value#p0` — so both shapes take one road from
    /// here, the road the in-memory engine builds the same body on. This shape used to come back
    /// as nothing, and a config naming this engine was refused where the reference streams it.
    ///
    /// A body carrying its own `<valid>` comes back as nothing: rejecting a row and redrawing it
    /// is a whole-column decision with no lazy form yet.
    fn pack_body_plan(&self, gen: &Gen) -> Option<PackBodyPlan> {
        let address = gen.attr_or("value", "");
        let entry = self
            .env
            .packs
            .load(address, self.locale_of(&gen.attrs))
            .ok()?;
        let source = entry.generator.as_deref()?;
        if !source.contains("<sequence") && !source.contains("<data") {
            let body = crate::parser::config_builder::parse_gen_tag(source).ok()?;
            return Some(PackBodyPlan {
                sequences: vec![SequenceSpec {
                    name: "value".to_string(),
                    parent: None,
                    source: Source::Items(vec![Item::Gen(body)]),
                    distinct_groups: Vec::new(),
                    uniq: false,
                }],
                // Written with the default markers, so it is read with them too — the
                // config's own `inject=` has nothing to say about a text no author wrote.
                output: "${{value}}".to_string(),
                inject: None,
            });
        }
        let body = crate::parser::config_builder::parse_pack_body(source).ok()?;
        if body.validate.is_some() {
            return None;
        }
        Some(PackBodyPlan {
            sequences: body.sequences,
            output: body.output,
            inject: self.env.config.inject.clone(),
        })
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
        plan: PackBodyPlan,
        gen: &Gen,
        stream_id: &str,
        domain: Domain,
        modifier: Option<Modifier>,
    ) -> EngineResult<Built> {
        let mut inner_config = self.env.config.clone();
        inner_config.seed = format!("{}|{stream_id}", self.seed);
        inner_config.sequences = plan.sequences;
        let inner = StreamEngine::build_with(
            &inner_config,
            self.env.packs,
            self.env.now_millis,
            self.env.base_dir,
            false,
            None,
        )?;
        let body = |modifier: Option<Modifier>| Column::PackBody {
            domain: domain.clone(),
            columns: inner.columns.clone(),
            output: plan.output.clone(),
            inject: plan.inject.clone(),
            seed: std::rc::Rc::from(inner_config.seed.as_str()),
            modifier,
        };
        self.keyed_built(body(modifier), body(None), gen, stream_id, &domain)
    }

    fn value_at(&self, name: &str, row: i32) -> EngineResult<Option<String>> {
        let Some(column) = self.columns.get(name) else {
            return Ok(None);
        };
        let outer = self.body_seeds.borrow().is_empty();
        let ring = if outer {
            self.input_rings.get(name)
        } else {
            None
        };
        if let Some(ring) = ring {
            let kept = ring.borrow();
            let (seen, value) = &kept[row as usize % kept.len()];
            if *seen == row {
                return Ok(value.clone());
            }
        }
        if outer {
            if let Some((seen, value)) = self.last_read.borrow().get(name) {
                if *seen == row {
                    return Ok(value.clone());
                }
            }
        }
        let value = self.value_of(column, row)?;
        if let Some(ring) = ring {
            let mut kept = ring.borrow_mut();
            let slot = row as usize % kept.len();
            kept[slot] = (row, value.clone());
        }
        if outer {
            let mut kept = self.last_read.borrow_mut();
            match kept.get_mut(name) {
                Some(slot) => *slot = (row, value.clone()),
                None => {
                    kept.insert(name.to_owned(), (row, value.clone()));
                }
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
                    if evaluate::as_condition(filter, &scope)? {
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
        let pool_name = gen.attr_or("value", "").trim().to_string();
        // A pool shared by a group of rows: one member of the row's group table, read lazily.
        if let Some(access) = self
            .row_pools
            .get(&pool_name)
            .filter(|a| a.is_group())
            .cloned()
        {
            let filter = gen.attr_or("filter", "").trim().to_string();
            let pick = std::rc::Rc::new(GroupPick::default());
            for field in access.fields.clone() {
                self.put(
                    &format!("{}.{}", spec.name, field),
                    Column::GroupPoolField {
                        pool: access.clone(),
                        reference: spec.name.clone(),
                        field,
                        filter: filter.clone(),
                        pick: pick.clone(),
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
        let filter = gen.attr_or("filter", "").trim().to_string();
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
            let pool_name = gen.attr_or("value", "").trim().to_string();
            let Some(table) = self.pool_tables.get(&pool_name).cloned() else {
                continue;
            };
            if table.count == 0 {
                continue;
            }
            let filter = gen.attr_or("filter", "").trim().to_string();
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
        match self.body_seeds.borrow().last() {
            Some(seed) => seed.clone(),
            None => self.seed.clone(),
        }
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
            } => {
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
            } => Ok(self
                .group_member(pool, reference, filter, pick, row)?
                .map(|(table, m)| {
                    table
                        .columns
                        .get(field)
                        .and_then(|c| c.get(m).cloned())
                        .unwrap_or_default()
                })),
            Column::Count => Ok(Some((row + 1).to_string())),
            Column::First => Ok(Some(bool_text(row == 0))),
            Column::Last => Ok(Some(bool_text(row == self.count - 1))),
            Column::Total => Ok(Some(self.count.to_string())),

            Column::QuantileSweep {
                domain,
                source,
                decimals,
                strata,
                stream,
                modifier,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                // At the row's population index, which for a filtered column is its rank in the
                // parent's deck — the index the in-memory engine reads the same cell at.
                let value = quantile::exact_at(
                    source,
                    *decimals,
                    strata,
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
                // An OPEN axis has no size and never wraps: row r is simply the
                // r-th step.
                let value = match axis.size {
                    None => axis.at(i64::from(r))?,
                    Some(size) => axis.at(memory::sequential_index(
                        size as usize,
                        r as usize,
                        *cycle,
                    )? as i64)?,
                };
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
                let Some(_) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let z = if spec.has_noise() {
                    // One row at a time and no state to keep between calls, so the
                    // window is read straight through: 64 draws when
                    // `noise_correlation` is set, one when it is not. The SUM is
                    // the in-memory engine's, term for term.
                    let seed = self.drawing_seed();
                    let purpose = format!("{stream}:ts");
                    let draw = |r: usize| {
                        let u = seekable::uniforms(&seed, &purpose, r as i32, 2);
                        timeseries::standard_normal(u[0], u[1])
                    };
                    let here = row.max(0) as usize;
                    timeseries::correlated_noise(spec, here, |k| {
                        if k > here {
                            0.0
                        } else {
                            draw(here - k)
                        }
                    })
                } else {
                    0.0
                };
                let value =
                    numbers::to_fixed(timeseries::value_at(spec, i64::from(row), z), spec.decimals);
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
                let Some(_) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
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
                modifier,
            } => {
                let Some(_) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let index =
                    seekable::next_int(&self.drawing_seed(), stream, row, source.rows.len() as i32);
                let value = file::cell_at(source, index.max(0) as usize);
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
                let group = choices[dealt.category_at(r as u64)];
                let pinned = Gen::new(gen.gen_type.clone(), number::pin_length(&gen.attrs, group));
                let value = self.one_value(&pinned, stream, row, None)?;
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
                flags,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let (keep, _) = deal.at(r as u64);
                let mut parts = Vec::new();
                // Under `distinct` the surviving value may have come off `#e{k}r3` rather
                // than the first attempt, so the FLAG has to be resolved on the same
                // sub-stream. Replaying the draw is what finds out which one won; asking
                // the first attempt would flag a value that was thrown away.
                let mut seen: Vec<String> = Vec::new();
                for k in 0..keep {
                    // A drawn generator has no pool to draw down, so `distinct` is
                    // rejection sampling on fresh sub-streams — the same ids the reference
                    // uses, so the two agree value for value.
                    let draw_at = |suffix: &str| -> EngineResult<String> {
                        self.one_value(gen, &format!("{stream}#e{k}{suffix}"), row, None)
                    };
                    let suffix = if *distinct {
                        let (value, suffix) =
                            repeat::redraw_until_fresh_at(&seen, &gen.gen_type, draw_at)?;
                        seen.push(value);
                        suffix
                    } else {
                        String::new()
                    };
                    if *flags {
                        let mut spiked = [false];
                        self.one_value(
                            gen,
                            &format!("{stream}#e{k}{suffix}"),
                            row,
                            Some(&mut spiked),
                        )?;
                        parts.push(bool_text(spiked[0]));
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

            Column::Plain {
                domain,
                gen,
                stream,
            } => {
                let Some(_) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                Ok(Some(self.one_value(gen, stream, row, None)?))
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
                if self.pop_index_at(domain, row)?.is_none() {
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
                        let eligible = memory::missing_row_eligible(
                            missing.when.as_deref(),
                            Some(memory::Neighbours {
                                siblings: self,
                                rows: &here,
                            }),
                            here[0],
                            &value,
                        )?;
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
                let mut spiked = [false];
                self.one_value(gen, stream, row, Some(&mut spiked))?;
                Ok(Some(bool_text(spiked[0])))
            }

            Column::Text(text) => Ok(Some(text.clone())),
            Column::CaseText(text) => Ok(Some(interpolate::apply(
                text,
                self.env.config.inject.as_deref(),
                &StreamLookup { engine: self, row },
            )?)),

            Column::Constant { domain, text } => {
                Ok(self.pop_index_at(domain, row)?.map(|_| text.clone()))
            }

            Column::Mix {
                domain,
                deck: dealt,
                cases,
                anomaly,
            } => {
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                let at = dealt.category_at(r as u64);
                match anomaly {
                    Some(flags) => Ok(Some(bool_text(flags[at]))),
                    None => self.join_parts(&cases[at], row).map(Some),
                }
            }

            Column::Conditional {
                parent: Some((name, wanted)),
                ..
            } if !self.parent_keeps(name, wanted.as_deref(), row) => Ok(None),
            Column::Conditional { arms, .. } => {
                for (condition, column) in arms {
                    let take = match condition {
                        None => true,
                        Some(expr) => self.condition(expr, row)?,
                    };
                    if take {
                        return self.value_of(column, row);
                    }
                }
                Ok(None)
            }

            Column::Switch {
                on,
                entries,
                fallback,
            } => {
                let key = self.value_at(on, row)?.unwrap_or_default();
                for (keys, parts) in entries {
                    if keys.contains(&key) {
                        return self.join_parts(parts, row).map(Some);
                    }
                }
                match fallback {
                    Some(parts) => self.join_parts(parts, row).map(Some),
                    None => Ok(None),
                }
            }

            Column::Distinct {
                members,
                groups,
                at,
                complaint,
            } => self
                .repair_distinct(members, groups, complaint, row)
                .map(|v| v[*at].clone()),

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

            Column::EnvUniq { base, overrides } => match overrides.get(&row) {
                Some(replaced) => Ok(Some(replaced.clone())),
                None => self.value_of(base, row),
            },

            Column::Compute { name, tree } => {
                let fields = StreamFields { engine: self, row };
                compute::evaluate_row(name, tree, row.max(0) as usize, &fields)
                    .map(Some)
                    .map_err(|e| EngineError::Invalid(e.message))
            }

            Column::PackBody {
                domain,
                columns,
                output,
                inject,
                seed,
                modifier,
            } => {
                // Read at the cell's POPULATION index — inside a subset its rank, the index the
                // in-memory engine reads the body at too — so the body's own built-ins
                // (`_count`, `_last`) describe the row's place in the whole run.
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(None);
                };
                // The body's own seed for as long as its columns are being read, then off again:
                // everything inside was keyed by it when the nested engine planned it, and the
                // draws it left until value time have to agree with that.
                self.body_seeds.borrow_mut().push(seed.clone());
                let lookup = BodyLookup {
                    engine: self,
                    columns,
                    row: r,
                };
                let result = interpolate::apply(output, inject.as_deref(), &lookup);
                self.body_seeds.borrow_mut().pop();
                // Only now, with the body's seed off again: the modifier belongs to the column
                // that NAMED the pack, and draws on that column's keyed streams.
                self.modify(modifier, row, Some(result?), 0)
            }

            Column::DateOffset(offset) => {
                let Some(landed) = self.offset_landed(offset, row)? else {
                    return Ok(None);
                };
                let attrs = &offset.gen.attrs;
                let fmt = attrs.get("format").map(|s| s.trim()).unwrap_or("");
                let fmt = if fmt.is_empty() { "L" } else { fmt };
                // Its own `local=` first, as on any other date.
                let print_in = attrs.get("local").map(String::as_str).or(self
                    .env
                    .config
                    .locale
                    .as_deref());
                Ok(Some(date::format::format(landed, Some(fmt), print_in)))
            }

            Column::DynamicTemplate { domain, gen, name } => {
                if self.pop_index_at(domain, row)?.is_none() {
                    return Ok(None);
                }
                let value = memory::dynamic_template_at(
                    gen,
                    name,
                    row.max(0) as usize,
                    &StreamLookup { engine: self, row },
                    &self.drawing_seed(),
                    &self.env,
                )?;
                self.raise_pending()?;
                Ok(Some(value))
            }

            Column::Formula {
                parent: Some((name, wanted)),
                ..
            } if !self.parent_keeps(name, wanted.as_deref(), row) => Ok(None),
            Column::Formula { expr, decimals, .. } => formula::value_at_row(
                expr,
                *decimals,
                row.max(0) as usize,
                &|name| self.columns.contains_key(name),
                &|name| match self.value_at(name, row) {
                    Ok(value) => value,
                    Err(e) => {
                        self.remember(e);
                        None
                    }
                },
                // No previous row here, ever: this engine resolves ANY row without
                // touching the one before it — that is its whole design — so `prev()`
                // is refused rather than answered from a row it never computed.
                None,
                Some(&|name| self.list_at(name, row)),
            ),
        }
    }

    /// Did the parent pick this row: produced exactly `wanted`, or, for a bare
    /// `parent="Name"`, any value at all — the in-memory engine's mask, row by row.
    fn parent_keeps(&self, name: &str, wanted: Option<&str>, row: i32) -> bool {
        let value = match self.value_at(name, row) {
            Ok(value) => value,
            Err(e) => {
                self.remember(e);
                None
            }
        };
        match wanted {
            None => value.is_some(),
            Some(want) => value.as_deref() == Some(want),
        }
    }

    /// Where row `row` of an offset lands, or `None` when the row has no date: outside its
    /// parent's pick or its branch, or with nothing in the column it measures from.
    fn offset_landed(
        &self,
        offset: &Offset,
        row: i32,
    ) -> EngineResult<Option<date::PlainDateTime>> {
        if let Some((seen, landed)) = *offset.last.borrow() {
            if seen == row {
                return Ok(landed);
            }
        }
        let kept = match &offset.parent {
            Some((name, wanted)) => self.parent_keeps(name, wanted.as_deref(), row),
            None => self.pop_index_at(&offset.domain, row)?.is_some(),
        };
        let landed = if kept {
            date_offset::landed_at(
                &offset.name,
                &offset.stream,
                &offset.gen.attrs,
                &self.drawing_seed(),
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

    /// Row `row`'s instant of column `name`: `Some(kept)` when the column keeps instants —
    /// `kept` being `None` on a row with no date — and `None` when it keeps only its text.
    ///
    /// The in-memory engine keeps them in an array beside the text. A streaming column has no
    /// array, so it answers row by row: an offset reports where it landed, a drawn date rebuilds
    /// the row's draw with the dates kept, a walked axis reads its own step. A cell `missing=`
    /// blanked has no date, as in memory.
    fn instant_at(&self, name: &str, row: i32) -> EngineResult<Option<Option<i64>>> {
        let Some(column) = self.columns.get(name) else {
            return Ok(None);
        };
        if let Column::DateOffset(offset) = column {
            return Ok(Some(
                self.offset_landed(offset, row)?.map(date::to_epoch_millis),
            ));
        }
        if !self.instant_sources.contains(name) {
            return Ok(None);
        }
        let blank = |engine: &Self| -> EngineResult<bool> {
            Ok(engine.value_at(name, row)?.unwrap_or_default().is_empty())
        };
        match column {
            Column::WalkedDate {
                domain,
                axis,
                cycle,
                ..
            } => {
                if blank(self)? {
                    return Ok(Some(None));
                }
                let Some(r) = self.pop_index_at(domain, row)? else {
                    return Ok(Some(None));
                };
                let k = match axis.size {
                    None => i64::from(r),
                    Some(size) => {
                        memory::sequential_index(size as usize, r as usize, *cycle)? as i64
                    }
                };
                Ok(Some(Some(date::to_epoch_millis(axis.value_at(k)?))))
            }
            Column::Plain { gen, stream, .. } if gen.gen_type == "date" => {
                if blank(self)? {
                    return Ok(Some(None));
                }
                Ok(Some(self.drawn_instant(gen, stream, row)?))
            }
            _ => Ok(None),
        }
    }

    /// The date behind row `row` of a drawn date column, from the very build [`one_value`]
    /// makes — same stream, same row — so the instant an offset measures from is the date whose
    /// text the row printed.
    ///
    /// [`one_value`]: StreamEngine::one_value
    fn drawn_instant(&self, gen: &Gen, stream_id: &str, row: i32) -> EngineResult<Option<i64>> {
        let seed = self.drawing_seed();
        let mut prng = seekable::generator(&seed, stream_id, row);
        let here = [row.max(0) as usize];
        let scope = memory::SiblingScope {
            rows: &here,
            siblings: self,
        };
        let mut instants: Vec<Option<i64>> = Vec::new();
        let one = per_row::Stream::for_row(&seed, stream_id, here[0]);
        let drawn = memory::generate_in_column(
            gen,
            1,
            &mut prng,
            &self.env,
            Some(&mut instants),
            Some(&scope),
            Some(&one),
        )?;
        let mut spiked = [false];
        memory::finish_into(
            drawn,
            &gen.attrs,
            &mut prng,
            Some(&mut spiked),
            Some(&mut instants),
            Some(memory::Neighbours {
                siblings: self,
                rows: &here,
            }),
        )?;
        Ok(instants.first().copied().flatten())
    }

    /// The whole group's values for one row, with collisions redrawn.
    ///
    /// Computed once per member asked rather than memoised: the repair is a pure
    /// function of the row, so recomputing gives the same answer, and a memo
    /// would need interior mutability for no change in the data.
    fn repair_distinct(
        &self,
        members: &[DistinctMember],
        groups: &[Vec<usize>],
        complaint: &str,
        row: i32,
    ) -> EngineResult<Vec<Option<String>>> {
        let mut values: Vec<Option<String>> = Vec::with_capacity(members.len());
        for member in members {
            values.push(self.value_of(&member.base, row)?);
        }

        for group in groups {
            let mut seen: Vec<String> = Vec::new();
            for at in group {
                let member = &members[*at];
                // An inactive row, filtered out by its parent.
                let Some(mut value) = values[*at].clone() else {
                    continue;
                };
                let mut attempt = 0usize;
                while seen.contains(&value) {
                    attempt += 1;
                    if attempt > DISTINCT_FUSE {
                        return invalid(&format!(
                            "{complaint} \"{}\" different from the others after {DISTINCT_FUSE} \
                             attempts — its source likely has too few distinct values.",
                            member.name
                        ));
                    }
                    let stream = format!("{}{attempt}", member.stream);
                    value = self.one_value(&member.gen, &stream, row, None)?;
                }
                seen.push(value.clone());
                values[*at] = Some(value);
            }
        }
        Ok(values)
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

    /// The value dealt the k-th element of `row`, or `None` when the row is not in the column.
    ///
    /// Without `repeat` the row is dealt the card at its population index; with it, the row
    /// reads the value slots its length deal gave it, `start + k`.
    fn quota_raw<'q>(&self, quota: &'q Quota, row: i32, k: usize) -> EngineResult<Option<&'q str>> {
        let Some(r) = self.pop_index_at(&quota.domain, row)? else {
            return Ok(None);
        };
        let idx = match &quota.deal {
            Some(deal) => deal.at(r as u64).1 + k as u64,
            None => r as u64,
        };
        Ok(Some(quota.values[quota.deck.category_at(idx)].as_str()))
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
        let Some(r) = self.pop_index_at(&quota.domain, row)? else {
            return Ok(None);
        };
        let keep = deal.at(r as u64).0;
        if spec.distinct {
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
        let mut raws = Vec::with_capacity(keep);
        for k in 0..keep {
            raws.push(
                self.quota_raw(quota, row, k)?
                    .unwrap_or_default()
                    .to_string(),
            );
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

    fn quota_value(&self, quota: &Quota, row: i32) -> EngineResult<Option<String>> {
        let (Some(spec), Some(deal)) = (&quota.repeat, &quota.deal) else {
            let Some(raw) = self.quota_raw(quota, row, 0)? else {
                return Ok(None);
            };
            let raw = raw.to_string();
            return self.modify(&quota.modifier, row, Some(raw), 0);
        };
        let Some(raws) = self.quota_raws(quota, spec, deal, row)? else {
            return Ok(None);
        };
        let mut parts = Vec::with_capacity(raws.len());
        for (k, raw) in raws.into_iter().enumerate() {
            let dressed = self.modify(&quota.modifier, row, Some(raw), k)?;
            parts.push(dressed.unwrap_or_default());
        }
        Ok(Some(repeat::join(&parts, spec)?))
    }

    /// One row's worth of an independently-drawn generator.
    ///
    /// The values and the modifiers come off the same generator, in that order,
    /// because that is the order the in-memory engine takes them in. Splitting
    /// them across two streams would give a different column for the same seed,
    /// which is the one thing neither engine may do.
    fn one_value(
        &self,
        gen: &Gen,
        stream_id: &str,
        row: i32,
        flags: Option<&mut [bool]>,
    ) -> EngineResult<String> {
        // Inside a pack body this is the BODY's seed, not the run's: the body's columns are
        // evaluated here, by the engine that owns the body, and a pack the body names takes
        // its own seed from this column's identity. Read off `env.config.seed` instead, a pack
        // nested in a whole-column body was seeded `run|inner|row` where the other four seed
        // it `run|column|inner|row`, and every keyed draw inside it landed elsewhere.
        let seed = self.drawing_seed();
        let mut prng = seekable::generator(&seed, stream_id, row);
        // The row this value belongs to, and this engine's own registry to read siblings
        // from — what a distribution parameter written as an expression needs. Nothing
        // else looks at it, and a generator without one costs no lookup.
        let here = [row.max(0) as usize];

        // `repeat=` makes the cell a LIST, and this path used to ask for ONE value and hand
        // that back as the whole cell. It is reached by the `<distinct>` repair, which rebuilds
        // a colliding member from scratch — so a repaired row came out holding one element
        // where every other row held two, and the four other implementations held two as well.
        // Measured on `<distinct>` over two `repeat="2"` members: `a,a / a` here against
        // `a,a / a,b` everywhere else. The whole cell has to be rebuilt, lengths and all.
        let mut own = [false];
        let mut build_cell = |slots: usize, prng: &mut prng::Sfc32| -> EngineResult<Vec<String>> {
            let scope = memory::SiblingScope {
                rows: &here,
                siblings: self,
            };
            // The COLUMN's name and row travel with the one-row build, because the
            // in-memory engine's own one-row path carries them and anything derived
            // from them has to come out the same on both engines. A pack generator is
            // the case that showed it: its body is seeded from the column's identity.
            let one = per_row::Stream::for_row(&seed, stream_id, here[0]);
            let drawn = memory::generate_in_column(
                gen,
                slots,
                prng,
                &self.env,
                None,
                Some(&scope),
                Some(&one),
            )?;
            let mut spiked = vec![false; slots.max(1)];
            let finished = memory::finish(
                drawn,
                &gen.attrs,
                prng,
                Some(&mut spiked),
                // One row — what `missing_when=` needs to read a sibling.
                Some(memory::Neighbours {
                    siblings: self,
                    rows: &here,
                }),
            )?;
            own[0] = spiked.first().copied().unwrap_or(false);
            Ok(finished)
        };

        let cell = match repeat::parse(&gen.attrs)? {
            None => build_cell(1, &mut prng)?,
            // The cell is built as the in-memory engine builds a repeating cell of one row:
            // lengths and elements dealt under a key drawn from the row's own generator.
            Some(spec) => {
                let one = per_row::Stream::for_row(&seed, stream_id, here[0]);
                let mut labels: Vec<String> = Vec::new();
                let built = memory::repeat_values(
                    gen,
                    &spec,
                    1,
                    &mut prng,
                    &self.env,
                    Some(&one),
                    Some(&mut labels),
                    self,
                )?;
                // One boolean cannot say which element spiked; it says whether the first did.
                own[0] = labels
                    .first()
                    .is_some_and(|l| l.split(',').next() == Some("true"));
                built
            }
        };
        if let Some(out) = flags {
            if let Some(slot) = out.first_mut() {
                *slot = own[0];
            }
        }
        Ok(cell.into_iter().next().unwrap_or_default())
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
        if let Some(anomaly) = &modifier.anomaly {
            let u = seekable::uniforms(
                &self.drawing_seed(),
                &format!("{}#anom", modifier.stream),
                row,
                modifier.element_draws,
            );
            if u[element] < anomaly.probability {
                if let Some(outlier) = imperfections::spike_of(&result, anomaly.factor) {
                    result = outlier;
                }
            }
        }
        if let Some(missing) = &modifier.missing {
            // The eligibility test comes BEFORE the draw and reads the SPIKED value, both
            // exactly as the in-memory pass does — see `apply_missing`.
            let here = [row.max(0) as usize];
            let eligible = memory::missing_row_eligible(
                missing.when.as_deref(),
                Some(memory::Neighbours {
                    siblings: self,
                    rows: &here,
                }),
                here[0],
                &result,
            )?;
            let u = seekable::uniforms(
                &self.drawing_seed(),
                &format!("{}#miss", modifier.stream),
                row,
                modifier.element_draws,
            );
            if eligible && u[element] < missing.probability {
                result = missing.token.clone();
            }
        }
        if let Some(pattern) = &modifier.mask {
            result = mask::apply(pattern, &result)?;
        }
        if let Some(case) = &modifier.case {
            result = transforms::apply_case(case, &result);
        }
        Ok(Some(result))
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
        let each = memory::each_info(self.env.config)?;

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
        each_info: &[(String, repeat::Spec)],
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
        each_info: &[(String, repeat::Spec)],
    ) -> EngineResult<Vec<String>> {
        let inject = self.env.config.inject.as_deref();
        let lookup = StreamLookup { engine: self, row };
        // A per-row pool walks THIS row's table, its `_item_id`s in a block of their own per
        // row — see the in-memory engine.
        let pools = |name: &str, at: usize| -> Option<super::each::Walked<'_>> {
            if let Some(access) = self.row_pools.get(name) {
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
            let lines = super::each::render_group(
                line,
                row.max(0) as usize,
                inject,
                each_info,
                &pools,
                &lookup,
            )?;
            self.raise_pending()?;
            return Ok(lines);
        }
        if let Some(name) = trim_to_none(line.each.as_deref()) {
            let lines = super::each::render(
                line,
                name,
                row.max(0) as usize,
                inject,
                each_info,
                &pools,
                &lookup,
            )?;
            self.raise_pending()?;
            return Ok(lines);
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
        let mut text = interpolate::apply(&template, inject, &lookup)?;
        self.raise_pending()?;
        text.push('\n');
        Ok(vec![text])
    }

    fn condition(&self, expression: &str, row: i32) -> EngineResult<bool> {
        let scope = StreamLookup { engine: self, row };
        let answer = evaluate::as_condition(expression, &scope)?;
        self.raise_pending()?;
        Ok(answer)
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
    fn cell(&self, name: &str, row: usize) -> EngineResult<Option<String>> {
        self.engine.value_at(name, row as i32)
    }

    fn instant(&self, name: &str, row: usize) -> Option<Option<i64>> {
        match self.engine.instant_at(name, row as i32) {
            Ok(kept) => kept,
            Err(e) => {
                self.engine.remember(e);
                None
            }
        }
    }

    fn holds(&self, condition: &str, row: usize) -> EngineResult<bool> {
        self.engine.condition(condition, row as i32)
    }
}

impl Lookup for StreamLookup<'_, '_> {
    fn has(&self, name: &str) -> bool {
        self.engine.columns.contains_key(name)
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
impl memory::Siblings for StreamEngine<'_> {
    fn has(&self, name: &str) -> bool {
        self.columns.contains_key(name)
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

/// One row of a pack body's own columns, for the text they assemble into and for
/// a `<compute>` inside the body that reads its siblings.
///
/// A body's names are private to it, so they are resolved against the body's map
/// rather than the run's. Everything else about a column is self-contained, so
/// the parent engine evaluates it unchanged — only a `<compute>` asks for a
/// sibling by name, and that is what this exists for.
struct BodyLookup<'a, 'b> {
    engine: &'a StreamEngine<'b>,
    columns: &'a BTreeMap<String, Column>,
    row: i32,
}

impl BodyLookup<'_, '_> {
    fn value(&self, name: &str) -> Option<String> {
        let column = self.columns.get(name)?;
        match column {
            Column::Compute { tree, .. } => {
                let fields = BodyFields { body: self };
                compute::evaluate(tree, &fields).ok()
            }
            other => self.engine.value_of(other, self.row).ok().flatten(),
        }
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

struct BodyFields<'a, 'b, 'c> {
    body: &'a BodyLookup<'b, 'c>,
}

impl compute::Fields for BodyFields<'_, '_, '_> {
    fn get(&self, name: &str) -> Option<String> {
        self.body.value(name)
    }
}

impl compute::Fields for StreamFields<'_, '_> {
    fn get(&self, name: &str) -> Option<String> {
        self.engine.value_at(name, self.row).ok().flatten()
    }
}

// ── small helpers ────────────────────────────────────────────────────────────

fn bool_text(value: bool) -> String {
    if value { "true" } else { "false" }.to_string()
}

fn trim_to_none(value: Option<&str>) -> Option<&str> {
    let trimmed = value?.trim();
    (!trimmed.is_empty()).then_some(trimmed)
}

/// The drawn or walked date columns some offset measures from — a simple `<sequence>` holding
/// one `<gen type="date">`. What the in-memory engine keeps instants for, and so what answers
/// them here; anything else is read back from its ISO text, on both engines.
fn instant_sources(config: &Config) -> std::collections::BTreeSet<String> {
    let sources = super::branch_derived::offset_sources(config);
    config
        .sequences
        .iter()
        .filter(|spec| {
            !spec.uniq
                && sources.contains(&spec.name)
                && matches!(&spec.source, Source::Gen(gen)
                    if gen.gen_type == "date" && !date_offset::is_offset(&gen.gen_type, &gen.attrs))
        })
        .map(|spec| spec.name.clone())
        .collect()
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
    fn field(&self, name: &str) -> Option<String> {
        let prefix = format!("{}.", self.table.name);
        let key = name.strip_prefix(&prefix).unwrap_or(name);
        self.table
            .columns
            .get(key)
            .map(|c| c.get(self.member).cloned().unwrap_or_default())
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
            .value_at(name, self.row)
            .ok()
            .flatten()
            .unwrap_or_default();
        if self.engine.columns.contains_key(name) {
            self.read
                .borrow_mut()
                .insert(name.to_string(), value.clone());
        }
        value
    }
}
