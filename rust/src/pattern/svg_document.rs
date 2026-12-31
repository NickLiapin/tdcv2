//! The shapes an SVG file draws.
//!
//! What a browser would not draw is not read: comments, a shape that only stands
//! in `<defs>`, `<clipPath>`, `<marker>` or `<symbol>`, and what `display` or
//! `visibility` hides. A shape that `<use>` draws is read where it is drawn.
//! Colours, opacity and line widths are not looked at, and neither is a style
//! sheet inside the file.

use std::collections::HashMap;

use super::svg_numbers::{is_space, trimmed, SvgNumbers};
use super::svg_path::{apply, arc, flatten_path, multiply, parse_transform, Matrix, Pt, IDENTITY};
use crate::engine::{invalid, EngineResult};

/// One curve found in the document, already in user space.
pub struct SvgCurve {
    pub points: Vec<Pt>,
    /// A shape PRIMITIVE — `<rect>`, `<circle>`, `<ellipse>` — rather than a
    /// drawn curve. In a chart export these are frames, backgrounds and dots on
    /// the line.
    pub primitive: bool,
    /// The four corners of a `<rect>`, however round it draws them.
    pub corners: Option<Vec<Pt>>,
}

struct Element<'a> {
    /// The name without its prefix, in lower case.
    name: String,
    prefix: &'a str,
    attrs: HashMap<String, String>,
    /// Positions in the document's own list.
    children: Vec<usize>,
}

impl Element<'_> {
    /// The attribute's text, or an empty one.
    fn text(&self, name: &str) -> &str {
        self.attrs.get(name).map_or("", String::as_str)
    }
}

/// The elements of the file. The first one holds the others and is not in it.
struct Document<'a> {
    elements: Vec<Element<'a>>,
    ids: HashMap<String, usize>,
    /// The prefixes that stand for SVG itself: `<svg:path>`.
    prefixes: Vec<&'a str>,
}

/// What a length in `%` is measured against: a width and a height.
type Viewport = [f64; 2];

#[derive(Clone, Copy)]
enum Side {
    Width,
    Height,
    Both,
}

const NAMESPACE: &str = "http://www.w3.org/2000/svg";

/// Elements that hold no shapes, so one left without its closing tag swallows
/// nothing.
const LEAVES: [&str; 8] = [
    "path", "polyline", "polygon", "line", "rect", "circle", "ellipse", "use",
];

/// `&#10;` and its like, which an editor writes for the line breaks in a long
/// path.
fn decode(raw: &str) -> String {
    let mut out = String::with_capacity(raw.len());
    let mut rest = raw;
    while let Some(at) = rest.find('&') {
        out.push_str(&rest[..at]);
        rest = &rest[at..];
        let known = rest
            .find(';')
            .and_then(|end| Some((entity(&rest[1..end])?, end + 1)));
        let (c, length) = known.unwrap_or(('&', 1));
        out.push(c);
        rest = &rest[length..];
    }
    out.push_str(rest);
    out
}

fn entity(name: &str) -> Option<char> {
    let Some(number) = name.strip_prefix('#') else {
        return match name {
            "lt" => Some('<'),
            "gt" => Some('>'),
            "amp" => Some('&'),
            "quot" => Some('"'),
            "apos" => Some('\''),
            _ => None,
        };
    };
    let (digits, radix) = match number.strip_prefix('x') {
        Some(hex) => (hex, 16),
        None => (number, 10),
    };
    if digits.is_empty() || !digits.chars().all(|c| c.is_digit(radix)) {
        return None;
    }
    // A number too long to hold is far past the last of them.
    let code = digits
        .chars()
        .filter_map(|c| c.to_digit(radix))
        .fold(0u32, |code, digit| {
            code.saturating_mul(radix).saturating_add(digit)
        });
    u8::try_from(code).ok().filter(u8::is_ascii).map(char::from)
}

/// The position after `mark`, or the end of the text.
fn past(svg: &str, mark: &str, from: usize) -> usize {
    svg.get(from..)
        .and_then(|rest| rest.find(mark))
        .map_or(svg.len(), |at| from + at + mark.len())
}

