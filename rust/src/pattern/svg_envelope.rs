//! An SVG drawing as the two edges the pattern generator samples.
//!
//! SVG's y axis points DOWN and is flipped here, because for a graph "higher on
//! the screen" has to mean "a larger value".

use super::svg_document::{curves, SvgCurve};
use super::svg_path::Pt;
use crate::engine::{invalid, EngineResult};

/// The top and bottom edges of everything drawn — a band.
pub struct Envelope {
    pub top: Vec<Pt>,
    pub bottom: Vec<Pt>,
}

const EPS: f64 = 1e-9;

/// How many positions a drawing is measured at, at most.
const SAMPLES: usize = 600;

const TOO_FAR: &str = "pattern: the SVG reaches past the largest number a coordinate can be";

/// The points of a shape and the lowest and highest of them on each axis.
#[derive(Clone)]
struct Shape {
    points: Vec<Pt>,
    min: Pt,
    max: Pt,
}

impl Shape {
    fn new(points: Vec<Pt>) -> Self {
        let mut min = [f64::INFINITY; 2];
        let mut max = [f64::NEG_INFINITY; 2];
        for p in &points {
            for axis in 0..2 {
                min[axis] = min[axis].min(p[axis]);
                max[axis] = max[axis].max(p[axis]);
            }
        }
        Shape { points, min, max }
    }

    fn longer_side(&self) -> f64 {
        (self.max[0] - self.min[0]).max(self.max[1] - self.min[1])
    }
}

/// The lowest and the highest point of the drawing at one position.
#[derive(Clone, Copy)]
struct Span {
    lo: f64,
    hi: f64,
}

impl Span {
    const NOTHING: Span = Span {
        lo: f64::INFINITY,
        hi: f64::NEG_INFINITY,
    };

    fn widen(&mut self, y: f64) {
        self.lo = self.lo.min(y);
        self.hi = self.hi.max(y);
    }

    fn is_drawn(self) -> bool {
        self.lo != f64::INFINITY
    }

    fn is_same(self, other: Span) -> bool {
        (self.hi - other.hi).abs() <= EPS && (self.lo - other.lo).abs() <= EPS
    }
}

/// The drawing at one position.
struct Column {
    x: f64,
    /// Approaching `x` from the left, and leaving it to the right.
    left: Span,
    right: Span,
    /// Everything at `x` itself, vertical segments included.
    at: Span,
}

/// Measure the drawing's highest and lowest point at each position.
///
/// One stroke gives the same point twice — an exact value. Two strokes, or any
/// closed outline (draw a car and it still has a top and a bottom), give two
/// different points — a band. A single file may do both: run as one line and
/// split into a corridor further along.
pub fn envelope(svg: &str) -> EngineResult<Envelope> {
    let curves = curves(svg)?;
    if curves.is_empty() {
        return invalid(
            "pattern: the SVG draws no \
             <path>/<polyline>/<polygon>/<line>/<rect>/<circle>/<ellipse> \
             to read a curve from",
        );
    }
    let is_finite = |p: &Pt| p[0].is_finite() && p[1].is_finite();
    if !curves.iter().all(|c| c.points.iter().all(is_finite)) {
        return invalid(TOO_FAR);
    }
    let shapes: Vec<Shape> = drawing(curves)
        .iter()
        .map(|shape| Shape::new(flip(&shape.points)))
        .collect();
    let (from, to) = extent(&shapes, 0);
    let (low, high) = extent(&shapes, 1);
    if !(to - from).is_finite() || !(high - low).is_finite() {
        return invalid(TOO_FAR);
    }
    if to <= from {
        return invalid(
            "pattern: the SVG curve has no horizontal extent to stretch over the cards",
        );
    }

    // Where the two limits differ the curve gets two points at the same x — a
    // step — and the flat stretch stays exact to the final row before the edge.
    let mut out = Envelope {
        top: Vec::new(),
        bottom: Vec::new(),
    };
    let mut add = |x: f64, span: Span| {
        out.top.push([x, span.hi]);
        out.bottom.push([x, span.lo]);
    };
    for column in columns(&shapes, to) {
        let Column { x, left, right, at } = column;
        if left.is_drawn() {
            add(x, left);
        }
        if right.is_drawn() && !(left.is_drawn() && left.is_same(right)) {
            add(x, right);
        }
        if !left.is_drawn() && !right.is_drawn() && at.is_drawn() {
            // Only vertical ink at this x — an isolated edge keeps its full span.
            add(x, at);
        }
    }
    if out.top.len() < 2 {
        return invalid("pattern: the SVG has too little geometry to read a curve from");
    }
    Ok(out)
}

/// SVG grows downward and a graph grows upward, so the vertical axis flips once.
fn flip(points: &[Pt]) -> Vec<Pt> {
    points
        .iter()
        .map(|p| [p[0], if p[1] == 0.0 { 0.0 } else { -p[1] }])
        .collect()
}

/// From where to where the shapes reach: across with `axis` 0, up and down with 1.
fn extent(shapes: &[Shape], axis: usize) -> (f64, f64) {
    shapes
        .iter()
        .fold((f64::INFINITY, f64::NEG_INFINITY), |(from, to), s| {
            (from.min(s.min[axis]), to.max(s.max[axis]))
        })
}

