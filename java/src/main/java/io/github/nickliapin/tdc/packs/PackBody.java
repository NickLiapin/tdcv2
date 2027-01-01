package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.PairedData;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import io.github.nickliapin.tdc.parser.TdcParserFacade;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.stream.Stream;

/**
 * The body of a pack that ships a rule rather than a list, read and checked.
 *
 * <p>Two shapes: one {@code <gen>} standing alone, or local sequences and a {@code <data>} text that
 * joins them, with an optional {@code <valid>}. It is written in the language of a config and read
 * by the same parser, so a pack author needs no second dialect.
 *
 * <p>Everything a body may not say is refused here, before a run, so {@code check} and the run
 * agree. Whether the packs it draws from exist, and whether one of them leads back to this one, is a
 * question about other files: see {@link PackReach}.
 *
 * @param single the lone {@code <gen>}, or {@code null} for a composed body
 * @param inject the marker of the pack's own texts, from the {@code inject:} of its header. Never
 *     the config's: a pack is written without knowing who will draw from it.
 * @param draws every address the body draws from, each once
 * @param declaresShare the body declares a share: a {@code percent=}, or a weighted choice in an
 *     advanced_regex. A share is laid out over a whole column; asked for one row, every row takes
 *     the largest.
 * @param weightedChoice that share is a choice in an advanced_regex, which engine 1 alone keeps
 */
