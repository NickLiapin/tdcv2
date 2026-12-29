package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.errors.Diagnostic;
import java.util.ArrayList;
import java.util.Collection;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.stream.Collectors;
import java.util.stream.Stream;

/**
 * One pack folder, asked by address: which file answers, and what is wrong with the folder.
 *
 * <p>The packs this build ships are never scanned. A test holds each of them to its path, there are
 * thirty-three thousand, and a run asks for a handful, so an address is turned back into a path.
 *
 * <p>A folder a person fills by hand is read once, whole, before the first answer, because only the
 * headers say where its files belong: {@code address:} puts a file anywhere, over a shipped pack
 * too, and two files may claim one address. Asking the paths first and the headers only on a miss
 * got both wrong: the shipped pack answered for the address the user had taken over, and one of two
 * files was lost without a word.
 */
final class PackLayer {

  /**
   * The extensions a dotted address is tried against in a shipped folder. The reference walks a
   * folder in order, so of two files that differ by the extension it names the {@code .tdc} first.
   */
  private static final List<String> EXTENSIONS = List.of(".tdc", ".txt");

  /**
   * The file at an address.
   *
   * @param file its path inside the folder
   * @param read what is in it, when the scan had to look
   * @param unusable why no single file answers for the address, or {@code null}
   */
  record Placed(String file, PackFile read, String unusable) {}

  private record Index(Map<String, Placed> files, Set<String> heads, List<Diagnostic> problems) {}

  private final PackSource source;
  private final boolean shipped;
  private volatile Index index;

  PackLayer(PackSource source, boolean shipped) {
    this.source = source;
    this.shipped = shipped;
  }

  PackSource source() {
    return source;
  }

  /** What the scan has to say about files nothing can reach. Empty for a shipped folder. */
  List<Diagnostic> problems() {
    return shipped ? List.of() : index().problems();
  }

  /** Does an address beginning with this segment belong to a namespace of this folder? */
  boolean opens(String head) {
    return shipped
        ? source.hasTopLevel(head) || source.hasCountry(head)
        : index().heads().contains(head);
  }

  Placed find(String address) {
    if (!shipped) {
      return index().files().get(address);
    }
    String path = address.replace('.', '/');
    List<String> files =
        Stream.of("countries/" + path, path)
            .flatMap(p -> EXTENSIONS.stream().map(p::concat))
            .filter(file -> addressOf(file).equals(address) && source.has(file))
            .toList();
    if (files.isEmpty()) {
      return null;
    }
    return new Placed(
        files.get(0),
        null,
        files.size() == 1 ? null : duplicate(address, files.get(0), files.get(1)));
  }

  Collection<String> addresses() {
    return shipped
        ? source.listFiles().stream().map(PackLayer::addressOf).toList()
        : index().files().keySet();
  }

  /** Where a file is on disk when the source can say, and its relative path when it cannot. */
  String locate(String file) {
    String where = source.locate(file);
    return where == null ? file : where;
  }

  /**
   * The address a path gives: folders are dotted segments, the extension is no part of it, and
   * neither is the {@code countries/} grouping.
   */
  private static String addressOf(String file) {
    int name = file.lastIndexOf('/') + 1;
    int dot = file.lastIndexOf('.');
    String address = (dot > name ? file.substring(0, dot) : file).replace('/', '.');
    return address.startsWith("countries.") ? address.substring("countries.".length()) : address;
  }

  private Index index() {
    Index known = index;
    if (known == null) {
      synchronized (this) {
        known = index;
        if (known == null) {
          known = scan();
          index = known;
        }
      }
    }
    return known;
  }

  private Index scan() {
    Map<String, Placed> files = new HashMap<>();
    List<Diagnostic> problems = new ArrayList<>();
    Set<String> trusted =
        source instanceof PackSource.Directory folder
            ? InstalledBundles.placedByPath(folder.root())
            : Set.of();
    for (String file : source.listFiles()) {
      PackFile read = null;
      String address = addressOf(file);
      if (!trusted.contains(file)) {
        try {
          read = PackFile.parse(source.readLines(file));
        } catch (java.io.UncheckedIOException e) {
          problems.add(broken("cannot read data-pack file \"" + locate(file) + "\"", file));
          continue;
        }
        address = place(file, address, read, problems);
      }
      if (address == null) {
        continue;
      }
      Placed first = files.putIfAbsent(address, new Placed(file, read, null));
      if (first != null && first.unusable() == null) {
        // Neither file answers for the address: picking one would make the other dead weight its
        // author cannot see.
        files.put(
            address, new Placed(first.file(), first.read(), duplicate(address, first.file(), file)));
      }
    }
    return new Index(
        files,
        files.keySet().stream().map(PackLayer::headOf).collect(Collectors.toSet()),
        problems);
  }

  static String headOf(String address) {
    int dot = address.indexOf('.');
    return dot < 0 ? address : address.substring(0, dot);
  }

  /**
   * The address of a file whose header has been read, or {@code null} for one that has none.
   *
   * <p>An {@code address:} is the author's to choose and always wins. Without it the folder
   * decides: any folder opens a namespace, as {@code countries/} does for the ones below it. A
   * {@code locale:} on a file that stands under no locale puts it under that one, which is how
   * somebody keeps a flat folder of their own lists.
   */
  private String place(String file, String path, PackFile read, List<Diagnostic> problems) {
    String declared = read.key("address");
    if (declared != null) {
      if (!declared.isEmpty()) {
        return declared;
      }
      problems.add(
          broken("data-pack file \"" + locate(file) + "\" resolves to an empty address", file));
      return null;
    }
    if (Locales.opens(headOf(path)) || file.startsWith("countries/")) {
      return path;
    }
    String locale = read.key("locale");
    if (locale != null && Locales.CANONICAL.contains(locale)) {
      return locale + "." + path;
    }
    if (file.contains("/")) {
      return path;
    }
    // A file with no header at all stays silent: it is probably a raw `@data` source that happens
    // to stand in a pack folder, not a pack somebody meant to publish.
    if (read.hasHeader()) {
      problems.add(
          Diagnostic.warning(
              "TDC171",
              "data-pack file \""
                  + locate(file)
                  + "\" is not addressable: \""
                  + path
                  + "\" does not match where the file is, and its first segment is not a known"
                  + " locale. A folder opens a namespace of its own — move the file into one, or"
                  + " give it an `address:` or a `locale:` that says where it belongs.",
              "Data pack file: " + locate(file),
              1,
              0));
    }
    return null;
  }

  private Diagnostic broken(String message, String file) {
    return Diagnostic.error("TDC170", message, "Data pack file: " + locate(file), 1, 0);
  }

  private String duplicate(String address, String first, String second) {
    return "duplicate data-pack address \""
        + address
        + "\" declared by both \""
        + locate(first)
        + "\" and \""
        + locate(second)
        + "\" — rename or move one";
  }
}
