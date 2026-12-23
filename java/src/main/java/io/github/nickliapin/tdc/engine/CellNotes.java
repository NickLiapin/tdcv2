package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.sequence.ListItems;
import java.util.Arrays;
import java.util.List;

/**
 * What a build says about each of its cells beside the text: what joins the list the cell holds
 * ({@link ListItems}) and the date it was printed from ({@link Instants}).
 *
 * <p>A {@code <mix>} and a {@code <switch>} hand their cells up through as many levels as the config
 * nests them, and both notes travel the same way: a note belongs to a cell only when ONE part made
 * the whole of it. A note nobody asked for is not collected — its array is {@code null}.
 */
record CellNotes(String[] separators, Long[] instants) {

  /** Empty notes over {@code count} cells of the kinds asked for; null when neither is. */
  static CellNotes of(int count, boolean lists, boolean dates) {
    return lists || dates
        ? new CellNotes(lists ? new String[count] : null, dates ? new Long[count] : null)
        : null;
  }

  /** Empty notes of the same kinds over another number of cells. */
  static CellNotes like(CellNotes notes, int count) {
    return notes == null ? null : of(count, notes.separators != null, notes.instants != null);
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
  }
}