/// Where the first byte at `from` or later that fits stands, or the end.
fn until(svg: &str, from: usize, fits: impl Fn(u8) -> bool) -> usize {
    svg.as_bytes()
        .get(from..)
        .and_then(|rest| rest.iter().position(|c| fits(*c)))
        .map_or(svg.len(), |at| from + at)
}

fn ends_name(c: u8) -> bool {
    is_space(c) || c == b'/' || c == b'>'
}

/// A hand-rolled reader, not a full XML parser: names, attributes and nesting are
/// all it needs.
fn parse(svg: &str) -> Document<'_> {
    let bytes = svg.as_bytes();
    let mut doc = Document {
        elements: vec![Element {
            name: "g".to_string(),
            prefix: "",
            attrs: HashMap::new(),
            children: Vec::new(),
        }],
        ids: HashMap::new(),
        prefixes: vec!["", "svg"],
    };
    let mut open = vec![0usize];

    let mut i = 0usize;
    loop {
        i = until(svg, i, |c| c == b'<');
        if i + 1 >= svg.len() {
            break;
        }
        let rest = &bytes[i..];
        if rest.starts_with(b"<!--") {
            i = past(svg, "-->", i + 4);
            continue;
        }
        if rest.starts_with(b"<![CDATA[") {
            i = past(svg, "]]>", i + 9);
            continue;
        }
        if rest.starts_with(b"<!") {
            // A DOCTYPE, which may hold declarations of its own between square
            // brackets.
            let end = past(svg, ">", i);
            let inner = until(svg, i, |c| c == b'[');
            i = if inner < end {
                past(svg, ">", past(svg, "]", inner))
            } else {
                end
            };
            continue;
        }
        if rest.starts_with(b"<?") {
            i = past(svg, "?>", i + 2);
            continue;
        }
        let closing = bytes[i + 1] == b'/';
        let from = if closing { i + 2 } else { i + 1 };
        if !bytes
            .get(from)
            .is_some_and(|c| *c == b'_' || c.is_ascii_alphabetic())
        {
            i += 1;
            continue;
        }
        let at = until(svg, from, ends_name);
        let full = &svg[from..at];
        let (prefix, local) = full.split_once(':').unwrap_or(("", full));
        let name = local.to_ascii_lowercase();

        if closing {
            let opened = open.iter().skip(1).rposition(|&k| {
                let e = &doc.elements[k];
                e.name == name && e.prefix == prefix
            });
            if let Some(k) = opened {
                open.truncate(k + 1);
            }
            i = past(svg, ">", at);
            continue;
        }

        let (attrs, self_closing, end) = read_attributes(svg, at, &mut doc.prefixes);
        if end >= svg.len() {
            break;
        }
        i = end + 1;

        let element = doc.elements.len();
        if let Some(id) = attrs.get("id") {
            doc.ids.entry(id.clone()).or_insert(element);
        }
        let leaf = LEAVES.contains(&name.as_str());
        doc.elements.push(Element {
            name,
            prefix,
            attrs,
            children: Vec::new(),
        });
        if let Some(&parent) = open.last() {
            doc.elements[parent].children.push(element);
        }
        if !self_closing && !leaf {
            open.push(element);
        }
    }
    doc
}

/// The attributes of the element whose name ends at `at`, whether it closes
/// itself, and where its tag ends.
fn read_attributes<'a>(
    svg: &'a str,
    mut at: usize,
    prefixes: &mut Vec<&'a str>,
) -> (HashMap<String, String>, bool, usize) {
    let bytes = svg.as_bytes();
    let mut attrs = HashMap::new();
    let mut self_closing = false;
    while at < svg.len() && bytes[at] != b'>' {
        let c = bytes[at];
        if is_space(c) || c == b'/' || c == b'=' {
            self_closing = c == b'/';
            at += 1;
            continue;
        }
        self_closing = false;
        let name_from = at;
        at = until(svg, at, |c| ends_name(c) || c == b'=');
        let key = &svg[name_from..at];
        at = until(svg, at, |c| !is_space(c));
        if bytes.get(at) != Some(&b'=') {
            continue;
        }
        at = until(svg, at + 1, |c| !is_space(c));
        let Some(&quote) = bytes.get(at).filter(|c| matches!(c, b'"' | b'\'')) else {
            continue;
        };
        let value_from = at + 1;
        let value_to = until(svg, value_from, |c| c == quote);
        at = (value_to + 1).min(svg.len());
        let value = decode(&svg[value_from..value_to]);
        if let Some(prefix) = key.strip_prefix("xmlns:").filter(|_| value == NAMESPACE) {
            prefixes.push(prefix);
        }
        attrs.entry(key.to_ascii_lowercase()).or_insert(value);
    }
    (attrs, self_closing, at)
}

