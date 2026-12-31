package io.github.nickliapin.tdc.packs;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.UncheckedIOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.stream.Stream;

/**
 * Where pack files come from.
 *
 * <p>Two places, and both have to work. The library ships every pack inside its own jar so that
 * {@code person.male.firstName} resolves with no configuration at all — a library that needed a
 * data directory pointed at it before it could produce a single name would be a poor library.
 * The other place is a folder on disk, which is how this repository's tests read the same packs
 * the other implementations read, and how a user adds their own.
 */
public interface PackSource {

  /**
   * Whether a directory entry is repository noise rather than a pack.
   *
   * <p>This runs over directory names too, so it must not look at extensions — that is {@link
   * #isPackFile} 's job. It is the same short list {@code load.ts} keeps.
   */
  static boolean isIgnoredEntry(String name) {
    if (name.equals("_locale.json") || name.startsWith(".")) {
      return true;
    }
    int dot = name.lastIndexOf('.');
    String stem = dot > 0 ? name.substring(0, dot) : name;
    stem = stem.toLowerCase(java.util.Locale.ROOT);
    return stem.equals("readme") || stem.equals("license") || stem.equals("changelog");
  }

  /**
   * Whether a file name is a pack file rather than metadata sitting beside one.
   *
   * <p>The two extensions a pack FILE can carry: {@code .txt} for a list or a generator written in
   * a header, {@code .tdc} for a generator written as a config. This used to allow everything — the
   * spec said a data file's extension is ignored, written before a pack carried anything but data.
   * Once {@code DATE_LOCALE.json} arrived, fifteen locales silently grew an address ({@code
   * bn.DATE_LOCALE}, {@code hu.DATE_LOCALE}, …) whose values were the lines of the JSON source:
   * <code>{</code>, {@code "months": [}, {@code "Január",}. No diagnostic, because nothing was
   * malformed — a file was read as a list, which is what the loader was told to do with any file it
   * found. An allowlist rather than a {@code .json} denylist, so the next metadata file to be added
   * need not remember to come here first.
   */
  static boolean isPackFile(String name) {
    int dot = name.lastIndexOf('.');
    if (dot <= 0) {
      return false;
    }
    String extension = name.substring(dot).toLowerCase(java.util.Locale.ROOT);
    return extension.equals(".txt") || extension.equals(".tdc");
  }

  /** Whether a pack exists at this path, e.g. {@code en/person/lastName.txt}. */
  boolean has(String relativePath);

  /** The bytes of a pack. What they say is {@link PackFile}'s to read. */
  byte[] readBytes(String relativePath);

  /**
   * Every pack file this source can serve, as relative paths.
   *
   * <p>The address index is built from this. A file's header may place it at an address that has
   * nothing to do with its path, and the only way to know is to look inside every file — which is
   * why this exists and why the scan is deferred until a path lookup has already missed.
   */
  List<String> listFiles();

  /**
   * Whether a top-level folder by this name exists — {@code en}, {@code usa}, {@code common}.
   *
   * <p>This is how a dotted address is judged absolute or relative: {@code usa.ssn} names a
   * country pack directly, while {@code person.lastName} is relative to the active locale.
   */
  boolean hasTopLevel(String name);

  /**
   * Every top-level folder this source can serve — the locale and country names. Derived from
   * the file list; a source with a cheaper way may override it.
   */
  default List<String> listTopLevelNames() {
    List<String> out = new java.util.ArrayList<>();
    for (String path : listFiles()) {
      int slash = path.indexOf('/');
      if (slash > 0) {
        String first = path.substring(0, slash);
        if (!out.contains(first)) {
          out.add(first);
        }
      }
    }
    return out;
  }

  /**
   * Whether {@code countries/<name>} exists.
   *
   * <p>The {@code countries/} folder is a physical grouping, not part of an address: a pack at
   * {@code countries/usa/finance/aba_routing.txt} is addressed as {@code usa.finance.aba_routing}.
   * Without this, every country pack would look like a relative address and be searched for
   * under the active locale, where it is not.
   */
  boolean hasCountry(String name);

  /**
   * Where a file physically is, for a complaint that has to name it.
   *
   * <p>A relative path is ambiguous the moment two roots are layered, and "which file did you
   * mean" is the one thing such a message must not leave open. Packs read from inside the jar
   * have no path at all, which is why this can answer {@code null}.
   */
  default String locate(String relativePath) {
    return null;
  }

  /**
   * Several sources searched in order, the last one winning.
   *
   * <p>This is what lets a project's own packs shadow the bundled ones without replacing them: a
   * downloaded or hand-written pack at the same address is found first, and everything else still
   * resolves. The order is low priority to high, so the search runs backwards.
   */
  final class Layered implements PackSource {
    private final List<PackSource> sources;

    public Layered(List<PackSource> sources) {
      // What a checkout discovers is layered already. Kept nested it would pass for one folder of
      // the user's own, and every one of the shipped files would be read for its header.
      this.sources =
          sources.stream()
              .flatMap(s -> s instanceof Layered nested ? nested.sources.stream() : Stream.of(s))
              .toList();
    }

