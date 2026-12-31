package io.github.nickliapin.tdc.pattern;

import io.github.nickliapin.tdc.pattern.SvgPath.Matrix;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * The shapes an SVG file draws.
 *
 * <p>What a browser would not draw is not read: comments, a shape that only stands in {@code
 * <defs>}, {@code <clipPath>}, {@code <marker>} or {@code <symbol>}, and what {@code display} or
 * {@code visibility} hides. A shape that {@code <use>} draws is read where it is drawn. Colours,
 * opacity and line widths are not looked at, and neither is a style sheet inside the file.
 */
final class SvgDocument {

  /**
   * One curve found in the document, already in user space.
   *
   * @param primitive a shape PRIMITIVE — {@code <rect>}, {@code <circle>}, {@code <ellipse>} —
   *     rather than a drawn curve. In a chart export these are frames, backgrounds and dots on the
   *     line.
   * @param corners the four corners of a {@code <rect>}, however round it draws them; null for
   *     everything else
   */
  record Curve(List<double[]> points, boolean primitive, List<double[]> corners) {}

  /** An element: its name without the prefix, in lower case, and what it holds. */
  private record Element(
      String name, String prefix, Map<String, String> attrs, List<Element> children) {

    /** The attribute's text, or an empty one. */
    String text(String attribute) {
      return attrs.getOrDefault(attribute, "");
    }
  }

  /** What a length in {@code %} is measured against. */
  private record Viewport(double width, double height) {}

  private enum Side {
    WIDTH,
    HEIGHT,
    BOTH
  }

  /** A number, and whether it is a share in {@code %}. */
  private record Size(double value, boolean percent) {}

  private static final String NAMESPACE = "http://www.w3.org/2000/svg";

  /** Elements that hold no shapes, so one left without its closing tag swallows nothing. */
  private static final Set<String> LEAVES =
      Set.of("path", "polyline", "polygon", "line", "rect", "circle", "ellipse", "use");

  private static final Pattern ENTITY = Pattern.compile("&(#[0-9]+|#x[0-9A-Fa-f]+|[a-z]+);");
  private static final Map<String, String> NAMED =
      Map.of("lt", "<", "gt", ">", "amp", "&", "quot", "\"", "apos", "'");

  /** One unit in the units of the drawing, at the 96 to an inch that CSS fixes. */
  private static final Map<String, Double> UNITS =
      Map.of(
          "", 1.0,
          "px", 1.0,
          "in", 96.0,
          "cm", 96 / 2.54,
          "mm", 96 / 25.4,
          "q", 96 / 101.6,
          "pt", 96.0 / 72,
          "pc", 16.0);

  private final Element root = new Element("g", "", Map.of(), new ArrayList<>());
  private final Map<String, Element> ids = new HashMap<>();

  /** The prefixes that stand for SVG itself: {@code <svg:path>}. */
  private final Set<String> prefixes = new HashSet<>(Set.of("", "svg"));

  private final List<Curve> found = new ArrayList<>();

  /** The targets of the {@code <use>} being drawn: one that draws itself is not followed. */
  private final List<Element> using = new ArrayList<>();

  private SvgDocument() {}

  /** Every curve the file draws, in the order it draws them. */
  static List<Curve> curves(String svg) {
    SvgDocument doc = new SvgDocument();
    doc.parse(svg);
    for (Element e : doc.root.children()) {
      doc.draw(e, SvgPath.IDENTITY, null, true);
    }
    return doc.found;
  }

  // ── reading ──────────────────────────────────────────────────────────────────────────────

  /** A–Z only: the same in every implementation, whatever the locale. */
  private static String lower(String s) {
    StringBuilder out = new StringBuilder(s);
    for (int i = 0; i < out.length(); i++) {
      char c = out.charAt(i);
      if (c >= 'A' && c <= 'Z') {
        out.setCharAt(i, (char) (c + 32));
      }
    }
    return out.toString();
  }

