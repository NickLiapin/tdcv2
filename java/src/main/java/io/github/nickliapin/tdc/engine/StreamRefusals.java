package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.packs.DynamicAddress;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * What the streaming engines cannot build a row at a time in a pack, asked before the first row.
 *
 * <p>The router asks it to pass such a config by; the streaming builder, to refuse it. Both have to
 * ask it of every pack an address with a column in it can name: which of them the rows name is
 * known once an engine is running, and by then it is too late to refuse the config or to choose
 * another engine.
 */
final class StreamRefusals {

  private StreamRefusals() {}

  /**
   * The gen itself, or, when a column completes its address, one for every pack the address can
   * name.
   */
  static List<Config.Gen> everyAddress(Config.Gen gen, DataPacks packs, String runLocale) {
    if (!DynamicAddress.isDynamicTemplate(gen)) {
      return List.of(gen);
    }
    if (packs == null) {
      return List.of();
    }
    String[] pieces = DynamicAddress.pieces(gen.attr("value", ""));
    return DynamicAddress.packsNamed(packs, pieces, gen.attr("local", runLocale)).stream()
        .map(address -> withAddress(gen, address))
        .toList();
  }

  /** The same gen with its address written out. */
  static Config.Gen withAddress(Config.Gen gen, String address) {
    Map<String, String> attrs = new LinkedHashMap<>(gen.attrs());
    attrs.put("value", address);
    return new Config.Gen(gen.type(), attrs);
  }

  /** A weighted choice in an advanced_regex: the gen's own, or in the pack it draws from. */
  static boolean hasWeightedChoice(Config.Gen gen, DataPacks packs, String runLocale) {
    String value = gen.attr("value", "");
    return "advanced_regex".equals(gen.type())
        ? AdvancedRegexGen.hasWeightedChoice(value)
        : "template".equals(gen.type())
            && packs != null
            && packs.hasWeightedChoice(value, gen.attr("local", runLocale), runLocale);
  }

  /**
   * A pack whose body both rejects values with a {@code <valid>} of its own and has a share to
   * keep. The share is planned over the whole column and a rejected row is drawn again after it,
   * and that order has no form a row at a time.
   */
  static boolean rejectsAndApportions(Config.Gen gen, DataPacks packs, String runLocale) {
    String path = gen.attr("value", "");
    return "template".equals(gen.type())
        && packs != null
        && !path.isEmpty()
        && packs.rejectsAndApportions(path, gen.attr("local", runLocale), runLocale);
  }

  /** Refuse a template whose address can name a pack the lazy builder cannot make. */
  static void refuseIfAnAddressIs(
      Config.Gen gen, String streamId, DataPacks packs, String runLocale) {
    for (Config.Gen one : everyAddress(gen, packs, runLocale)) {
      if (hasWeightedChoice(one, packs, runLocale)) {
        throw weightedChoice(streamId);
      }
      if (rejectsAndApportions(one, packs, runLocale)) {
        throw rejecting(one.attr("value", ""));
      }
    }
  }

  /**
   * Its shares are exact over a whole column; a per-row draw would send every row to the largest
   * branch and look plausible doing it.
   */
  static StreamEngine.Unsupported weightedChoice(String streamId) {
    return StreamEngine.unsupported("advanced_regex weighted choice \"(?%{…})\"", streamId);
  }

  /** A pack that keeps a share and rejects values. */
  static StreamEngine.Unsupported rejecting(String address) {
    return new StreamEngine.Unsupported(
        "pack generator \""
            + address
            + "\" has a value apportioned across the whole column — either a share its body "
            + "declares or a weighted list its body draws from — which the streaming engines "
            + "cannot do row by row. Use mode=\"memory\" or omit the engine override.");
  }
}