    /**
     * Where the packs came from, for the "looked for … in …" of a failed lookup. Without it the
     * layered source fell back to {@code Object.toString()} and the message named a Java identity
     * — {@code io.github.nickliapin.tdc.packs.PackSource$Layered@2812cbfa} — where the other four
     * implementations name a directory. Each layer already knows how to describe itself.
     */
    @Override
    public String toString() {
      return sources.stream().map(Object::toString).collect(java.util.stream.Collectors.joining(", "));
    }

    @Override
    public List<String> listTopLevelNames() {
      // The union of the children's own cheap listings, not the default's full file walk —
      // a DataPacks is constructed often, and this runs each time.
      List<String> out = new java.util.ArrayList<>();
      for (PackSource source : sources) {
        for (String name : source.listTopLevelNames()) {
          if (!out.contains(name)) {
            out.add(name);
          }
        }
      }
      return out;
    }

    /** The folders themselves, lowest priority first. */
    List<PackSource> sources() {
      return sources;
    }

    private PackSource owning(String relativePath) {
      for (int i = sources.size() - 1; i >= 0; i--) {
        if (sources.get(i).has(relativePath)) {
          return sources.get(i);
        }
      }
      return null;
    }

    @Override
    public boolean has(String relativePath) {
      return owning(relativePath) != null;
    }

    @Override
    public byte[] readBytes(String relativePath) {
      PackSource source = owning(relativePath);
      if (source == null) {
        throw new IllegalStateException("no pack at " + relativePath);
      }
      return source.readBytes(relativePath);
    }

    @Override
    public List<String> listFiles() {
      List<String> out = new ArrayList<>();
      Set<String> seen = new HashSet<>();
      for (PackSource source : sources) {
        for (String path : source.listFiles()) {
          if (seen.add(path)) {
            out.add(path);
          }
        }
      }
      return out;
    }

    @Override
    public boolean hasTopLevel(String name) {
      for (PackSource source : sources) {
        if (source.hasTopLevel(name)) {
          return true;
        }
      }
      return false;
    }

    @Override
    public boolean hasCountry(String name) {
      for (PackSource source : sources) {
        if (source.hasCountry(name)) {
          return true;
        }
      }
      return false;
    }

    @Override
    public String locate(String relativePath) {
      PackSource source = owning(relativePath);
      return source == null ? null : source.locate(relativePath);
    }
  }

  /** Packs from a directory. */
  final class Directory implements PackSource {
    private final Path root;

    public Directory(Path root) {
      this.root = root;
    }

    Path root() {
      return root;
    }

    @Override
    public boolean has(String relativePath) {
      Path path = under(root, relativePath);
      return path != null && Files.exists(path) && spelled(relativePath);
    }

    /**
     * Whether every part of a path that exists is written as the folder writes it.
     *
     * <p>macOS and Windows open {@code lastName.txt} when asked for {@code lastname.txt} and Linux
     * does not, so an address would be right on one machine and unknown on another.
     */
    private boolean spelled(String relativePath) {
      Path folder = root;
      for (String part : relativePath.split("/", -1)) {
        try (var entries = Files.list(folder)) {
          if (entries.noneMatch(entry -> entry.getFileName().toString().equals(part))) {
            return false;
          }
        } catch (IOException e) {
          return false;
        }
        folder = folder.resolve(part);
      }
      return true;
    }

    /**
     * {@code name} under {@code folder}, or null when the system allows no file of that name.
     *
     * <p>The name comes from an address in a config, so it can hold anything, and Java throws on a
     * {@code ?} or a {@code :} under Windows instead of answering that there is no such file.
     */
    private static Path under(Path folder, String name) {
      try {
        return folder.resolve(name);
      } catch (java.nio.file.InvalidPathException e) {
        return null;
      }
    }

    @Override
    public List<String> listTopLevelNames() {
      // One directory listing, not the whole walk listFiles does.
      try (var entries = Files.list(root)) {
        return entries
            .filter(Files::isDirectory)
            .map(path -> path.getFileName().toString())
            .filter(name -> !PackSource.isIgnoredEntry(name))
            .sorted()
            .toList();
      } catch (java.io.IOException e) {
        return List.of();
      }
    }

    @Override
    public byte[] readBytes(String relativePath) {
      try {
        return Files.readAllBytes(root.resolve(relativePath));
      } catch (IOException e) {
        throw new UncheckedIOException("cannot read pack " + root.resolve(relativePath), e);
      }
    }

    @Override
    public List<String> listFiles() {
      if (!Files.isDirectory(root)) {
        return List.of();
      }
      try (java.util.stream.Stream<Path> walk = Files.walk(root)) {
        return walk.filter(Files::isRegularFile)
            .map(path -> root.relativize(path).toString().replace('\\', '/'))
            .filter(path -> java.util.Arrays.stream(path.split("/")).noneMatch(
                PackSource::isIgnoredEntry))
            .filter(path -> isPackFile(path.substring(path.lastIndexOf('/') + 1)))
            .sorted()
            .toList();
      } catch (IOException e) {
        throw new UncheckedIOException("cannot list packs under " + root, e);
      }
    }