/// `display` and its like: the declaration in `style=` wins over the attribute.
fn property(e: &Element, name: &str) -> String {
    let mut value = e.text(name);
    for declaration in e.text("style").split(';') {
        if let Some((key, rest)) = declaration.split_once(':') {
            if trimmed(key).eq_ignore_ascii_case(name) {
                value = rest.split('!').next().unwrap_or(rest);
            }
        }
    }
    trimmed(value).to_ascii_lowercase()
}

/// One unit in the units of the drawing, at the 96 to an inch that CSS fixes.
fn unit(name: &str) -> Option<f64> {
    match name.to_ascii_lowercase().as_str() {
        "" | "px" => Some(1.0),
        "in" => Some(96.0),
        "cm" => Some(96.0 / 2.54),
        "mm" => Some(96.0 / 25.4),
        "q" => Some(96.0 / 101.6),
        "pt" => Some(96.0 / 72.0),
        "pc" => Some(16.0),
        _ => None,
    }
}

fn percent_of(view: Viewport, side: Side) -> f64 {
    let [width, height] = view;
    match side {
        Side::Width => width,
        Side::Height => height,
        Side::Both => ((width * width + height * height) / 2.0).sqrt(),
    }
}

enum Size {
    Units(f64),
    Percent(f64),
}

/// A number and its unit, or nothing when the text is not a length this can read.
fn measure(raw: &str) -> Option<Size> {
    let mut r = SvgNumbers::new(raw, "size");
    let n = r.try_number()?;
    match &raw[r.at..] {
        "%" => Some(Size::Percent(n)),
        name => unit(name).map(|size| Size::Units(n * size)),
    }
}

/// A length attribute, or nothing when it is absent or `auto`.
fn length(
    e: &Element,
    name: &str,
    side: Side,
    view: Option<Viewport>,
) -> EngineResult<Option<f64>> {
    let raw = trimmed(e.text(name));
    if raw.is_empty() || raw == "auto" {
        return Ok(None);
    }
    match (measure(raw), view) {
        (Some(Size::Units(value)), _) => Ok(Some(value)),
        (Some(Size::Percent(value)), Some(view)) => {
            Ok(Some(value / 100.0 * percent_of(view, side)))
        }
        (Some(Size::Percent(_)), None) => invalid(&format!(
            "pattern: the SVG has {name}=\"{raw}\" on a <{}>, and its <svg> has neither a \
             viewBox nor a width and height to take it from",
            e.name
        )),
        (None, _) => invalid(&format!(
            "pattern: the SVG has {name}=\"{raw}\" on a <{}>, which is not a size that can be \
             read. Write a plain number",
            e.name
        )),
    }
}

fn length_or_0(e: &Element, name: &str, side: Side, view: Option<Viewport>) -> EngineResult<f64> {
    Ok(length(e, name, side, view)?.unwrap_or(0.0))
}

/// The four numbers of a `viewBox`, or nothing when there is none or it has no
/// size.
fn view_box(e: &Element) -> EngineResult<Option<[f64; 4]>> {
    let raw = e.text("viewbox");
    if trimmed(raw).is_empty() {
        return Ok(None);
    }
    let mut r = SvgNumbers::new(raw, "viewBox");
    r.space();
    let mut numbers = [0.0; 4];
    for (k, n) in numbers.iter_mut().enumerate() {
        if k > 0 {
            r.comma();
        }
        *n = r.number()?;
    }
    r.space();
    if !r.done() {
        return r.broken(r.at);
    }
    Ok(Some(numbers).filter(|n| n[2] > 0.0 && n[3] > 0.0))
}

