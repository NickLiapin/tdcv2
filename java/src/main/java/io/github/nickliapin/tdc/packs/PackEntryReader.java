package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.generators.FileGen;
import io.github.nickliapin.tdc.lib.Numbers;
import java.io.UncheckedIOException;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * Makes what a run draws from out of one pack file: a list, a weighted list, or a generator.
 *
 * <p>Whatever is wrong with the file goes on the entry, as the sentence the config that asks for the
 * address is told, in the words the reference uses.
 */
final class PackEntryReader {

  private PackEntryReader() {}

  static DataPacks.Entry read(PackLayer layer, String address, PackLayer.Placed placed) {
    if (placed.unusable() != null) {
      return DataPacks.Entry.broken(address, placed.unusable());
    }
    String file = layer.locate(placed.file());
    PackFile read = placed.read();
    if (read == null) {
      try {
        read = PackFile.parse(layer.source().readBytes(placed.file()));
      } catch (UncheckedIOException e) {
        return DataPacks.Entry.broken(address, "cannot read data-pack file \"" + file + "\"");
      }
      // Its address came from its path, unread. A header that names another one would have been
      // obeyed in a folder somebody fills by hand.
      String declared = read.key("address");
      if (declared != null && !declared.equals(address)) {
        return DataPacks.Entry.broken(
            address,
            "data-pack file \""
                + file
                + "\" is found at \""
                + address
                + "\" but its header says \"address: "
                + declared
                + "\" — in an installed pack a file sits where its address says");
      }
    }
    String fault = HeaderFault.of(file, read);
    if (fault != null) {
      return DataPacks.Entry.broken(address, fault);
    }
    if (read.key("generator") != null) {
      return generator(address, file, read);
    }
    DataPacks.Entry entry;
    if (read.key("file") != null) {
      entry = external(address, file, read);
    } else if (Boolean.TRUE.equals(HeaderFault.weightedFlag(read.key("weighted")))) {
      entry = weighted(address, file, read);
    } else {
      entry = DataPacks.Entry.list(address, read.values());
    }
    return entry.unusable() == null && entry.values().isEmpty()
        ? DataPacks.Entry.broken(
            address, "data-pack address \"" + address + "\" (" + file + ") has no values")
        : entry;
  }

  private static DataPacks.Entry generator(String address, String file, PackFile read) {
    String named = "generator \"" + address + "\" (" + file + ")";
    String body = PackFile.trim(String.join("\n", read.values()));
    if (body.isEmpty()) {
      return DataPacks.Entry.broken(address, named + " has an empty body");
    }
    PackBody.Read compiled = PackBody.read(body, read.key("inject"));
    return compiled.body() == null
        ? DataPacks.Entry.broken(address, named + ": " + compiled.error())
        : new DataPacks.Entry(List.of(), null, null, body, address, compiled.body(), file, null);
  }

  /**
   * {@code file:} — the values stand in a file of their own beside the pack, a list or one column of
   * a table, with {@code weight:} naming the column of counts.
   */
  private static DataPacks.Entry external(String address, String file, PackFile read) {
    Path beside = Path.of(file).getParent();
    Path path = Path.of(read.key("file"));
    path = (beside == null ? path : beside.resolve(path)).toAbsolutePath().normalize();
    Map<String, String> attrs = new HashMap<>();
    for (String key : List.of("column", "header", "delimiter")) {
      if (read.key(key) != null) {
        attrs.put(key, read.key(key));
      }
    }
    try {
      String weight = read.key("weight");
      if (weight == null || Whitespace.trim(weight).isEmpty()) {
        return DataPacks.Entry.list(address, FileGen.valuesOf(path, attrs));
      }
      attrs.put("weight", Whitespace.trim(weight));
      FileGen.Weighted weighted = FileGen.weightedValuesOf(path, attrs);
      return new DataPacks.Entry(
          weighted.values(), weighted.percents(), weighted.weights(), null, address, null, null, null);
    } catch (IllegalArgumentException | UncheckedIOException e) {
      // What the reader itself says is worth passing on. What the operating system says is worded
      // by the platform, and adds nothing to "unreadable".
      String said = e instanceof IllegalArgumentException ? ": " + e.getMessage() : "";
      return DataPacks.Entry.broken(
          address,
          "data-pack file \""
              + file
              + "\" references unreadable data file \""
              + path
              + "\""
              + said);
    }
  }

  /**
   * {@code weighted: true} — each line is a value, a delimiter and a count.
   *
   * <p>Cut at the LAST delimiter, so a value may hold one. An empty count is refused and not taken
   * for a zero, which would delete the value without a word; a written 0 means "never drawn", and
   * census files are full of them.
   */
  private static DataPacks.Entry weighted(String address, String file, PackFile read) {
    String named = "weighted pack \"" + address + "\" (" + file + ")";
    char delimiter;
    try {
      delimiter = FileGen.parseDelimiter(read.key("delimiter"));
    } catch (IllegalArgumentException e) {
      return DataPacks.Entry.broken(
          address,
          named
              + ": delimiter \""
              + read.key("delimiter")
              + "\" must be one character or an alias (comma, semicolon, tab, pipe)");
    }
    String shown = delimiter == '\t' ? "tab" : String.valueOf(delimiter);
    List<String> values = new ArrayList<>(read.values().size());
    List<Double> counts = new ArrayList<>(read.values().size());
    double total = 0;
    for (String line : read.values()) {
      int cut = line.lastIndexOf(delimiter);
      if (cut < 0) {
        return DataPacks.Entry.broken(
            address,
            named
                + ": line \""
                + line
                + "\" has no \""
                + shown
                + "count\" — each line of a weighted pack is \"value"
                + shown
                + "count\"");
      }
      String value = PackFile.trim(line.substring(0, cut));
      String raw = PackFile.trim(line.substring(cut + 1));
      if (value.isEmpty()) {
        continue;
      }
      if (raw.isEmpty()) {
        return DataPacks.Entry.broken(
            address,
            named
                + ": value \""
                + value
                + "\" has an empty count — write 0 to exclude it, or give a number");
      }
      double weight = Numbers.plain(raw);
      if (!Double.isFinite(weight) || weight < 0) {
        return DataPacks.Entry.broken(
            address,
            named + ": count \"" + raw + "\" for \"" + value + "\" is not a non-negative number");
      }
      if (weight == 0) {
        continue;
      }
      values.add(value);
      counts.add(weight);
      total += weight;
    }
    if (values.isEmpty()) {
      return DataPacks.Entry.broken(address, named + " has no values with a positive count");
    }
    double[] percents = new double[counts.size()];
    for (int i = 0; i < percents.length; i++) {
      // Written exactly as the reference computes it: another order of these operations changes the
      // last bits of the double, which moves a bound a weighted pick compares against. The deck
      // deals the counts AS WRITTEN: a percent is a rounded quotient, and its integer form would
      // change the window a pack's shares are exact in.
      percents[i] = (counts.get(i) / total) * 100;
    }
    long[] weights =
        Deck.decimalWeights(counts.stream().mapToDouble(Double::doubleValue).toArray());
    return new DataPacks.Entry(
        List.copyOf(values), percents, weights, null, address, null, null, null);
  }
}
