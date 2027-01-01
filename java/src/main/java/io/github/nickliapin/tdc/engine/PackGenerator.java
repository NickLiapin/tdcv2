package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.packs.PackBody;
import io.github.nickliapin.tdc.prng.Prng;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * The body of a pack generator, built for a column: one value per position.
 *
 * <p>A body is a small config, so its sequences go through the very builder a config's go through. It
 * used to have a builder of its own that knew four shapes of seven: a {@code <switch>}, an {@code
 * if=} or a value joined of parts stopped the run with an error about nothing the author had written.
 *
 * <p>The streaming engine resolves a body's own sequences at the cell's number in its group, which is
 * the position here.
 */
final class PackGenerator {

  /** The name a lone {@code <gen>} gets when it has to be built as a column. */
  static final String SINGLE_NAME = "value";

  private PackGenerator() {}

  /**
   * What a run hands to every build inside it.
   *
   * @param config of the body: its seed, its marker, its sequences — and the RUN's row count, which
   *     {@code _total} answers with however few rows the body is built over
   */
  record Run(Config config, DataPacks packs, long nowMillis, Path baseDir) {

    Run with(Config other) {
      return new Run(other, packs, nowMillis, baseDir);
    }
  }

  /**
   * What a body asks of the column builder that a run does not.
   *
   * @param prng the generator the caller's column has reached. A run starts its own off the seed.
   * @param oneRow the body is built for ONE row of the column that names it, so nothing in it is laid
   *     out over a column
   * @param siblings every sequence of the body, when only some of them are being built. A column
   *     keeps more than its text when another one reads more — the instant behind a date, the value
   *     before a mask — and that reader may not be among these.
   * @param instants where the build puts those instants, for whoever builds the rest
   * @param above the columns that stand already, over the same rows, and the elements of those that
   *     are lists
   * @param aboveInstants the instants kept beside them
   * @param measured the columns somebody OUTSIDE the body measures a date from: the one it prints.
   *     They keep their instants, as the ones measured from inside do.
   */
  record Build(
      Prng.Sfc32 prng,
      boolean oneRow,
      List<Config.SequenceSpec> siblings,
      Map<String, Long[]> instants,
      MemoryEngine.RunColumns above,
      Map<String, Long[]> aboveInstants,
      Set<String> measured) {}

  /**
   * One value of the pack per position.
   *
   * @param seed what the body is seeded with. A body gets a seed and a stream identity like every
   *     other sequence: without them a weighted pack column MOVED when an unrelated sequence was
   *     added in front of it, and the same pack in two columns drew alike. The ROW is part of it when
   *     the body is built for one row, or every row would draw the same.
   * @param instants when given, receives the date behind each value of a body that prints one column
   *     and nothing else
   */
  static List<String> values(
      DataPacks.Entry entry,
      Config.Gen caller,
      int count,
      Prng.Sfc32 prng,
      Run outer,
      String seed,
      boolean oneRow,
      List<Long> instants) {
    PackBody body = entry.body();
    String printed =
        instants == null ? null : Interpolate.soleReference(body.output(), body.inject());
    // A build of its own: no pools, no groups. What it interpolates is marked the way ITS file says,
    // never the way the config does.
    Run run = outer.with(bodyConfig(outer.config(), seed, body.inject(), body.sequences()));
    if (body.single() != null) {
      if (MemoryEngine.packNeedsWholeColumn(caller, outer.packs(), outer.config())) {
        // One that keeps a share over the whole column is the one-sequence body the streaming engine
        // builds from it: a sequence whose one unnamed part composes its value, so the part is keyed
        // `value#p0` as any first part is.
        PerRow.Stream stream = PerRow.Stream.of(seed, SINGLE_NAME + "#p0", null, false);
        return MemoryEngine.columnValues(
            body.single(), count, prng, run.packs(), run.config(), run.nowMillis(), run.baseDir(),
            new LinkedHashMap<>(), oneRow ? stream.forOneRow() : stream, null, instants, null);
      }
      // Any other is built with no stream at all, so what it lays out is dealt under a key drawn
      // from the generator.
      return MemoryEngine.columnValues(
          body.single(), count, prng, run.packs(), run.config(), run.nowMillis(), run.baseDir(),
          new LinkedHashMap<>(), null, null, instants, null);
    }

    Pinned pinned = pin(body.sequences(), caller.attrs());
    Build build =
        new Build(
            prng, oneRow, pinned.specs(), new LinkedHashMap<>(), new MemoryEngine.RunColumns(),
            Map.of(), printed == null ? Set.of() : Set.of(printed));
    run = run.with(bodyConfig(run.config(), seed, body.inject(), pinned.specs()));
    MemoryEngine.RunColumns columns = MemoryEngine.buildBody(run, count, build);
    PackValid.enforce(body, pinned, columns, build, count, run);
    Long[] dates = printed == null ? null : build.instants().get(printed);
    if (dates != null) {
      instants.addAll(Arrays.asList(dates));
    }

    List<String> out = new ArrayList<>(count);
    for (int row = 0; row < count; row++) {
      out.add(
          Interpolate.apply(body.output(), body.inject(), MemoryEngine.lookup(columns, row)));
    }
    return out;
  }

  static Config bodyConfig(
      Config run, String seed, String inject, List<Config.SequenceSpec> sequences) {
    return new Config(
        run.count(), seed, run.locale(), inject, run.regexMaxLength(), sequences, List.of(), null);
  }

  /**
   * The body's sequences under the caller's parameters.
   *
   * @param values the parameters that replaced something, by the name they replaced
   */
  record Pinned(List<Config.SequenceSpec> specs, Map<String, String> values) {}

  /**
   * A caller attribute named after a sequence of the pack replaces it with a constant: {@code <gen
   * type="template" value="common.internet.email" domain="example.test"/>}.
   *
   * <p>The constant is a plain text, which draws nothing, so the rest of the body stays exactly where
   * it would otherwise be.
   */
  static Pinned pin(List<Config.SequenceSpec> specs, Map<String, String> callerAttrs) {
    Map<String, String> values = new LinkedHashMap<>();
    List<Config.SequenceSpec> out = new ArrayList<>(specs.size());
    for (Config.SequenceSpec spec : specs) {
      String given =
          callerAttrs == null || PackBody.ENGINE_ATTRIBUTES.contains(spec.name())
              ? null
              : callerAttrs.get(spec.name());
      if (given == null) {
        out.add(spec);
      } else {
        values.put(spec.name(), given);
        out.add(
            Config.SequenceSpec.composed(
                spec.name(), null, List.of(Config.Item.ofText(given)), null, false));
      }
    }
    return new Pinned(out, values);
  }
}