/// What the outermost `<svg>` measures. Its own scale is left out: `y_range` sets
/// the scale.
fn canvas_of(e: &Element) -> EngineResult<Option<Viewport>> {
    if let Some([_, _, width, height]) = view_box(e)? {
        return Ok(Some([width, height]));
    }
    let sizes = (
        measure(trimmed(e.text("width"))),
        measure(trimmed(e.text("height"))),
    );
    Ok(match sizes {
        (Some(Size::Units(width)), Some(Size::Units(height))) => Some([width, height]),
        _ => None,
    })
}

/// A `viewBox` fitted into the place its element is given.
fn fit(e: &Element, view_box: [f64; 4], width: f64, height: f64) -> Matrix {
    let how = e.text("preserveaspectratio").to_ascii_lowercase();
    let [x, y, box_w, box_h] = view_box;
    let mut sx = width / box_w;
    let mut sy = height / box_h;
    if !how.contains("none") {
        sx = if how.contains("slice") {
            sx.max(sy)
        } else {
            sx.min(sy)
        };
        sy = sx;
    }
    let place = |low: &str, high: &str| {
        if how.contains(low) {
            0.0
        } else if how.contains(high) {
            1.0
        } else {
            0.5
        }
    };
    let tx = (width - sx * box_w) * place("xmin", "xmax") - sx * x;
    let ty = (height - sy * box_h) * place("ymin", "ymax") - sy * y;
    [sx, 0.0, 0.0, sy, tx, ty]
}

// ── shapes ──────────────────────────────────────────────────────────────────

/// A `<rect>` as the closed outline it draws. `rx`/`ry` round the corners the
/// way the SVG spec says (a missing one copies the other; both clamp to half a
/// side), and each rounded corner is the same elliptical arc the path reader
/// follows, so a Figma rounded card reads as drawn rather than as a sharp box.
fn rect(e: &Element, view: Option<Viewport>) -> EngineResult<Option<SvgCurve>> {
    let whole = |name| trimmed(e.text(name)) == "100%";
    if view.is_none() && whole("width") && whole("height") {
        // The whole canvas, whatever its size: a background, and nothing to
        // measure.
        return Ok(None);
    }
    let x = length_or_0(e, "x", Side::Width, view)?;
    let y = length_or_0(e, "y", Side::Height, view)?;
    let w = length_or_0(e, "width", Side::Width, view)?;
    let h = length_or_0(e, "height", Side::Height, view)?;
    if w <= 0.0 || h <= 0.0 {
        return Ok(None);
    }
    let given_rx = length(e, "rx", Side::Width, view)?;
    let given_ry = length(e, "ry", Side::Height, view)?;
    let rx = given_rx.or(given_ry).unwrap_or(0.0);
    let ry = given_ry.unwrap_or(rx);
    let rx = rx.max(0.0).min(w / 2.0);
    let ry = ry.max(0.0).min(h / 2.0);
    let corners = vec![[x, y], [x + w, y], [x + w, y + h], [x, y + h], [x, y]];
    let mut points = corners.clone();
    if rx != 0.0 && ry != 0.0 {
        points = vec![[x + rx, y]];
        let arc_to = |out: &mut Vec<Pt>, to: Pt| {
            let from = *out.last().unwrap_or(&to);
            out.extend(arc(from, rx, ry, 0.0, false, true, to));
        };
        points.push([x + w - rx, y]);
        arc_to(&mut points, [x + w, y + ry]);
        points.push([x + w, y + h - ry]);
        arc_to(&mut points, [x + w - rx, y + h]);
        points.push([x + rx, y + h]);
        arc_to(&mut points, [x, y + h - ry]);
        points.push([x, y + ry]);
        arc_to(&mut points, [x + rx, y]);
    }
    Ok(Some(SvgCurve {
        points,
        primitive: true,
        corners: Some(corners),
    }))
}