public record PackBody(
    Config.Gen single,
    List<Config.SequenceSpec> sequences,
    String output,
    String inject,
    TDCParser.OpenCloseElementContext validate,
    List<Draw> draws,
    boolean declaresShare,
    boolean weightedChoice) {

  /** One {@code <gen type="template">} of a body: the address as written, and its own {@code local=}. */
  record Draw(String address, String local) {}

  /** The body, or the sentence saying why it cannot be used; exactly one of the two. */
  record Read(PackBody body, String error) {}

  /**
   * What the ENGINE reads off the calling {@code <gen type="template">}, or refuses on every {@code
   * <gen>}. Anything else on it is a parameter of the pack.
   *
   * <p>One list for the three who ask: the run, which takes the rest for parameters; the validator,
   * which calls the rest a mistake unless the pack declares it; and the check below, that a pack
   * declares no parameter nobody could set. There used to be three, and they disagreed.
   */
  public static final Set<String> ENGINE_ATTRIBUTES =
      Set.of(
          "type", "value", "local", "name", "if", "comment", "anomaly", "anomaly_factor",
          "anomaly_flag", "missing", "missing_as", "missing_when", "mask", "case", "order", "cycle",
          // Several values in one row, and what is done with the list.
          "repeat", "separator", "distinct", "lengths", "accumulate",
          // Refused on every <gen>, with a note saying what was meant instead.
          "parent", "count", "flag", "phase");

  /**
   * Generator types a pack may use as its whole body.
   *
   * <p>A pack is a value, so its body may only be something that PRODUCES one on its own. What is
   * missing from this list is what makes it worth having: {@code file} would read a path relative
   * to nothing in particular, {@code http} would put a network call behind an address that looks
   * like a word list, and {@code template} alone would be another name for the pack it draws from.
   */
  private static final List<String> PRIMITIVE_TYPES =
      List.of("text", "number", "regex", "advanced_regex", "symbol", "date");

  /**
   * A counter numbers the rows of a column, and a pack knows no row: it is asked for one value at a
   * time. It printed its first number on every row, except beside a {@code percent=}, where it
   * counted.
   */
  private static final Set<String> COUNTERS = Set.of("increment", "decrement");

  /**
   * Whole-COLUMN declarations, which a pack body cannot honour.
   *
   * <p>A pack describes how to build ONE value and is asked for one per row. These two say
   * something about the column as a whole — which values may repeat across rows, and in what order
   * they come out — and answering that needs the row count and every other row, neither of which a
   * pack has. Worse, one pack can be drawn from by several sequences in one config, so there is no
   * single column for the pack to be speaking about.
   *
   * <p>{@code <distinct>} is deliberately NOT here. It reads like a sibling of {@code uniq=} and is
   * not one: it constrains fields against each other WITHIN one row, which is exactly what a pack
   * can answer on its own — and five shipped full-name packs rely on it to keep a person's two
   * surnames from coming out the same.
   */
  private static final List<String> WHOLE_COLUMN_ATTRS = List.of("uniq", "order");

  /**
   * Constructs that belong somewhere other than directly inside a {@code <sequence>}.
   *
   * <p>The same five the validator refuses in a config with TDC013, and refused here for the same
   * reason. A {@code <mix>} written inside a pack's {@code <sequence>} produced no value and no
   * complaint: the interpolation reached the output as it is written, which is the one outcome worse
   * than an error, because the run looks like it worked.
   */
  private static final List<String> MISPLACED_IN_SEQUENCE =
      List.of("mix", "switch", "case", "default", "map");

  private static final List<String> BUILTINS = List.of("_count", "_first", "_last", "_total");

  /**
   * The names that say which row it is. {@code _total} is not one of them: it is the same on every
   * row.
   *
   * <p>A pack is asked for one value at a time, so these spoke of that one value: {@code _count} was
   * 1 on every row, and beside a {@code percent=}, where the body is laid out over the column, the
   * row's number.
   */
  private static final List<String> ROW_PLACES = List.of("_count", "_first", "_last");

  static Read read(String text, String inject) {
    // Wrapped in a document before parsing, so a pack is written in the language of a config and
    // read by the same grammar.
    TdcParserFacade.Result parsed =
        TdcParserFacade.parse("<tdc><env count=\"1\">" + text + "</env></tdc>");
    if (!parsed.ok()) {
      return new Read(null, parsed.problems().get(0).message());
    }
    TDCParser.OpenCloseElementContext tdc = ConfigBuilder.findElement(parsed.tree(), "tdc");
    TDCParser.OpenCloseElementContext env =
        tdc == null ? null : ConfigBuilder.findElement(tdc.content(), "env");
    if (env == null) {
      return new Read(null, "generator body did not parse");
    }

    List<Config.SequenceSpec> sequences = ConfigBuilder.bodySequences(env);
    String output = outputOf(env);
    if (sequences.isEmpty() && output == null) {
      return readSingle(env);
    }

    String marker = inject == null ? ConfigBuilder.DEFAULT_INJECT : inject;
    String fault = faultOf(env, sequences, output, marker);
    if (fault != null) {
      return new Read(null, fault);
    }
    List<Config.Gen> gens = sequences.stream().flatMap(s -> BodyWalk.gensOf(s).stream()).toList();
    boolean weighted = gens.stream().anyMatch(PackBody::hasWeightedChoice);
    return new Read(
        new PackBody(
            null,
            sequences,
            output,
            marker,
            ConfigBuilder.findElement(env.content(), "valid"),
            gens.stream()
                .filter(gen -> gen.type().equals("template") && !gen.attr("value", "").isEmpty())
                .map(gen -> new Draw(gen.attrs().get("value"), gen.attrs().get("local")))
                .distinct()
                .toList(),
            weighted || sequences.stream().anyMatch(PackBody::declaresAShare),
            weighted),
        null);
  }

  private static Read readSingle(TDCParser.OpenCloseElementContext env) {
    List<TDCParser.AttrContext> written =
        env.content().element().stream()
            .map(ConfigBuilder::genAttrsOf)
            .filter(Objects::nonNull)
            .findFirst()
            .orElse(null);
    if (written == null) {
      return new Read(null, "generator body must contain a <gen> or <sequence>…</sequence> + <data>");
    }
    String unread = unreadTag(env, SINGLE_PARTS);
    if (unread != null) {
      return new Read(null, unread);
    }
    Map<String, String> attrs = ConfigBuilder.attributes(written);
    Config.Gen gen = new Config.Gen(attrs.getOrDefault("type", ""), attrs);
    if (gen.type().isEmpty()) {
      return new Read(null, "<gen> in a generator body is missing a \"type\" attribute");
    }
    if (COUNTERS.contains(gen.type())) {
      return new Read(null, counterRefusal(gen.type()));
    }
    if (!PRIMITIVE_TYPES.contains(gen.type())) {
      return new Read(
          null,
          "generator type \""
              + gen.type()
              + "\" is not supported as a single-<gen> body (supported: "
              + String.join(", ", PRIMITIVE_TYPES)
              + "); to reference data, use <sequence>…</sequence> + <data>");
    }
    String wholeColumn = wholeColumnOf(gen);
    if (wholeColumn != null) {
      return new Read(null, wholeColumn);
    }
    boolean weighted = hasWeightedChoice(gen);
    return new Read(
        new PackBody(
            gen, List.of(), "", ConfigBuilder.DEFAULT_INJECT, null, List.of(),
            weighted || sharesItsValues(gen), weighted),
        null);
  }

  /** Does this sequence of a body declare a share itself, wherever in it the share is written? */
  public static boolean declaresAShare(Config.SequenceSpec spec) {
    return BodyWalk.gensOf(spec).stream()
            .anyMatch(gen -> hasWeightedChoice(gen) || sharesItsValues(gen))
        || BodyWalk.mixesOf(spec).anyMatch(mix -> declared(mix.percent()));
  }

  /** The attributes of a generator that are a share of its values. */
  private static final List<String> SHARES = List.of("percent", "missing", "anomaly");

  private static boolean sharesItsValues(Config.Gen gen) {
    return SHARES.stream().anyMatch(name -> declared(gen.attrs().get(name)));
  }

  private static boolean declared(String share) {
    return share != null && !Whitespace.trim(share).isEmpty();
  }

  private static boolean hasWeightedChoice(Config.Gen gen) {
    return gen.type().equals("advanced_regex")
        && AdvancedRegexGen.hasWeightedChoice(gen.attr("value", ""));
  }

  private static String outputOf(TDCParser.OpenCloseElementContext env) {
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.DataElementContext data = child.dataElement();
      if (data != null) {
        return data instanceof TDCParser.DataWithBodyContext body
            ? PairedData.restore(body.dataContent().getText())
            : "";
      }
    }
    return null;
  }

  /** The first thing wrong with a composed body, in the order the reference asks. */
  private static String faultOf(
      TDCParser.OpenCloseElementContext env,
      List<Config.SequenceSpec> sequences,
      String output,
      String inject) {
    if (output == null) {
      return "a composed generator needs a <data>…</data> output template";
    }
    String badInject = Interpolate.injectFault(inject);
    if (badInject != null) {
      return badInject;
    }
    String unread = unreadTag(env, COMPOSED_PARTS);
    if (unread != null) {
      return unread;
    }
    List<TDCParser.OpenCloseElementContext> tags =
        env.content().element().stream()
            .map(TDCParser.ElementContext::openCloseElement)
            .filter(open -> open != null && "sequence".equals(open.name.getText()))
            .toList();
    return Stream.<Stream<String>>of(
            tags.stream().map(PackBody::misplacedIn),
            tags.stream().map(PackBody::wholeColumnOf),
            sequences.stream().flatMap(s -> BodyWalk.gensOf(s).stream()).map(PackBody::wholeColumnOf),
            tags.stream().map(PackBody::unreachableParameter),
            sequences.stream().flatMap(s -> BodyWalk.gensOf(s).stream()).map(PackBody::disallowed),
            Stream.of(1).map(any -> rowPlace(env, sequences, output, inject)),
            Stream.of(1).map(any -> undeclaredName(sequences, output, inject)))
        .flatMap(sentences -> sentences)
        .filter(Objects::nonNull)
        .findFirst()
        .orElse(null);
  }

  /** The tags a body is made of, and whether each may stand in it more than once. */
  private static final Map<String, Boolean> SINGLE_PARTS = Map.of("gen", false);

  private static final Map<String, Boolean> COMPOSED_PARTS =
      Map.of("sequence", true, "mix", true, "switch", true, "data", false, "valid", false);

  private static String tagName(TDCParser.ElementContext child) {
    if (child.mapElement() != null) {
      return "map";
    }
    if (child.dataElement() != null) {
      return "data";
    }
    if (child.openCloseElement() != null) {
      return child.openCloseElement().name.getText();
    }
    return child.selfClosingElement() == null ? null : child.selfClosingElement().name.getText();
  }

  /**
   * A tag at the top of the body that nothing reads: a second {@code <data>}, a {@code <block>}, a
   * misspelt one.
   *
   * <p>Such a tag was dropped without a word, and so was the first of two sequences with one name:
   * a pack is read by people who did not write it, and what it leaves out they cannot see.
   */
  private static String unreadTag(
      TDCParser.OpenCloseElementContext env, Map<String, Boolean> parts) {
    Set<String> seen = new HashSet<>();
    Set<String> declared = new HashSet<>();
    for (TDCParser.ElementContext child : env.content().element()) {
      String tag = tagName(child);
      if (tag == null) {
        continue;
      }
      Boolean many = parts.get(tag);
      if (many == null) {
        return "generator body has <"
            + tag
            + "> at its top level, where nothing reads it. A body is one <gen>, or <sequence>,"
            + " <mix> and <switch> tags with one <data> and at most one <valid>.";
      }
      if (!many) {
        if (!seen.add(tag)) {
          return "generator body has a second <" + tag + ">, and only the first is read. Write one.";
        }
        continue;
      }
      String name =
          ConfigBuilder.attributes(
                  child.openCloseElement() == null
                      ? child.selfClosingElement().attr()
                      : child.openCloseElement().attr())
              .get("name");
      if (name != null && !name.isEmpty() && !declared.add(name)) {
        return "generator body declares \""
            + name
            + "\" twice, and only the last is read. Rename one.";
      }
    }
    return null;
  }

  private static String misplacedIn(TDCParser.OpenCloseElementContext sequence) {
    for (TDCParser.ElementContext child : sequence.content().element()) {
      String name = tagName(child);
      if (name != null && MISPLACED_IN_SEQUENCE.contains(name)) {
        return "generator has <"
            + name
            + "> directly inside <sequence>, which is not allowed. A <mix> or <switch> is a named"
            + " construct of its own — declare it beside the sequences in the pack body and reach it"
            + " as ${{Name}}.";
      }
    }
    return null;
  }

  private static String wholeColumn(Map<String, String> attrs, String where) {
    for (String attr : WHOLE_COLUMN_ATTRS) {
      String value = attrs.get(attr);
      if (value != null && !Whitespace.trim(value).isEmpty()) {
        return "generator declares "
            + attr
            + "= on "
            + where
            + ", which a pack cannot honour: a pack builds ONE value and is asked for one per row,"
            + " while "
            + attr
            + "= is a property of the whole column. Declare it on the sequence in the config that"
            + " draws from this pack instead.";
      }
    }
    return null;
  }

  private static String wholeColumnOf(TDCParser.OpenCloseElementContext sequence) {
    Map<String, String> attrs = ConfigBuilder.attributes(sequence.attr());
    String name = attrs.get("name");
    return wholeColumn(attrs, name == null ? "<sequence>" : "<sequence name=\"" + name + "\">");
  }

  /** The same two written on a {@code <gen>}, where they were accepted and did nothing. */
  private static String wholeColumnOf(Config.Gen gen) {
    String name = gen.attrs().get("name");
    return wholeColumn(gen.attrs(), name == null ? "<gen>" : "<gen name=\"" + name + "\">");
  }

  /**
   * A pack sequence whose name the engine takes for itself, so no caller can set it.
   *
   * <p>Measured before this was added: 34 shipped packs were in that state, including {@code
   * common.internet.email}, whose documented {@code local=} chose a LOCALE instead of the address's
   * local part.
   */
  private static String unreachableParameter(TDCParser.OpenCloseElementContext sequence) {
    String name = ConfigBuilder.attributes(sequence.attr()).get("name");
    return name == null || !ENGINE_ATTRIBUTES.contains(name)
        ? null
        : "generator declares <sequence name=\""
            + name
            + "\">, and \""
            + name
            + "\" is read by the engine off the calling <gen> before this pack runs, so no caller"
            + " can ever set it. Rename the sequence: a pack's parameters are its sequence names,"
            + " and this one is taken.";
  }

  private static String counterRefusal(String type) {
    return "generator uses <gen type=\""
        + type
        + "\">, which a pack cannot honour: a pack builds ONE value and is asked for one per row,"
        + " while a counter numbers the rows of a column. Declare it on a sequence in the config"
        + " that draws from this pack instead.";
  }

  private static String disallowed(Config.Gen gen) {
    if (COUNTERS.contains(gen.type())) {
      return counterRefusal(gen.type());
    }
    return gen.type().equals("template") || PRIMITIVE_TYPES.contains(gen.type())
        ? null
        : "generator uses <gen type=\""
            + gen.type()
            + "\"> which is not allowed inside a pack generator";
  }

  private static String rowPlace(
      TDCParser.OpenCloseElementContext env,
      List<Config.SequenceSpec> sequences,
      String output,
      String inject) {
    TDCParser.OpenCloseElementContext guard = ConfigBuilder.findElement(env.content(), "valid");
    List<String> texts = new ArrayList<>(guard == null ? List.of() : BodyWalk.fieldNamesIn(guard));
    sequences.forEach(spec -> texts.addAll(BodyWalk.columnTextsOf(spec)));
    Stream.concat(sequences.stream().flatMap(BodyWalk::caseTextsOf), Stream.of(output))
        .forEach(text -> texts.addAll(Interpolate.namesIn(text, inject)));
    return ROW_PLACES.stream()
        .filter(name -> texts.stream().anyMatch(text -> BodyWalk.mentions(text, name)))
        .findFirst()
        .map(
            name ->
                "generator reads "
                    + name
                    + ", which a pack cannot honour: a pack builds ONE value and is asked for one per"
                    + " row, while "
                    + name
                    + " says which row of the run it is. Read it in the config that draws from this"
                    + " pack instead.")
        .orElse(null);
  }

  /**
   * A reference that names no sequence of the pack.
   *
   * <p>It was printed as it is written, on every row, with exit 0. A config's own {@code <data>}
   * has been refused for it for long (TDC193); a pack is read by people who did not write it, so it
   * is worse there. A caller cannot supply the name either: a parameter replaces a sequence the pack
   * declares.
   */
  private static String undeclaredName(
      List<Config.SequenceSpec> sequences, String output, String inject) {
    BodyWalk.Names names = BodyWalk.namesOf(sequences);
    List<String> texts = new ArrayList<>(sequences.stream().flatMap(BodyWalk::caseTextsOf).toList());
    texts.add(output);
    String name =
        texts.stream()
            .flatMap(text -> Interpolate.namesIn(text, inject).stream())
            .filter(n -> !n.isEmpty() && !names.known().contains(n) && !BUILTINS.contains(n))
            .findFirst()
            .orElse(null);
    if (name == null) {
      return null;
    }
    int hole = inject.lastIndexOf('%', inject.length() - 2);
    String shown = inject.substring(0, hole) + name + inject.substring(hole + 1);
    List<String> fields = names.valueless().get(name);
    return fields != null
        ? "<data> prints "
            + shown
            + ", and \""
            + name
            + "\" has fields but no value of its own — it would be printed literally. Its fields: "
            + String.join(", ", fields.stream().map(field -> name + "." + field).toList())
            + "."
        : "<data> prints "
            + shown
            + ", and the pack declares no sequence \""
            + name
            + "\" — it would be printed literally. Declare it in the pack, or give the header"
            + " another inject: if the text itself is wanted.";
  }
}
