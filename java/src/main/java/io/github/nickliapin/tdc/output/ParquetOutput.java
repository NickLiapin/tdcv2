package io.github.nickliapin.tdc.output;

import io.github.nickliapin.tdc.engine.RowSource;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.output.parquet.Convert;
import io.github.nickliapin.tdc.output.parquet.Writer;
import java.io.OutputStream;
import java.util.ArrayList;
import java.util.List;
import java.util.regex.MatchResult;
import java.util.regex.Pattern;

/**
 * A run written as a typed binary file instead of as text.
 *
 * <p>The same preparation as the text renderer — one engine, one registry — so a config exported
 * to Parquet holds exactly the data it would have printed for that seed. Only the serialisation
 * differs: instead of formatting a record, each named {@code <data>} becomes a typed column.
 *
 * <p>Rows go out in row groups, each built, written and released before the next one starts, so
 * memory stays bounded however large the run is.
 */
public final class ParquetOutput {

  /**
   * Rows per row group.
   *
   * <p>Bounds peak memory and lets a reader skip whole groups. It is also the unit parallel
   * generation would split on, because a group's bytes do not depend on where it sits in the file.
   */
  public static final int ROW_GROUP_ROWS = 50_000;

  private ParquetOutput() {}

  /** Write the run to a sink as a {@code .parquet} file. */
  public static void write(Config config, RowSource rows, OutputStream out) {
    write(config, rows, out, null);
  }

  /** The same, reporting the rows it has laid down as it goes. */
  public static void write(
      Config config,
      RowSource rows,
      OutputStream out,
      io.github.nickliapin.tdc.engine.Progress onProgress) {
    Plan plan = plan(config);
    Writer.write(plan.columns, batches(plan, config, rows, onProgress), out);
  }

  /** The same, in memory — for a small output and for tests. */
  public static byte[] toBytes(Config config, RowSource rows) {
    java.io.ByteArrayOutputStream out = new java.io.ByteArrayOutputStream();
    write(config, rows, out);
    return out.toByteArray();
  }

  /** The resolved schema, for telling the user which types were chosen. */
  public static List<Writer.Column> schemaOf(Config config) {
    return plan(config).columns;
  }

  private static final Pattern FLAG = Pattern.compile("true|false");

  /** Everything decided before a single row is rendered. */
  private record Plan(
      List<Columns.Declared> declared,
      List<Writer.Column> columns,
      List<ColumnType> types,
      List<String> separators,
      /**
       * The one name a column's template consists of, when it is one — so a list column whose
       * source knows its elements (a per-row pool's field) is written from them rather than by
       * splitting the printed text, which a member value holding the separator would break.
       */
      List<String> soles) {}

  private static Plan plan(Config config) {
    List<Columns.Declared> declared = new ArrayList<>();
    for (Config.Line line : config.block()) {
      for (Config.DataPart part : line.parts()) {
        String name = part.name() == null ? null : part.name().trim();
        if (name == null || name.isEmpty()) {
          continue; // decorative text, not a column
        }
        ColumnType type = null;
        if (part.type() != null) {
          try {
            type = ColumnType.parseOutput(part.type());
          } catch (RuntimeException e) {
            throw new IllegalArgumentException("column \"" + name + "\": " + e.getMessage(), e);
          }
        }
        declared.add(new Columns.Declared(name, part.text(), type));
      }
    }
    if (declared.isEmpty()) {
      throw new IllegalArgumentException(
          "Parquet output needs at least one named column — add name=\"…\" to a <data> in the <block>");
    }
    Columns.checkUnique(declared);

    List<Config.SequenceSpec> specs = config.sequences();
    BlankCells blanks = new BlankCells(config.pools(), config.inject());
    List<ColumnType> types = new ArrayList<>(declared.size());
    List<String> separators = new ArrayList<>(declared.size());
    List<String> soles = new ArrayList<>(declared.size());
    List<Writer.Column> columns = new ArrayList<>(declared.size());
    for (Columns.Declared column : declared) {
      String sole = Columns.soleReference(column.template(), config.inject());
      soles.add(sole);
      // An explicit type= wins; otherwise the generator that feeds the column is asked.
      ColumnType type =
          column.type() != null
              ? column.type()
              : Columns.infer(column.template(), config.inject(), specs, blanks);
      types.add(type);
      // A declared []T needs a separator too; a comma when the column was typed by hand rather
      // than derived from a repeating generator.
      if (type.isRepeated()) {
        ColumnSource source =
            sole == null ? null : ColumnSource.resolve(sole, specs, config.pools());
        String separator =
            source == null ? null : Columns.separatorOf(source.name(), source.specs());
        boolean flags =
            type.isList()
                && source != null
                && Columns.holdsFlagList(source.name(), source.specs());
        separators.add(flags ? null : separator == null ? "," : separator);
      } else {
        separators.add(null);
      }
      columns.add(new Writer.Column(column.name(), type));
    }
    return new Plan(declared, columns, types, separators, soles);
  }