/// A `<circle>`/`<ellipse>` as a closed curve: two half-turns of the same
/// endpoint-parametrized arc the path reader uses.
fn ellipse(e: &Element, view: Option<Viewport>) -> EngineResult<Option<SvgCurve>> {
    let cx = length_or_0(e, "cx", Side::Width, view)?;
    let cy = length_or_0(e, "cy", Side::Height, view)?;
    let (given_rx, given_ry) = if e.name == "circle" {
        let r = length(e, "r", Side::Both, view)?;
        (r, r)
    } else {
        (
            length(e, "rx", Side::Width, view)?,
            length(e, "ry", Side::Height, view)?,
        )
    };
    let rx = given_rx.or(given_ry).unwrap_or(0.0);
    let ry = given_ry.unwrap_or(rx);
    if rx <= 0.0 || ry <= 0.0 {
        return Ok(None);
    }
    let west = [cx - rx, cy];
    let east = [cx + rx, cy];
    let mut points = vec![west];
    points.extend(arc(west, rx, ry, 0.0, false, true, east));
    points.extend(arc(east, rx, ry, 0.0, false, true, west));
    Ok(Some(SvgCurve {
        points,
        primitive: true,
        corners: None,
    }))
}

/// `points="x,y x,y"` of a polyline or a polygon, as pairs.
fn read_points(raw: &str) -> EngineResult<Vec<Pt>> {
    let mut r = SvgNumbers::new(raw, "list of points");
    let mut out = Vec::new();
    r.space();
    while !r.done() {
        let x = r.number()?;
        r.comma();
        out.push([x, r.number()?]);
        if r.comma() && r.done() {
            return r.broken(r.at);
        }
    }
    Ok(out)
}

/// The curves of one shape, in its own units.
fn curves_of(e: &Element, view: Option<Viewport>) -> EngineResult<Vec<SvgCurve>> {
    let lines = match e.name.as_str() {
        "path" => {
            let d = e.text("d");
            if trimmed(d) == "none" {
                Vec::new()
            } else {
                flatten_path(d)?
            }
        }
        "polyline" => vec![read_points(e.text("points"))?],
        "polygon" => {
            let mut points = read_points(e.text("points"))?;
            points.extend(points.first().copied());
            vec![points]
        }
        "line" => {
            let x1 = length_or_0(e, "x1", Side::Width, view)?;
            let y1 = length_or_0(e, "y1", Side::Height, view)?;
            let x2 = length_or_0(e, "x2", Side::Width, view)?;
            let y2 = length_or_0(e, "y2", Side::Height, view)?;
            vec![vec![[x1, y1], [x2, y2]]]
        }
        "rect" => return Ok(rect(e, view)?.into_iter().collect()),
        _ => return Ok(ellipse(e, view)?.into_iter().collect()),
    };
    Ok(lines
        .into_iter()
        .map(|points| SvgCurve {
            points,
            primitive: false,
            corners: None,
        })
        .collect())
}

// ── drawing ─────────────────────────────────────────────────────────────────

/// The walk over the document, and the curves met on the way.
struct Drawing<'a> {
    doc: &'a Document<'a>,
    found: Vec<SvgCurve>,
    /// The targets of the `<use>` being drawn: one that draws itself is not
    /// followed.
    using: Vec<usize>,
}

impl<'a> Drawing<'a> {
    fn is_drawn(&self, e: &Element) -> bool {
        self.doc.prefixes.contains(&e.prefix) && property(e, "display") != "none"
    }

