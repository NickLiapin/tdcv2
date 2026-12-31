//! SVG geometry: transforms, and the curves of a `<path>` as points.
//!
//! A file exported by any vector editor is mostly Bezier curves inside
//! transformed groups, not the straight `M`/`L` segments a naive reader assumes.
//! `svg_document` finds the shapes of such a file; this module turns path data
//! into points and transforms into matrices.
//!
//! Flattening is deterministic — a fixed subdivision count derived from the
//! control polygon — because the same file has to produce the same points in
//! every implementation.
//!
//! Data that breaks the grammar is refused with the place it breaks at. Each
//! implementation used to skip what it did not know in its own way, and one
//! broken file gave three different columns.

use super::svg_numbers::{trimmed, SvgNumbers};
use crate::engine::EngineResult;

pub type Pt = [f64; 2];

/// A 2×3 affine matrix, in SVG's own order.
pub type Matrix = [f64; 6];

pub const IDENTITY: Matrix = [1.0, 0.0, 0.0, 1.0, 0.0, 0.0];

/// How many numbers each transform takes.
const TRANSFORM_ARGS: [(&str, &[usize]); 6] = [
    ("matrix", &[6]),
    ("translate", &[1, 2]),
    ("scale", &[1, 2]),
    ("rotate", &[1, 3]),
    ("skewX", &[1]),
    ("skewY", &[1]),
];

// ── transforms ───────────────────────────────────────────────────────────────

pub fn multiply(m: Matrix, n: Matrix) -> Matrix {
    [
        m[0] * n[0] + m[2] * n[1],
        m[1] * n[0] + m[3] * n[1],
        m[0] * n[2] + m[2] * n[3],
        m[1] * n[2] + m[3] * n[3],
        m[0] * n[4] + m[2] * n[5] + m[4],
        m[1] * n[4] + m[3] * n[5] + m[5],
    ]
}

pub fn apply(m: Matrix, p: Pt) -> Pt {
    [
        m[0] * p[0] + m[2] * p[1] + m[4],
        m[1] * p[0] + m[3] * p[1] + m[5],
    ]
}

/// A `transform` attribute — a chain of primitives — as one matrix.
pub fn parse_transform(raw: &str) -> EngineResult<Matrix> {
    let mut m = IDENTITY;
    if trimmed(raw) == "none" {
        return Ok(m);
    }
    let mut r = SvgNumbers::new(raw, "transform");
    r.space();
    while !r.done() {
        let from = r.at;
        let name = r.word();
        r.space();
        let known = TRANSFORM_ARGS.iter().find(|(known, _)| *known == name);
        let Some((_, counts)) = known.filter(|_| r.take(b'(')) else {
            return r.broken(from);
        };
        let mut args = Vec::new();
        r.space();
        while !r.take(b')') {
            args.push(r.number()?);
            if r.comma() && !r.at_number() {
                return r.broken(r.at);
            }
        }
        if !counts.contains(&args.len()) {
            return r.broken(from);
        }
        m = multiply(m, primitive(name, &args));
        r.comma();
    }
    Ok(m)
}

fn primitive(name: &str, a: &[f64]) -> Matrix {
    match name {
        "matrix" => [
            arg(a, 0, 1.0),
            arg(a, 1, 0.0),
            arg(a, 2, 0.0),
            arg(a, 3, 1.0),
            arg(a, 4, 0.0),
            arg(a, 5, 0.0),
        ],
        "translate" => [1.0, 0.0, 0.0, 1.0, arg(a, 0, 0.0), arg(a, 1, 0.0)],
        "scale" => {
            let sx = arg(a, 0, 1.0);
            [sx, 0.0, 0.0, arg(a, 1, sx), 0.0, 0.0]
        }
        "rotate" => {
            let rad = crate::math::radians(arg(a, 0, 0.0));
            let (c, s) = (crate::math::cos(rad), crate::math::sin(rad));
            let rot = [c, s, -s, c, 0.0, 0.0];
            if a.len() < 3 {
                return rot;
            }
            let (cx, cy) = (arg(a, 1, 0.0), arg(a, 2, 0.0));
            multiply(
                multiply([1.0, 0.0, 0.0, 1.0, cx, cy], rot),
                [1.0, 0.0, 0.0, 1.0, -cx, -cy],
            )
        }
        "skewX" => [
            1.0,
            0.0,
            crate::math::tan(crate::math::radians(arg(a, 0, 0.0))),
            1.0,
            0.0,
            0.0,
        ],
        "skewY" => [
            1.0,
            crate::math::tan(crate::math::radians(arg(a, 0, 0.0))),
            0.0,
            1.0,
            0.0,
            0.0,
        ],
        _ => IDENTITY,
    }
}

fn arg(a: &[f64], i: usize, fallback: f64) -> f64 {
    a.get(i).copied().unwrap_or(fallback)
}

// ── path data ────────────────────────────────────────────────────────────────