    @Override
    public boolean hasTopLevel(String name) {
      Path path = under(root, name);
      return path != null && Files.isDirectory(path) && spelled(name);
    }

    @Override
    public boolean hasCountry(String name) {
      Path path = under(root.resolve("countries"), name);
      return path != null && Files.isDirectory(path) && spelled("countries/" + name);
    }

    @Override
    public String locate(String relativePath) {
      // Absolute, so that a complaint names one file wherever it is read.
      Path path = under(root, relativePath);
      return path != null && Files.isRegularFile(path) ? path.toAbsolutePath().normalize().toString() : null;
    }

    @Override
    public String toString() {
      return root.toString();
    }
  }

  /** Packs from inside the jar. */
  final class Classpath implements PackSource {
    /** Where the build puts them. */
    static final String PREFIX = "tdc/packs/";

    private final Set<String> index;
    private final Set<String> topLevel;
    private final Set<String> countries;

    public Classpath() {
      // A jar has no directories to list, so the build writes down what it packed. Probing for
      // each candidate instead would make "does the locale `sv` exist?" unanswerable — the only
      // way to find out would be to guess a filename inside it.
      this.index = new HashSet<>(readIndex());
      this.topLevel = new HashSet<>();
      this.countries = new HashSet<>();
      for (String path : index) {
        int slash = path.indexOf('/');
        if (slash > 0) {
          topLevel.add(path.substring(0, slash));
        }
        if (path.startsWith("countries/")) {
          int next = path.indexOf('/', "countries/".length());
          if (next > 0) {
            countries.add(path.substring("countries/".length(), next));
          }
        }
      }
    }

    /**
     * Every pack index on the classpath, merged.
     *
     * <p>Plural on purpose. Java already has a package manager, so the natural way to add packs
     * is another dependency — a jar carrying its own {@code tdc/packs/} tree and its own index.
     * Reading only the first index would make every such jar invisible, and the failure would
     * look like a missing pack rather than a missing feature.
     */
    /**
     * The loader to ask.
     *
     * <p>The thread's context loader when there is one, because that is the application's view of
     * the classpath — in a container or a framework's launcher, the jar this class came from sees
     * a narrower one, and a pack the application added would be invisible from here. Falls back
     * to this class's own loader, which is right for a plain command line and for tests.
     */
    private static ClassLoader loader() {
      ClassLoader context = Thread.currentThread().getContextClassLoader();
      return context != null ? context : Classpath.class.getClassLoader();
    }

    private static List<String> readIndex() {
      List<String> out = new ArrayList<>();
      try {
        java.util.Enumeration<java.net.URL> found = loader().getResources(PREFIX + "index.txt");
        while (found.hasMoreElements()) {
          // Without the shared cache, which would keep the jar open after its loader is closed and,
          // on Windows, make it impossible to replace.
          java.net.URLConnection connection = found.nextElement().openConnection();
          connection.setUseCaches(false);
          try (InputStream in = connection.getInputStream()) {
            out.addAll(readAll(in));
          }
        }
      } catch (IOException e) {
        throw new UncheckedIOException("cannot read the bundled pack index", e);
      }
      // No index at all means a jar built without packs. Every lookup then fails by name, which
      // is a far better outcome than silently producing rows with empty fields.
      return out;
    }

    @Override
    public boolean has(String relativePath) {
      return index.contains(relativePath);
    }

    @Override
    public byte[] readBytes(String relativePath) {
      try (InputStream in = loader().getResourceAsStream(PREFIX + relativePath)) {
        if (in == null) {
          throw new IllegalArgumentException("bundled pack is missing: " + relativePath);
        }
        return in.readAllBytes();
      } catch (IOException e) {
        throw new UncheckedIOException("cannot read a bundled pack", e);
      }
    }

    @Override
    public List<String> listFiles() {
      List<String> out = new ArrayList<>(index);
      out.sort(null);
      return out;
    }

    @Override
    public boolean hasTopLevel(String name) {
      return topLevel.contains(name);
    }

    @Override
    public boolean hasCountry(String name) {
      return countries.contains(name);
    }

    @Override
    public String toString() {
      return "bundled packs (" + index.size() + " files)";
    }
  }

  private static List<String> readAll(InputStream in) {
    List<String> out = new ArrayList<>();
    try (BufferedReader reader =
        new BufferedReader(new InputStreamReader(in, StandardCharsets.UTF_8))) {
      String line;
      while ((line = reader.readLine()) != null) {
        out.add(line);
      }
    } catch (IOException e) {
      throw new UncheckedIOException("cannot read a bundled pack", e);
    }
    return out;
  }
}
