package io.github.nickliapin.tdc.sequence;

import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.List;

/**
 * What a sequence's body is made of, asked by every engine and by the router.
 *
 * <p>A body that is not simply a set of named {@code <gen>}s composes: every unnamed {@code <gen>}
 * and every literal joins into the sequence's own value, and a named item is a field beside it. A
 * rule that asks about the fields, or about the value, has to read both shapes of body the same
 * way, so the reading is kept here.
 */
public final class Composed {

  private Composed() {}

  /**
   * Whether the body composes a value of its own.
   *
   * <p>A body of nothing but named items — fields and constants — has none, and {@code ${{Name}}}
   * stays the literal marker that says you meant {@code ${{Name.field}}}.
   */
  public static boolean composesOwnValue(List<Config.Item> items) {
    return items.stream().anyMatch(Composed::isPart);
  }

  /** An unnamed {@code <gen>} or a literal: a part of the sequence's own value. */
  static boolean isPart(Config.Item item) {
    return item.gen() != null || (item.text() != null && item.constantName() == null);
  }

  /** Whether the sequence has a value of its own that a group across sequences can take. */
  public static boolean isScalar(Config.SequenceSpec spec) {
    return spec.gen() != null
        || spec.isMix()
        || spec.isSwitch()
        || spec.isConditional()
        || (spec.isComposed() && composesOwnValue(spec.items()));
  }

  /**
   * The named fields a {@code uniq="true"} rearranges so that no combination repeats: every field
   * of a compound, with or without literals and constants beside them. None when an unnamed {@code
   * <gen>} is there, because the attribute then belongs to that draw.
   */
  public static List<Config.Field> uniqFields(Config.SequenceSpec spec) {
    return spec.uniq() && drawnPart(spec) == null ? fields(spec) : List.of();
  }

  /**
   * The named fields that draw, whichever shape the body has: all named, or named ones beside the
   * parts of a composed value.
   */
  public static List<Config.Field> fields(Config.SequenceSpec spec) {
    if (spec.isCompound()) {
      return spec.fields();
    }
    if (!spec.isComposed()) {
      return List.of();
    }
    List<Config.Field> fields = new ArrayList<>();
    for (Config.Item item : spec.items()) {
      if (item.field() != null) {
        fields.add(item.field());
      }
    }
    return fields;
  }

  /**
   * Whether {@code uniq="true"} asks this sequence for anything the row alone cannot answer.
   *
   * <p>Not on a counter, bare or with literals glued to it: every row has a number of its own. Not
   * on an {@code http} column either, where the attribute checks the service's answers and draws
   * nothing. Everything else is a draw without replacement or an arrangement, and needs the whole
   * column.
   */
  public static boolean uniqNeedsColumn(Config.SequenceSpec spec) {
    if (!spec.uniq()) {
      return false;
    }
    Config.Gen part = spec.gen() != null ? spec.gen() : drawnPart(spec);
    return part == null || !("http".equals(part.type()) || isCounter(part));
  }

  /** A counter hands every row a number of its own. */
  public static boolean isCounter(Config.Gen gen) {
    return "increment".equals(gen.type()) || "decrement".equals(gen.type());
  }

  /** The first unnamed {@code <gen>} of a composed body, or null when it has none. */
  private static Config.Gen drawnPart(Config.SequenceSpec spec) {
    if (spec.isComposed()) {
      for (Config.Item item : spec.items()) {
        if (item.gen() != null) {
          return item.gen();
        }
      }
    }
    return null;
  }
}