/// The box a curve is, when it is an upright rectangle and nothing else.
fn box_of(curve: &SvgCurve) -> Option<Shape> {
    let points = curve.corners.as_ref().unwrap_or(&curve.points);
    let whole = Shape::new(points.clone());
    let (w, h) = (whole.max[0] - whole.min[0], whole.max[1] - whole.min[1]);
    if w <= 0.0 || h <= 0.0 {
        return None;
    }
    let near = 1e-9 * whole.longer_side();
    let mut met = [false; 4];
    for p in &whole.points {
        let left = p[0] - whole.min[0] <= near;
        let low = p[1] - whole.min[1] <= near;
        if (!left && whole.max[0] - p[0] > near) || (!low && whole.max[1] - p[1] > near) {
            return None;
        }
        met[usize::from(!left) + 2 * usize::from(!low)] = true;
    }
    met.iter().all(|corner| *corner).then_some(whole)
}

fn holds(outer: &Shape, inner: &Shape) -> bool {
    let near = 1e-9 * outer.longer_side();
    (0..2).all(|axis| {
        outer.min[axis] - inner.min[axis] <= near && inner.max[axis] - outer.max[axis] <= near
    })
}

/// A shape with what decides whether it is furniture.
#[derive(Clone)]
struct Candidate {
    shape: Shape,
    primitive: bool,
    /// The box it is, when it is one.
    frame: Option<Shape>,
}

/// What is left without the rectangles that have every other shape inside: a
/// frame and a background. Were one read, nothing else in the file could make a
/// difference.
fn without_frames(mut left: Vec<Candidate>) -> Vec<Candidate> {
    while left.len() > 1 {
        let frame = left.iter().enumerate().position(|(i, c)| {
            c.frame.as_ref().is_some_and(|frame| {
                left.iter()
                    .enumerate()
                    .all(|(k, other)| k == i || holds(frame, &other.shape))
            })
        });
        let Some(frame) = frame else {
            break;
        };
        left.remove(frame);
    }
    left
}

/// The shapes that are the drawing, without its furniture.
///
/// A single line leaves out the primitives too, which are the dots and the
/// legend around it. In a band every shape that is left counts, because the
/// drawing IS the region.
fn drawing(curves: Vec<SvgCurve>) -> Vec<Shape> {
    let all = without_frames(
        curves
            .into_iter()
            .map(|c| Candidate {
                frame: box_of(&c),
                primitive: c.primitive,
                shape: Shape::new(c.points),
            })
            .collect(),
    );
    let drawn = all.iter().filter(|c| !c.primitive).cloned().collect();
    let lines = shapes_of(without_frames(drawn));
    if !lines.is_empty() && lines.len() < all.len() && is_single_line(&lines) {
        return lines;
    }
    shapes_of(all)
}

fn shapes_of(candidates: Vec<Candidate>) -> Vec<Shape> {
    candidates.into_iter().map(|c| c.shape).collect()
}

/// One value at every position, and more than one position.
fn is_single_line(shapes: &[Shape]) -> bool {
    let (from, to) = extent(shapes, 0);
    to > from
        && columns(shapes, to)
            .iter()
            .all(|c| c.left.hi - c.left.lo <= EPS && c.right.hi - c.right.lo <= EPS)
}

/// The drawing at each position along the horizontal axis.
///
/// Measured **at the drawn vertices** rather than on a uniform grid. A grid
/// would replace the drawing with a dense straight-line resampling and leave
/// `interp="smooth"` nothing to round off; between two consecutive vertices
/// every shape is a straight segment anyway, so the vertices carry the whole
/// shape.
///
/// Two measurements per position, not one: the envelope approaching x from the
/// LEFT and leaving it to the RIGHT. Measured as a single value, a vertical edge
/// poured its whole height into its one x, and the interpolation to the PREVIOUS
/// vertex turned a sharp cliff into a wedge as long as the flat stretch before
/// it. A vertical segment belongs to NEITHER limit: its span is exactly the jump
/// between them.
fn columns(shapes: &[Shape], to: f64) -> Vec<Column> {
    let mut axis: Vec<f64> = shapes
        .iter()
        .flat_map(|s| s.points.iter().map(|p| p[0]))
        .collect();
    sort_unique(&mut axis);
    if axis.len() > SAMPLES {
        // An absurdly dense input — a huge flattened path — keeps an even subset
        // instead.
        let step = axis.len() as f64 / SAMPLES as f64;
        let mut thinned: Vec<f64> = (0..SAMPLES)
            .map(|i| axis[(i as f64 * step).floor() as usize])
            .collect();
        thinned.push(to);
        sort_unique(&mut thinned);
        axis = thinned;
    }

    axis.into_iter()
        .map(|x| {
            let mut column = Column {
                x,
                left: Span::NOTHING,
                right: Span::NOTHING,
                at: Span::NOTHING,
            };
            for shape in shapes {
                for pair in shape.points.windows(2) {
                    column.cross(pair[0], pair[1]);
                }
            }
            column
        })
        .collect()
}

impl Column {
    /// What one segment adds to the drawing here.
    fn cross(&mut self, a: Pt, b: Pt) {
        let x = self.x;
        let low = a[0].min(b[0]);
        let high = a[0].max(b[0]);
        if x < low || x > high {
            return;
        }
        let dx = b[0] - a[0];
        if dx == 0.0 {
            // A vertical segment covers a whole span of values at this x.
            self.at.widen(a[1]);
            self.at.widen(b[1]);
            return;
        }
        let y = a[1] + (x - a[0]) / dx * (b[1] - a[1]);
        if low < x {
            self.left.widen(y);
        }
        if x < high {
            self.right.widen(y);
        }
        self.at.widen(y);
    }
}

fn sort_unique(values: &mut Vec<f64>) {
    values.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    values.dedup();
}
