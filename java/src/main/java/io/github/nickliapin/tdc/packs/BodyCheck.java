package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.errors.Diagnostic;
import io.github.nickliapin.tdc.parser.TdcParserFacade;
import io.github.nickliapin.tdc.validator.Validator;
import java.util.Comparator;
import java.util.Set;

/**
 * A pack body held to the rules of a config.
 *
 * <p>A body is read by the same engine as the {@code <env>} of a config, and a mistake in it costs
 * the same: {@code lenght="4"} was dropped without a word, and {@code value="9..x"} stopped the run
 * with a message that did not say which file to open. So the body is checked as the config it would
 * be.
 */
final class BodyCheck {

  private BodyCheck() {}

  /** A body is not a whole config, and these say only that. */
  private static final Set<String> NOT_ABOUT_A_BODY =
      Set.of(
          "<data> is not allowed directly inside <env>", "unknown child of <env>: \"<valid>\"");

  /** What a pack draws from is followed by {@link PackReach}, which names the chain of packs. */
  private static final Set<String> ABOUT_ANOTHER_PACK = Set.of("TDC071", "TDC170", "TDC217");

  /** The first thing a config with this body in it would be refused for, or {@code null}. */
  static String fault(DataPacks packs, DataPacks.Entry entry, String locale) {
    PackBody body = entry.body();
    if (body == null) {
      return null;
    }
    String config =
        body.single() != null
            ? "<env count=\"1\"><sequence name=\"value\">"
                + entry.generator()
                + "</sequence></env>"
                + block("")
            : "<env count=\"1\" inject="
                + quoted(body.inject())
                + ">"
                + entry.generator()
                + "</env>"
                + block(body.output());
    return Validator.validate(
            TdcParserFacade.parse("<tdc>" + config + "</tdc>").tree(),
            null,
            packs,
            null,
            locale,
            null)
        .stream()
        .filter(d -> d.severity() == Diagnostic.Severity.ERROR)
        .filter(d -> !ABOUT_ANOTHER_PACK.contains(d.code()))
        .filter(d -> !NOT_ABOUT_A_BODY.contains(d.message()))
        .min(Comparator.comparingInt(Diagnostic::line).thenComparingInt(Diagnostic::column))
        .map(
            d ->
                "generator \"" + entry.address() + "\" (" + entry.file() + "): " + d.message()
                    + (d.suggestion() == null || d.suggestion().isEmpty()
                        ? ""
                        : ": " + d.suggestion()))
        .orElse(null);
  }

  private static String block(String output) {
    return "<block><line><data>" + output + "</data></line></block>";
  }

  private static String quoted(String text) {
    return text.contains("\"") ? "'" + text + "'" : "\"" + text + "\"";
  }
}