  /** {@code &#10;} and its like, which an editor writes for the line breaks in a long path. */
  private static String decode(String raw) {
    if (raw.indexOf('&') < 0) {
      return raw;
    }
    return ENTITY
        .matcher(raw)
        .replaceAll(hit -> Matcher.quoteReplacement(character(hit.group(1), hit.group())));
  }

  private static String character(String name, String whole) {
    if (!name.startsWith("#")) {
      return NAMED.getOrDefault(name, whole);
    }
    boolean hex = name.charAt(1) == 'x';
    String digits = name.substring(hex ? 2 : 1);
    int from = 0;
    while (from < digits.length() - 1 && digits.charAt(from) == '0') {
      from++;
    }
    // Three digits hold everything below 128, and a longer number is not worth reading.
    int code =
        digits.length() - from > 3 ? 128 : Integer.parseInt(digits.substring(from), hex ? 16 : 10);
    return code < 128 ? String.valueOf((char) code) : whole;
  }

  /** The position after {@code mark}, or the end of the text. */
  private static int past(String svg, String mark, int from) {
    int at = svg.indexOf(mark, from);
    return at < 0 ? svg.length() : at + mark.length();
  }

  private static boolean endsName(char c) {
    return SvgNumbers.isSpace(c) || c == '/' || c == '>';
  }

  /** A hand-rolled reader, not a full XML parser: names, attributes and nesting are all it needs. */
  private void parse(String svg) {
    List<Element> open = new ArrayList<>();
    open.add(root);
    int size = svg.length();
    int i = 0;
    while (true) {
      i = svg.indexOf('<', i);
      if (i < 0 || i + 1 >= size) {
        break;
      }
      if (svg.startsWith("<!--", i)) {
        i = past(svg, "-->", i + 4);
        continue;
      }
      if (svg.startsWith("<![CDATA[", i)) {
        i = past(svg, "]]>", i + 9);
        continue;
      }
      if (svg.startsWith("<!", i)) {
        // A DOCTYPE, which may hold declarations of its own between square brackets.
        int end = past(svg, ">", i);
        int inner = svg.indexOf('[', i);
        i = inner >= 0 && inner < end ? past(svg, ">", past(svg, "]", inner)) : end;
        continue;
      }
      if (svg.startsWith("<?", i)) {
        i = past(svg, "?>", i + 2);
        continue;
      }
      boolean closing = svg.charAt(i + 1) == '/';
      int from = closing ? i + 2 : i + 1;
      if (from >= size || !(svg.charAt(from) == '_' || SvgNumbers.isLetter(svg.charAt(from)))) {
        i++;
        continue;
      }
      int at = from;
      while (at < size && !endsName(svg.charAt(at))) {
        at++;
      }
      String full = svg.substring(from, at);
      int colon = full.indexOf(':');
      String name = lower(full.substring(colon + 1));
      String prefix = colon < 0 ? "" : full.substring(0, colon);

      if (closing) {
        int k = open.size() - 1;
        while (k > 0 && !(open.get(k).name().equals(name) && open.get(k).prefix().equals(prefix))) {
          k--;
        }
        if (k > 0) {
          open.subList(k, open.size()).clear();
        }
        i = past(svg, ">", at);
        continue;
      }

      Map<String, String> attrs = new HashMap<>();
      boolean selfClosing = false;
      while (at < size && svg.charAt(at) != '>') {
        char c = svg.charAt(at);
        if (SvgNumbers.isSpace(c) || c == '/' || c == '=') {
          selfClosing = c == '/';
          at++;
          continue;
        }
        selfClosing = false;
        int nameFrom = at;
        while (at < size && !endsName(svg.charAt(at)) && svg.charAt(at) != '=') {
          at++;
        }
        String key = svg.substring(nameFrom, at);
        at = skipSpaces(svg, at);
        if (at >= size || svg.charAt(at) != '=') {
          continue;
        }
        at = skipSpaces(svg, at + 1);
        if (at >= size || (svg.charAt(at) != '"' && svg.charAt(at) != '\'')) {
          continue;
        }
        int valueFrom = at + 1;
        at = past(svg, svg.substring(at, valueFrom), valueFrom);
        // A value nothing closes runs to the end of the text, and its element is dropped below.
        String value = decode(svg.substring(valueFrom, Math.max(valueFrom, at - 1)));
        if (key.startsWith("xmlns:") && value.equals(NAMESPACE)) {
          prefixes.add(key.substring(6));
        }
        attrs.putIfAbsent(lower(key), value);
      }
      if (at >= size) {
        break;
      }
      i = at + 1;

      Element element = new Element(name, prefix, attrs, new ArrayList<>());
      open.get(open.size() - 1).children().add(element);
      if (attrs.containsKey("id")) {
        ids.putIfAbsent(attrs.get("id"), element);
      }
      if (!selfClosing && !LEAVES.contains(name)) {
        open.add(element);
      }
    }
  }