/// The numbers of one command: the first follows it directly, a comma may stand
/// before the others.
struct Arguments<'r, 'a> {
    r: &'r mut SvgNumbers<'a>,
    first: bool,
}

impl Arguments<'_, '_> {
    fn separator(&mut self) {
        if !self.first {
            self.r.comma();
        }
        self.first = false;
    }

    fn number(&mut self) -> EngineResult<f64> {
        self.separator();
        self.r.number()
    }

    fn flag(&mut self) -> EngineResult<bool> {
        self.separator();
        self.r.flag()
    }

    fn point(&mut self, base: Pt) -> EngineResult<Pt> {
        Ok([base[0] + self.number()?, base[1] + self.number()?])
    }
}

/// A `d=` attribute flattened to points, one list for each sub-path: between two
/// of them the pen is up, and nothing is drawn. Every command is read, absolute
/// and relative.
pub fn flatten_path(d: &str) -> EngineResult<Vec<Vec<Pt>>> {
    let mut r = SvgNumbers::new(d, "path data");
    let mut out: Vec<Vec<Pt>> = Vec::new();
    let mut pts: Vec<Pt> = Vec::new();
    let mut cur = [0.0, 0.0];
    let mut start = [0.0, 0.0];
    let mut prev_cubic: Option<Pt> = None;
    let mut prev_quad: Option<Pt> = None;
    // Zero before the first command.
    let mut cmd = 0u8;

    r.space();
    while !r.done() {
        if let Some(letter) = r.one_of(b"MmLlHhVvCcSsQqTtAaZz") {
            if cmd == 0 && !matches!(letter, b'M' | b'm') {
                return r.broken(r.at - 1);
            }
            if matches!(cmd, b'Z' | b'z') && !matches!(letter, b'M' | b'm' | b'Z' | b'z') {
                // After a Z the next sub-path begins where the closed one did.
                out.push(std::mem::replace(&mut pts, vec![start]));
                cur = start;
            }
            cmd = letter;
            r.space();
        } else {
            // Numbers without a command repeat the last one; after an M that
            // means L, per the spec.
            cmd = match cmd {
                0 | b'Z' | b'z' => return r.broken(r.at),
                b'M' => b'L',
                b'm' => b'l',
                other => other,
            };
        }
        let base = if cmd.is_ascii_lowercase() {
            cur
        } else {
            [0.0, 0.0]
        };
        let mut args = Arguments {
            r: &mut r,
            first: true,
        };
        let mut cubic_control = None;
        let mut quad_control = None;

        match cmd.to_ascii_uppercase() {
            b'M' => {
                if !pts.is_empty() {
                    out.push(std::mem::take(&mut pts));
                }
                cur = args.point(base)?;
                start = cur;
                pts.push(cur);
            }
            b'L' => {
                cur = args.point(base)?;
                pts.push(cur);
            }
            b'H' => {
                cur = [base[0] + args.number()?, cur[1]];
                pts.push(cur);
            }
            b'V' => {
                cur = [cur[0], base[1] + args.number()?];
                pts.push(cur);
            }
            b'C' | b'S' => {
                let c1 = if matches!(cmd, b'C' | b'c') {
                    args.point(base)?
                } else {
                    reflect(cur, prev_cubic)
                };
                let c2 = args.point(base)?;
                let p = args.point(base)?;
                pts.extend(cubic(cur, c1, c2, p));
                cur = p;
                cubic_control = Some(c2);
            }
            b'Q' | b'T' => {
                let c = if matches!(cmd, b'Q' | b'q') {
                    args.point(base)?
                } else {
                    reflect(cur, prev_quad)
                };
                let p = args.point(base)?;
                pts.extend(quad(cur, c, p));
                cur = p;
                quad_control = Some(c);
            }
            b'A' => {
                let rx = args.number()?;
                let ry = args.number()?;
                let rot = args.number()?;
                let large = args.flag()?;
                let sweep = args.flag()?;
                let p = args.point(base)?;
                pts.extend(arc(cur, rx, ry, rot, large, sweep, p));
                cur = p;
            }
            // Z
            _ => {
                cur = start;
                pts.push(cur);
            }
        }
        prev_cubic = cubic_control;
        prev_quad = quad_control;
        // A comma here stands between two sets of numbers, so another number
        // follows it.
        if r.comma() && !r.at_number() {
            return r.broken(r.at);
        }
    }
    if !pts.is_empty() {
        out.push(pts);
    }
    Ok(out)
}

/// `count` rounded up, between `least` and 64; `least` for what is not a number.
fn pieces(count: f64, least: usize) -> usize {
    if count > least as f64 {
        count.ceil().min(64.0) as usize
    } else {
        least
    }
}

/// The control point mirrored through the current point, or the current point
/// itself when the previous command was not of the same family.
fn reflect(cur: Pt, prev: Option<Pt>) -> Pt {
    match prev {
        None => cur,
        Some(p) => [2.0 * cur[0] - p[0], 2.0 * cur[1] - p[1]],
    }
}

