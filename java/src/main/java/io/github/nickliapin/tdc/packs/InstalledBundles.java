package io.github.nickliapin.tdc.packs;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.stream.Stream;

/**
 * Which files of a pack folder have the address their path says, so that the scan has nothing to
 * read in them.
 *
 * <p>A header may give a file any address, and in a folder a person fills by hand it often does. A
 * bundle {@code tdcv2 pack add} unpacked never does that: it is made of the packs this build ships.
 * The books it keeps, {@code .tdcv2-installed.json}, say which bundle owns which paths and how many
 * files it had. A bundle with another number of files has been added to or edited by hand, so all
 * of it is read the way a hand-filled folder is.
 */
final class InstalledBundles {

  private InstalledBundles() {}

  private record Bundle(List<String> paths, int files) {}

  /** The files of a folder that need no reading to know their address. */
  static Set<String> placedByPath(Path root) {
    Map<String, Bundle> ownerOf = new HashMap<>();
    for (Bundle bundle : read(root.resolve(PackStore.INSTALLED_FILE))) {
      for (String path : bundle.paths()) {
        ownerOf.put(path, bundle);
      }
    }
    if (ownerOf.isEmpty()) {
      return Set.of();
    }
    Map<Bundle, List<String>> found = new IdentityHashMap<>();
    try (Stream<Path> walk = Files.walk(root)) {
      walk.filter(Files::isRegularFile)
          .map(path -> root.relativize(path).toString().replace('\\', '/'))
          .filter(file -> Stream.of(file.split("/")).noneMatch(part -> part.startsWith(".")))
          .forEach(
              file -> {
                Bundle owner = ownerAbove(file, ownerOf);
                if (owner != null) {
                  found.computeIfAbsent(owner, any -> new ArrayList<>()).add(file);
                }
              });
    } catch (IOException e) {
      return Set.of();
    }
    Set<String> trusted = new HashSet<>();
    found.forEach(
        (bundle, mine) -> {
          if (mine.size() == bundle.files()) {
            mine.stream().filter(InstalledBundles::isPlaced).forEach(trusted::add);
          }
        });
    return trusted;
  }

  /** Under a locale, a reserved root or a country: the places a path alone gives an address. */
  private static boolean isPlaced(String file) {
    String[] parts = file.split("/");
    return parts[0].equals("countries")
        ? parts.length > 2
        : parts.length > 1 && Locales.opens(parts[0]);
  }

  /** The bundle owning a file: owned paths are files or folders, so the file, then each folder. */
  private static Bundle ownerAbove(String file, Map<String, Bundle> ownerOf) {
    for (String path = file; ; ) {
      Bundle owner = ownerOf.get(path);
      int cut = path.lastIndexOf('/');
      if (owner != null || cut < 0) {
        return owner;
      }
      path = path.substring(0, cut);
    }
  }

  /**
   * The bundles the books list, or none. Broken books are the pack commands' to complain about;
   * here they only mean that every file is read during the scan.
   */
  private static List<Bundle> read(Path books) {
    if (!Files.isRegularFile(books)) {
      return List.of();
    }
    List<Bundle> bundles = new ArrayList<>();
    try {
      if (!(Json.parse(Files.readString(books)) instanceof Map<?, ?> document)
          || !(document.get("bundles") instanceof List<?> listed)) {
        return List.of();
      }
      for (Object item : listed) {
        if (item instanceof Map<?, ?> bundle
            && bundle.get("files") instanceof Double files
            && bundle.get("paths") instanceof List<?> paths
            && paths.stream().allMatch(String.class::isInstance)) {
          bundles.add(new Bundle(paths.stream().map(String.class::cast).toList(), files.intValue()));
        }
      }
    } catch (IOException | Json.SyntaxException e) {
      return List.of();
    }
    return bundles;
  }
}