  private static int skipSpaces(String svg, int from) {
    int at = from;
    while (at < svg.length() && SvgNumbers.isSpace(svg.charAt(at))) {
      at++;
    }
    return at;
  }

  // ── attributes ───────────────────────────────────────────────────────────────────────────

  /** {@code display} and its like: the declaration in {@code style=} wins over the attribute. */
  private static String property(Element e, String name) {
    String value = e.text(name);
    for (String declaration : e.text("style").split(";")) {
      int colon = declaration.indexOf(':');
      if (colon > 0 && lower(SvgNumbers.trimmed(declaration.substring(0, colon))).equals(name)) {
        int important = declaration.indexOf('!', colon);
        value = declaration.substring(colon + 1, important < 0 ? declaration.length() : important);
      }
    }
    return lower(SvgNumbers.trimmed(value));
  }

  private static double percentOf(Viewport view, Side side) {
    return switch (side) {
      case WIDTH -> view.width();
      case HEIGHT -> view.height();
      case BOTH ->
          Math.sqrt((view.width() * view.width() + view.height() * view.height()) / 2);
    };
  }

  /** A number and its unit, or null when the text is not a length this can read. */
  private static Size measure(String raw) {
    SvgNumbers r = new SvgNumbers(raw, "size");
    Double n = r.tryNumber();
    if (n == null) {
      return null;
    }
    String unit = lower(raw.substring(r.at()));
    if (unit.equals("%")) {
      return new Size(n, true);
    }
    Double size = UNITS.get(unit);
    return size == null ? null : new Size(n * size, false);
  }

  /** A length attribute, or null when it is absent or {@code auto}. */
  private static Double length(Element e, String name, Side side, Viewport view) {
    String raw = SvgNumbers.trimmed(e.text(name));
    if (raw.isEmpty() || raw.equals("auto")) {
      return null;
    }
    Size size = measure(raw);
    String where = "pattern: the SVG has " + name + "=\"" + raw + "\" on a <" + e.name() + ">, ";
    if (size == null) {
      throw new IllegalArgumentException(
          where + "which is not a size that can be read. Write a plain number");
    }
    if (!size.percent()) {
      return size.value();
    }
    if (view == null) {
      throw new IllegalArgumentException(
          where
              + "and its <svg> has neither a viewBox nor a width and height to take it from");
    }
    return size.value() / 100 * percentOf(view, side);
  }

  private static double lengthOr0(Element e, String name, Side side, Viewport view) {
    Double value = length(e, name, side, view);
    return value == null ? 0 : value;
  }

  /** The four numbers of a {@code viewBox}, or null when there is none or it has no size. */
  private static double[] viewBox(Element e) {
    String raw = e.text("viewbox");
    if (SvgNumbers.trimmed(raw).isEmpty()) {
      return null;
    }
    SvgNumbers r = new SvgNumbers(raw, "viewBox");
    r.space();
    double[] box = new double[4];
    for (int k = 0; k < 4; k++) {
      if (k > 0) {
        r.comma();
      }
      box[k] = r.number();
    }
    r.space();
    if (!r.done()) {
      throw r.broken();
    }
    return box[2] > 0 && box[3] > 0 ? box : null;
  }