/// Enough segments to look smooth without turning a short curve into a thousand
/// points.
fn segments_for(pts: &[Pt]) -> usize {
    let mut len = 0.0;
    for pair in pts.windows(2) {
        len += crate::math::hypot(pair[1][0] - pair[0][0], pair[1][1] - pair[0][1]);
    }
    pieces(len / 3.0, 4)
}

fn cubic(p0: Pt, p1: Pt, p2: Pt, p3: Pt) -> Vec<Pt> {
    let n = segments_for(&[p0, p1, p2, p3]);
    (1..=n)
        .map(|i| {
            let t = i as f64 / n as f64;
            let s = 1.0 - t;
            [
                s * s * s * p0[0]
                    + 3.0 * s * s * t * p1[0]
                    + 3.0 * s * t * t * p2[0]
                    + t * t * t * p3[0],
                s * s * s * p0[1]
                    + 3.0 * s * s * t * p1[1]
                    + 3.0 * s * t * t * p2[1]
                    + t * t * t * p3[1],
            ]
        })
        .collect()
}

/// A quadratic is a cubic with lifted control points.
fn quad(p0: Pt, p1: Pt, p2: Pt) -> Vec<Pt> {
    let c1 = [
        p0[0] + 2.0 / 3.0 * (p1[0] - p0[0]),
        p0[1] + 2.0 / 3.0 * (p1[1] - p0[1]),
    ];
    let c2 = [
        p2[0] + 2.0 / 3.0 * (p1[0] - p2[0]),
        p2[1] + 2.0 / 3.0 * (p1[1] - p2[1]),
    ];
    cubic(p0, c1, c2, p2)
}

/// An endpoint-parametrized elliptical arc into points, per SVG F.6.5.
pub fn arc(
    p0: Pt,
    rx0: f64,
    ry0: f64,
    rot_deg: f64,
    large_arc: bool,
    sweep: bool,
    p1: Pt,
) -> Vec<Pt> {
    let mut rx = rx0.abs();
    let mut ry = ry0.abs();
    if rx * rx == 0.0 || ry * ry == 0.0 {
        // Degenerate: the spec says treat it as a straight line.
        return vec![p1];
    }
    let phi = crate::math::radians(rot_deg);
    let (cos_p, sin_p) = (crate::math::cos(phi), crate::math::sin(phi));
    let dx = (p0[0] - p1[0]) / 2.0;
    let dy = (p0[1] - p1[1]) / 2.0;
    let x1 = cos_p * dx + sin_p * dy;
    let y1 = -sin_p * dx + cos_p * dy;

    let lam = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry);
    if lam > 1.0 {
        let k = lam.sqrt();
        rx *= k;
        ry *= k;
    }

    let denom = rx * rx * y1 * y1 + ry * ry * x1 * x1;
    // Written as a comparison, not as `max`: a drawing too large to compute has
    // to stay "not a number" to its last point in every implementation, and be
    // refused there.
    let mut numer = rx * rx * ry * ry - denom;
    if numer < 0.0 {
        numer = 0.0;
    }
    let coef = if large_arc == sweep { -1.0 } else { 1.0 }
        * (if denom == 0.0 { 0.0 } else { numer / denom }).sqrt();
    let cx1 = coef * rx * y1 / ry;
    let cy1 = -coef * ry * x1 / rx;
    let cx = cos_p * cx1 - sin_p * cy1 + (p0[0] + p1[0]) / 2.0;
    let cy = sin_p * cx1 + cos_p * cy1 + (p0[1] + p1[1]) / 2.0;

    let theta = angle(1.0, 0.0, (x1 - cx1) / rx, (y1 - cy1) / ry);
    let mut delta = angle(
        (x1 - cx1) / rx,
        (y1 - cy1) / ry,
        (-x1 - cx1) / rx,
        (-y1 - cy1) / ry,
    );
    if !sweep && delta > 0.0 {
        delta -= 2.0 * std::f64::consts::PI;
    }
    if sweep && delta < 0.0 {
        delta += 2.0 * std::f64::consts::PI;
    }

    let n = pieces(delta.abs() / std::f64::consts::PI * 24.0, 6);
    (1..=n)
        .map(|i| {
            let t = theta + delta * i as f64 / n as f64;
            let ex = rx * crate::math::cos(t);
            let ey = ry * crate::math::sin(t);
            [cos_p * ex - sin_p * ey + cx, sin_p * ex + cos_p * ey + cy]
        })
        .collect()
}

fn angle(ux: f64, uy: f64, vx: f64, vy: f64) -> f64 {
    let dot = ux * vx + uy * vy;
    let len = crate::math::hypot(ux, uy) * crate::math::hypot(vx, vy);
    let a = crate::math::acos((if len == 0.0 { 1.0 } else { dot / len }).clamp(-1.0, 1.0));
    if ux * vy - uy * vx < 0.0 {
        -a
    } else {
        a
    }
}