  private static Writer.Batches batches(
      Plan plan,
      Config config,
      RowSource rows,
      io.github.nickliapin.tdc.engine.Progress onProgress) {
    int count = rows.count();
    boolean checksRows = config.asserts().stream().anyMatch(a -> !a.each().isEmpty());
    return new Writer.Batches() {
      private int start;

      @Override
      public List<List<Writer.Cell>> next() {
        if (start >= count) {
          return null;
        }
        // Once per row group, which is fifty thousand rows: coarser than the text path's
        // half-percent, and it has to be — a row group is the unit this writer works in, and
        // there is no moment inside one where a partial group means anything.
        if (onProgress != null) {
          onProgress.report("render", start, count);
        }
        int end = Math.min(start + ROW_GROUP_ROWS, count);
        List<List<Writer.Cell>> batch = new ArrayList<>(plan.columns.size());
        for (int i = 0; i < plan.columns.size(); i++) {
          batch.add(new ArrayList<>(end - start));
        }

        for (int row = start; row < end; row++) {
          // The text path checks each row before writing it, and this path used to skip the
          // check altogether: `-o out.parquet` wrote every row that broke the config's own claim
          // and exited 0. Same check, same place — before the row joins a group — same first row
          // named.
          if (checksRows) {
            io.github.nickliapin.tdc.sequence.Assertions.checkRow(
                config, rows::value, rows::items, rows::has, row);
          }
          for (int i = 0; i < plan.declared.size(); i++) {
            Columns.Declared column = plan.declared.get(i);
            String text =
                Interpolate.apply(column.template(), config.inject(), lookup(rows, row));
            ColumnType type = plan.types.get(i);
            try {
              if (type.isList()) {
                String sole = plan.soles.get(i);
                List<String> items = sole == null ? null : rows.items(sole, row);
                batch
                    .get(i)
                    .add(
                        new Writer.Elements(
                            items != null
                                ? List.copyOf(items)
                                : cut(text, plan.separators.get(i))));
              } else if (type.isMap()) {
                batch
                    .get(i)
                    .add(
                        new Writer.Pairs(
                            io.github.nickliapin.tdc.output.parquet.MapLevels.parseCell(
                                text, plan.separators.get(i), type.element().nullable())));
              } else {
                batch.get(i).add(new Writer.Scalar(Convert.value(text, type)));
              }
            } catch (RuntimeException e) {
              throw new IllegalArgumentException(
                  "column \"" + column.name() + "\", row " + (row + 1) + ": " + e.getMessage(), e);
            }
          }
        }
        start = end;
        return batch;
      }
    };
  }

  private static Interpolate.Lookup lookup(RowSource rows, int row) {
    return new Interpolate.Lookup() {
      @Override
      public boolean has(String name) {
        return rows.value(name, row) != null || rows.sequenceNames().contains(name);
      }

      @Override
      public String value(String name) {
        String v = rows.value(name, row);
        return v == null ? "" : v;
      }
    };
  }

  /**
   * The elements of a printed list.
   *
   * <p>A list of flags comes without a separator: it is joined by its value's, which may be nothing
   * at all or a letter of {@code true}, so it is cut into its own words. An empty cell is an EMPTY
   * LIST, not a list holding one blank — splitting "" on a comma would otherwise conjure a phantom
   * element.
   */
  private static List<String> cut(String text, String separator) {
    if (separator == null) {
      return FLAG.matcher(text).results().map(MatchResult::group).toList();
    }
    return text.isEmpty() ? List.of() : split(text, separator);
  }

  /** A literal split, not a regular expression — the separator is a piece of data. */
  private static List<String> split(String text, String separator) {
    List<String> out = new ArrayList<>();
    int at = 0;
    while (true) {
      int next = text.indexOf(separator, at);
      if (next < 0) {
        out.add(text.substring(at));
        return out;
      }
      out.add(text.substring(at, next));
      at = next + separator.length();
    }
  }
}