  /**
   * What the outermost {@code <svg>} measures. Its own scale is left out: {@code y_range} sets the
   * scale.
   */
  private static Viewport canvasOf(Element e) {
    double[] box = viewBox(e);
    if (box != null) {
      return new Viewport(box[2], box[3]);
    }
    Size width = measure(SvgNumbers.trimmed(e.text("width")));
    Size height = measure(SvgNumbers.trimmed(e.text("height")));
    if (width == null || height == null || width.percent() || height.percent()) {
      return null;
    }
    return new Viewport(width.value(), height.value());
  }

  // ── shapes ───────────────────────────────────────────────────────────────────────────────

  /**
   * A {@code <rect>} as the closed outline it draws. {@code rx}/{@code ry} round the corners the
   * way the SVG spec says (a missing one copies the other; both clamp to half a side), and each
   * rounded corner is the same elliptical arc the path reader follows, so a Figma rounded card
   * reads as drawn rather than as a sharp box.
   */
  private static Curve rect(Element e, Viewport view) {
    if (view == null
        && SvgNumbers.trimmed(e.text("width")).equals("100%")
        && SvgNumbers.trimmed(e.text("height")).equals("100%")) {
      // The whole canvas, whatever its size: a background, and nothing to measure.
      return null;
    }
    double x = lengthOr0(e, "x", Side.WIDTH, view);
    double y = lengthOr0(e, "y", Side.HEIGHT, view);
    double w = lengthOr0(e, "width", Side.WIDTH, view);
    double h = lengthOr0(e, "height", Side.HEIGHT, view);
    if (w <= 0 || h <= 0) {
      return null;
    }
    Double givenRx = length(e, "rx", Side.WIDTH, view);
    Double givenRy = length(e, "ry", Side.HEIGHT, view);
    double rx = givenRx != null ? givenRx : givenRy != null ? givenRy : 0.0;
    double ry = givenRy != null ? givenRy : rx;
    rx = Math.min(Math.max(rx, 0.0), w / 2);
    ry = Math.min(Math.max(ry, 0.0), h / 2);
    List<double[]> corners =
        List.of(
            new double[] {x, y},
            new double[] {x + w, y},
            new double[] {x + w, y + h},
            new double[] {x, y + h},
            new double[] {x, y});
    if (rx == 0 || ry == 0) {
      return new Curve(corners, true, corners);
    }
    List<double[]> out = new ArrayList<>();
    out.add(new double[] {x + rx, y});
    out.add(new double[] {x + w - rx, y});
    arcInto(out, rx, ry, new double[] {x + w, y + ry});
    out.add(new double[] {x + w, y + h - ry});
    arcInto(out, rx, ry, new double[] {x + w - rx, y + h});
    out.add(new double[] {x + rx, y + h});
    arcInto(out, rx, ry, new double[] {x, y + h - ry});
    out.add(new double[] {x, y + ry});
    arcInto(out, rx, ry, new double[] {x + rx, y});
    return new Curve(out, true, corners);
  }

  private static void arcInto(List<double[]> out, double rx, double ry, double[] to) {
    double[] from = out.get(out.size() - 1);
    out.addAll(SvgPath.arc(from, rx, ry, 0, false, true, to));
  }

