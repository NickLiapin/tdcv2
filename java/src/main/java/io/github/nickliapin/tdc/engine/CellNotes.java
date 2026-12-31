package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.sequence.ListItems;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

/**
 * What a build says about each of its cells beside the text: what joins the list the cell holds
 * ({@link ListItems}), the date it was printed from ({@link Instants}), and what each part of it was
 * dealt ({@link DealtParts}).
 *
 * <p>A {@code <mix>} and a {@code <switch>} hand their cells up through as many levels as the config
 * nests them, and the notes travel the same way. The first two belong to a cell only when ONE part
 * made the whole of it; the last collects every part. A note nobody asked for is not collected — it
 * is {@code null}.
 */
record CellNotes(String[] separators, Long[] instants, List<List<DealtParts.Dealt>> dealt) {

  /** Empty notes over {@code count} cells of the kinds asked for; null when none is. */
  static CellNotes of(int count, boolean lists, boolean dates, boolean parts) {
    if (!lists && !dates && !parts) {
      return null;
    }
    List<List<DealtParts.Dealt>> dealt = parts ? new ArrayList<>(count) : null;
    for (int i = 0; parts && i < count; i++) {
      dealt.add(new ArrayList<>());
    }
    return new CellNotes(lists ? new String[count] : null, dates ? new Long[count] : null, dealt);
  }

  /** Empty notes of the same kinds over another number of cells. */
  static CellNotes like(CellNotes notes, int count) {
    return notes == null
        ? null
        : of(count, notes.separators != null, notes.instants != null, notes.dealt != null);
  }

  /**
   * The notes for one part of these cells: all of them for the {@code sole} part of the value; any
   * other says only what it was dealt.
   */
  static CellNotes ofPart(CellNotes notes, boolean sole) {
    if (sole || notes == null) {
      return notes;
    }
    return notes.dealt == null ? null : new CellNotes(null, null, notes.dealt);
  }

  /** Say of every cell that {@code gen} made it, alone, from the date in {@code dates}. */
  void made(Config.Gen gen, List<Long> dates) {
    if (separators != null) {
      Arrays.fill(separators, ListItems.separator(gen));
    }
    for (int i = 0; instants != null && dates != null && i < dates.size(); i++) {
      instants[i] = dates.get(i);
    }
  }

  /** What {@code from} says of cell {@code i} is what {@code to} says of cell {@code at}. */
  static void move(CellNotes from, int i, CellNotes to, int at) {
    if (to == null) {
      return;
    }
    if (to.separators != null) {
      to.separators[at] = from.separators[i];
    }
    if (to.instants != null) {
      to.instants[at] = from.instants[i];
    }
    if (to.dealt != null) {
      to.dealt.get(at).addAll(from.dealt.get(i));
    }
  }
}