    fn draw(
        &mut self,
        at: usize,
        outer: Matrix,
        view: Option<Viewport>,
        shown: bool,
    ) -> EngineResult<()> {
        let e: &'a Element<'a> = &self.doc.elements[at];
        if !self.is_drawn(e) {
            return Ok(());
        }
        let seen = match property(e, "visibility").as_str() {
            "visible" => true,
            "hidden" | "collapse" => false,
            _ => shown,
        };
        let m = multiply(outer, parse_transform(e.text("transform"))?);
        match e.name.as_str() {
            "g" | "a" => {
                for &child in &e.children {
                    self.draw(child, m, view, seen)?;
                }
            }
            "svg" => self.draw_svg(at, m, view, seen, None)?,
            "switch" => {
                // One of its children is drawn: the first that asks for no
                // extension.
                let first = e.children.iter().find(|&&child| {
                    let attrs = &self.doc.elements[child].attrs;
                    !attrs.contains_key("requiredextensions")
                });
                if let Some(&child) = first {
                    self.draw(child, m, view, seen)?;
                }
            }
            "use" => self.draw_use(e, m, view, seen)?,
            name if seen && LEAVES.contains(&name) => {
                let placed =
                    |points: Vec<Pt>| -> Vec<Pt> { points.iter().map(|p| apply(m, *p)).collect() };
                for curve in curves_of(e, view)? {
                    if curve.points.len() >= 2 {
                        self.found.push(SvgCurve {
                            points: placed(curve.points),
                            primitive: curve.primitive,
                            corners: curve.corners.map(placed),
                        });
                    }
                }
            }
            _ => {}
        }
        Ok(())
    }

    fn draw_use(
        &mut self,
        e: &'a Element<'a>,
        m: Matrix,
        view: Option<Viewport>,
        seen: bool,
    ) -> EngineResult<()> {
        let href = e.attrs.get("href").or_else(|| e.attrs.get("xlink:href"));
        let id = href.and_then(|href| trimmed(href).strip_prefix('#'));
        let Some(&at) = id.and_then(|id| self.doc.ids.get(id)) else {
            return Ok(());
        };
        if self.using.contains(&at) {
            return Ok(());
        }
        let x = length_or_0(e, "x", Side::Width, view)?;
        let y = length_or_0(e, "y", Side::Height, view)?;
        let m = multiply(m, [1.0, 0.0, 0.0, 1.0, x, y]);
        let target = &self.doc.elements[at];
        self.using.push(at);
        if matches!(target.name.as_str(), "symbol" | "svg") {
            if self.is_drawn(target) {
                let own = parse_transform(target.text("transform"))?;
                self.draw_svg(at, multiply(m, own), view, seen, Some(e))?;
            }
        } else {
            self.draw(at, m, view, seen)?;
        }
        self.using.pop();
        Ok(())
    }

    /// What an `<svg>` or a drawn `<symbol>` holds; `used` is the element that
    /// draws it.
    fn draw_svg(
        &mut self,
        at: usize,
        mut m: Matrix,
        view: Option<Viewport>,
        shown: bool,
        used: Option<&Element>,
    ) -> EngineResult<()> {
        let e: &'a Element<'a> = &self.doc.elements[at];
        let own = if used.is_none() && self.doc.elements[0].children.contains(&at) {
            canvas_of(e)?
        } else {
            if e.name == "svg" {
                let x = length_or_0(e, "x", Side::Width, view)?;
                let y = length_or_0(e, "y", Side::Height, view)?;
                m = multiply(m, [1.0, 0.0, 0.0, 1.0, x, y]);
            }
            let place = |name: &str, side: Side| -> EngineResult<Option<f64>> {
                let given = match used {
                    Some(used) => length(used, name, side, view)?,
                    None => None,
                };
                match given {
                    Some(given) => Ok(Some(given)),
                    None => length(e, name, side, view),
                }
            };
            let width = place("width", Side::Width)?.or(view.map(|v| v[0]));
            let height = place("height", Side::Height)?.or(view.map(|v| v[1]));
            match view_box(e)? {
                Some(b) => {
                    let inner = fit(e, b, width.unwrap_or(b[2]), height.unwrap_or(b[3]));
                    m = multiply(m, inner);
                    Some([b[2], b[3]])
                }
                None => width.zip(height).map(|(width, height)| [width, height]),
            }
        };
        for &child in &e.children {
            self.draw(child, m, own, shown)?;
        }
        Ok(())
    }
}

/// Every curve the file draws, in the order it draws them.
pub fn curves(svg: &str) -> EngineResult<Vec<SvgCurve>> {
    let doc = parse(svg);
    let mut drawing = Drawing {
        doc: &doc,
        found: Vec::new(),
        using: Vec::new(),
    };
    for &e in &doc.elements[0].children {
        drawing.draw(e, IDENTITY, None, true)?;
    }
    Ok(drawing.found)
}