  /**
   * A {@code <circle>}/{@code <ellipse>} as a closed curve: two half-turns of the same
   * endpoint-parametrized arc the path reader uses.
   */
  private static Curve ellipse(Element e, Viewport view) {
    double cx = lengthOr0(e, "cx", Side.WIDTH, view);
    double cy = lengthOr0(e, "cy", Side.HEIGHT, view);
    Double rx;
    Double ry;
    if (e.name().equals("circle")) {
      rx = length(e, "r", Side.BOTH, view);
      ry = rx;
    } else {
      rx = length(e, "rx", Side.WIDTH, view);
      ry = length(e, "ry", Side.HEIGHT, view);
      rx = rx == null ? ry : rx;
      ry = ry == null ? rx : ry;
    }
    if (rx == null || ry == null || rx <= 0 || ry <= 0) {
      return null;
    }
    double[] west = {cx - rx, cy};
    double[] east = {cx + rx, cy};
    List<double[]> out = new ArrayList<>();
    out.add(west);
    out.addAll(SvgPath.arc(west, rx, ry, 0, false, true, east));
    out.addAll(SvgPath.arc(east, rx, ry, 0, false, true, west));
    return new Curve(out, true, null);
  }

  /** {@code points="x,y x,y"} of a polyline or a polygon, as pairs. */
  private static List<double[]> readPoints(String raw) {
    SvgNumbers r = new SvgNumbers(raw, "list of points");
    List<double[]> out = new ArrayList<>();
    r.space();
    while (!r.done()) {
      double x = r.number();
      r.comma();
      out.add(new double[] {x, r.number()});
      if (r.comma() && r.done()) {
        throw r.broken();
      }
    }
    return out;
  }

  private static Curve drawn(List<double[]> points) {
    return new Curve(points, false, null);
  }

  /** The curves of one shape, in its own units. */
  private static List<Curve> curvesOf(Element e, Viewport view) {
    switch (e.name()) {
      case "path" -> {
        String d = e.text("d");
        List<Curve> out = new ArrayList<>();
        if (!SvgNumbers.trimmed(d).equals("none")) {
          for (List<double[]> points : SvgPath.flattenPath(d)) {
            out.add(drawn(points));
          }
        }
        return out;
      }
      case "polyline" -> {
        return List.of(drawn(readPoints(e.text("points"))));
      }
      case "polygon" -> {
        List<double[]> points = readPoints(e.text("points"));
        if (!points.isEmpty()) {
          points.add(points.get(0));
        }
        return List.of(drawn(points));
      }
      case "line" -> {
        double x1 = lengthOr0(e, "x1", Side.WIDTH, view);
        double y1 = lengthOr0(e, "y1", Side.HEIGHT, view);
        double x2 = lengthOr0(e, "x2", Side.WIDTH, view);
        double y2 = lengthOr0(e, "y2", Side.HEIGHT, view);
        return List.of(drawn(List.of(new double[] {x1, y1}, new double[] {x2, y2})));
      }
      default -> {
        Curve curve = e.name().equals("rect") ? rect(e, view) : ellipse(e, view);
        return curve == null ? List.of() : List.of(curve);
      }
    }
  }

  // ── drawing ──────────────────────────────────────────────────────────────────────────────

  private boolean isDrawn(Element e) {
    return prefixes.contains(e.prefix()) && !property(e, "display").equals("none");
  }

  private void draw(Element e, Matrix outer, Viewport view, boolean shown) {
    if (!isDrawn(e)) {
      return;
    }
    String visibility = property(e, "visibility");
    boolean seen =
        visibility.equals("visible")
            || (shown && !visibility.equals("hidden") && !visibility.equals("collapse"));
    Matrix m = SvgPath.multiply(outer, SvgPath.parseTransform(e.text("transform")));
    switch (e.name()) {
      case "g", "a" -> {
        for (Element child : e.children()) {
          draw(child, m, view, seen);
        }
      }
      case "svg" -> drawSvg(e, m, view, seen, null);
      case "switch" -> {
        // One of its children is drawn: the first that asks for no extension.
        for (Element child : e.children()) {
          if (!child.attrs().containsKey("requiredextensions")) {
            draw(child, m, view, seen);
            break;
          }
        }
      }
      case "use" -> drawUse(e, m, view, seen);
      default -> {
        if (!seen || !LEAVES.contains(e.name())) {
          return;
        }
        for (Curve curve : curvesOf(e, view)) {
          if (curve.points().size() >= 2) {
            found.add(
                new Curve(
                    placed(m, curve.points()), curve.primitive(), placed(m, curve.corners())));
          }
        }
      }
    }
  }

  private static List<double[]> placed(Matrix m, List<double[]> points) {
    if (points == null) {
      return null;
    }
    List<double[]> out = new ArrayList<>(points.size());
    for (double[] p : points) {
      out.add(SvgPath.apply(m, p));
    }
    return out;
  }

  private void drawUse(Element e, Matrix m, Viewport view, boolean seen) {
    String href = SvgNumbers.trimmed(e.attrs().getOrDefault("href", e.text("xlink:href")));
    Element target = href.startsWith("#") ? ids.get(href.substring(1)) : null;
    if (target == null) {
      return;
    }
    for (Element one : using) {
      if (one == target) {
        return;
      }
    }
    double x = lengthOr0(e, "x", Side.WIDTH, view);
    double y = lengthOr0(e, "y", Side.HEIGHT, view);
    Matrix at = SvgPath.multiply(m, new Matrix(1, 0, 0, 1, x, y));
    using.add(target);
    if (target.name().equals("symbol") || target.name().equals("svg")) {
      if (isDrawn(target)) {
        Matrix own = SvgPath.parseTransform(target.text("transform"));
        drawSvg(target, SvgPath.multiply(at, own), view, seen, e);
      }
    } else {
      draw(target, at, view, seen);
    }
    using.remove(using.size() - 1);
  }

  /** What an {@code <svg>} or a drawn {@code <symbol>} holds; {@code use} is what draws it. */
  private void drawSvg(Element e, Matrix m, Viewport view, boolean shown, Element use) {
    Matrix matrix = m;
    Viewport own;
    if (use == null && isOutermost(e)) {
      own = canvasOf(e);
    } else {
      if (e.name().equals("svg")) {
        double x = lengthOr0(e, "x", Side.WIDTH, view);
        double y = lengthOr0(e, "y", Side.HEIGHT, view);
        matrix = SvgPath.multiply(matrix, new Matrix(1, 0, 0, 1, x, y));
      }
      Double width = placeSize(e, use, "width", Side.WIDTH, view);
      Double height = placeSize(e, use, "height", Side.HEIGHT, view);
      if (view != null) {
        width = width == null ? view.width() : width;
        height = height == null ? view.height() : height;
      }
      double[] box = viewBox(e);
      if (box == null) {
        own = width == null || height == null ? null : new Viewport(width, height);
      } else {
        matrix =
            SvgPath.multiply(
                matrix, fit(e, box, width == null ? box[2] : width, height == null ? box[3] : height));
        own = new Viewport(box[2], box[3]);
      }
    }
    for (Element child : e.children()) {
      draw(child, matrix, own, shown);
    }
  }

  private boolean isOutermost(Element e) {
    for (Element one : root.children()) {
      if (one == e) {
        return true;
      }
    }
    return false;
  }

  private static Double placeSize(Element e, Element use, String name, Side side, Viewport view) {
    Double given = use == null ? null : length(use, name, side, view);
    return given == null ? length(e, name, side, view) : given;
  }

  /** A {@code viewBox} fitted into the place its element is given. */
  private static Matrix fit(Element e, double[] box, double width, double height) {
    String how = lower(e.text("preserveaspectratio"));
    double sx = width / box[2];
    double sy = height / box[3];
    if (!how.contains("none")) {
      sx = how.contains("slice") ? Math.max(sx, sy) : Math.min(sx, sy);
      sy = sx;
    }
    double tx = (width - sx * box[2]) * place(how, "xmin", "xmax") - sx * box[0];
    double ty = (height - sy * box[3]) * place(how, "ymin", "ymax") - sy * box[1];
    return new Matrix(sx, 0, 0, sy, tx, ty);
  }

  private static double place(String how, String low, String high) {
    return how.contains(low) ? 0 : how.contains(high) ? 1 : 0.5;
  }
}
