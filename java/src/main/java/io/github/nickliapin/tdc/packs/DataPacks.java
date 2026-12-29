package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.errors.Diagnostic;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import io.github.nickliapin.tdc.date.DateLocales;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.stream.Collectors;

/**
 * Reads data packs off disk.
 *
 * <p>A pack is a text file: an optional {@code ---} header, then one value per line. With
 * {@code weighted: true} each line is {@code value,count} instead, and the counts become exact
 * proportions rather than probabilities — the same machinery {@code percent=} uses. That is
 * why a run of 30,000 rows from the SSA name file contains precisely as many Jameses as the
 * census says, not approximately.
 */
public final class DataPacks {

  /**
   * The address found a file, and the file cannot be used.
   *
   * <p>Its own type because it is not "no such address". The address RESOLVES; reporting it as a
   * misspelling sends the reader hunting for a typo that is not there, while the file it should be
   * looking at sits in the folder.
   */
  static final class EmptyPack extends IllegalArgumentException {

    private static final long serialVersionUID = 1L;

    EmptyPack(String message) {
      super(message);
    }
  }

  /**
   * A loaded pack.
   *
   * @param percents the shares of a weighted pack, {@code null} for any other: kept for a weighted
   *     pick made one row at a time
   * @param weights the same shares as exact integers, parallel to {@code values}: the line counts as
   *     written. A column is dealt from a deck of them, and a deck reads integers.
   * @param generator the text of a pack that ships a rule rather than a list, because listing every
   *     UUID is not a thing anyone can do; {@code null} for a list
   * @param address the address the file answers to, whichever way it was asked for
   * @param body the generator, read and checked; present exactly when {@code generator} is
   * @param unusable why the file cannot be used, or {@code null}: an empty list, a body that does not
   *     parse, a weight that is not a count, two files at one address. Kept beside the address
   *     instead of thrown at the scan, because it is a complaint about the config that asks for the
   *     pack. A broken file nobody uses stops nobody.
   */
  public record Entry(
      List<String> values,
      double[] percents,
      long[] weights,
      String generator,
      String address,
      PackBody body,
      String unusable) {

    static Entry list(String address, List<String> values) {
      return new Entry(List.copyOf(values), null, null, null, address, null, null);
    }

    static Entry broken(String address, String sentence) {
      return new Entry(List.of(), null, null, null, address, null, sentence);
    }

    public boolean weighted() {
      return percents != null;
    }

    public boolean isGenerator() {
      return generator != null;
    }
  }

  private final PackSource source;

  /** The folders behind {@link #source}, lowest priority first. */
  private final List<PackLayer> layers;

  /** What each request resolved to, and what each address holds. Runs may share a loader. */
  private final Map<String, String> resolved = new ConcurrentHashMap<>();

  private final Map<String, Optional<Entry>> entries = new ConcurrentHashMap<>();
  private final PackReach reach = new PackReach(this);
  private volatile Set<String> addresses;

  /**
   * Folders searched by {@code src="@data/…"}, and by a relative {@code src=} the config's own
   * folder does not hold. Highest priority last, as the layers are.
   *
   * <p>They live here because they answer the same question the packs do and come from the same
   * place — {@code --data-path} on the command line, {@code dataPaths} in the project config —
   * and because every engine and the validator is already handed a {@code DataPacks}, so nothing
   * new has to be threaded through fifteen signatures.
   */
  private final List<Path> dataRoots;

  /** The folders a file source may name. Empty when none were configured. */
  public List<Path> dataRoots() {
    return dataRoots;
  }

  public DataPacks(PackSource source, List<Path> dataRoots) {
    this.source = source;
    this.dataRoots = List.copyOf(dataRoots);
    this.layers =
        (source instanceof PackSource.Layered layered ? layered.sources() : List.of(source))
            .stream().map(folder -> new PackLayer(folder, isShipped(folder))).toList();
    registerDateLocales(source);
  }

  /**
   * The packs that came with this build, whose files stand where their addresses say.
   *
   * <p>Never the folder {@code TDCV2_PACKS} names: that one is somebody's own, and its headers are
   * read like any other's.
   */
  private static boolean isShipped(PackSource source) {
    return source instanceof PackSource.Classpath
        || (source instanceof PackSource.Directory folder
            && folder.root().toAbsolutePath().normalize().equals(SHIPPED_PACKS));
  }

  private static final Path SHIPPED_PACKS = sourceCheckoutPacks(ownLocation());

  /**
   * The date words each locale ships — {@code DATE_LOCALE.json} beside its name lists.
   *
   * <p>Months (with the in-a-date form every shipped file carries), weekdays, and the {@code L}/
   * {@code LL} layouts. {@code LLL}/{@code LLLL} are taken when the file writes them and derived
   * otherwise — {@code LL} plus the time, the weekday in front — because a derived long form in
   * the right language beats the fully English date these locales rendered before this loader
   * existed. A file that cannot be parsed registers nothing: the built-in fallback to English
   * then stands, and the validator's warning says so.
   */
  /** Sources already harvested, by their own description — see the note inside. */
  private static final java.util.Set<String> DATE_LOCALE_SOURCES =
      java.util.concurrent.ConcurrentHashMap.newKeySet();

  private static void registerDateLocales(PackSource source) {
    // Once per SOURCE IDENTITY, not per construction: tests build thousands of DataPacks over
    // the same folder, and re-reading seventy files each time is what turned a one-minute
    // suite into twenty.
    if (!DATE_LOCALE_SOURCES.add(source.toString())) {
      return;
    }
    for (String name : source.listTopLevelNames()) {
      List<String> lines = null;
      if (source.has(name + "/DATE_LOCALE.json")) {
        lines = source.readLines(name + "/DATE_LOCALE.json");
      }
      if (lines == null) {
        continue;
      }
      Object raw;
      try {
        raw = Json.parse(String.join("\n", lines));
      } catch (RuntimeException e) {
        continue;
      }
      if (!(raw instanceof Map<?, ?> table)) {
        continue;
      }
      List<String> months = stringList(table.get("months"), 12);
      List<String> monthsShort = stringList(table.get("monthsShort"), 12);
      List<String> weekdays = stringList(table.get("weekdays"), 7);
      List<String> weekdaysShort = stringList(table.get("weekdaysShort"), 7);
      Object formatsRaw = table.get("formats");
      String l = formatsRaw instanceof Map<?, ?> f && f.get("L") instanceof String v ? v : null;
      String ll = formatsRaw instanceof Map<?, ?> f && f.get("LL") instanceof String v ? v : null;
      if (months == null
          || monthsShort == null
          || weekdays == null
          || weekdaysShort == null
          || l == null
          || ll == null) {
        continue;
      }
      String lll =
          formatsRaw instanceof Map<?, ?> f && f.get("LLL") instanceof String v ? v : ll + " HH:mm";
      String llll =
          formatsRaw instanceof Map<?, ?> f && f.get("LLLL") instanceof String v
              ? v
              : "dddd, " + ll + " HH:mm";
      List<String> monthsInDate = stringList(table.get("monthsInDate"), 12);
      DateLocales.registerPackLocale(
          name,
          new io.github.nickliapin.tdc.date.DateFormatter.DateLocale(
              months,
              monthsShort,
              weekdays,
              weekdaysShort,
              Map.of("L", l, "LL", ll, "LLL", lll, "LLLL", llll),
              monthsInDate));
    }
  }

  private static List<String> stringList(Object value, int length) {
    if (!(value instanceof List<?> list) || list.size() != length) {
      return null;
    }
    List<String> out = new java.util.ArrayList<>(length);
    for (Object item : list) {
      if (!(item instanceof String text)) {
        return null;
      }
      out.add(text);
    }
    return out;
  }

  public DataPacks(PackSource source) {
    this(source, List.of());
  }

  public DataPacks(Path root) {
    this(new PackSource.Directory(root));
  }

  /**
   * The packs a run starts from — the default, and no configuration needed to use it.
   *
   * <p>{@code TDCV2_PACKS} if it names a folder, then the source checkout this build came from,
   * then the starter set inside the jar. See {@link #discover()}.
   */
  public static DataPacks bundled() {
    return new DataPacks(discover());
  }

  /**
   * Where a run's packs come from before any config or command line adds to them — the same
   * three questions, in the same order, in all five implementations.
   *
   * <ol>
   *   <li>{@code TDCV2_PACKS}, if it names a directory. Written down by hand, so it wins.
   *   <li>The TDC source checkout this build came from, if there is one. In a checkout that is
   *       the copy every implementation reads and the one a contributor edits, so all five see
   *       the same data rather than five copies free to drift.
   *   <li>The starter set inside the jar, which is what a dependency resolved from Maven Central
   *       has: there is nothing above {@code ~/.m2} to walk up to.
   * </ol>
   */
  static PackSource discover() {
    String fromEnv = System.getenv("TDCV2_PACKS");
    if (fromEnv != null && !Whitespace.trim(fromEnv).isEmpty() && Files.isDirectory(Path.of(fromEnv))) {
      return new PackSource.Directory(Path.of(fromEnv));
    }
    Path checkout = sourceCheckoutPacks(ownLocation());
    if (checkout == null) {
      return new PackSource.Classpath();
    }
    // Layered rather than replaced. The classpath is not only this jar's own starter set: any
    // dependency may carry a pack index, which is how a Java project adds a locale by adding an
    // artifact instead of running a downloader. Dropping it for the checkout would take that away
    // from every contributor. The checkout goes on top, so it still wins where both answer.
    return new PackSource.Layered(
        List.of(new PackSource.Classpath(), new PackSource.Directory(checkout)));
  }

  /**
   * {@code <repo>/data/packs}, if this code is running out of a TDC source checkout.
   *
   * <p>Walking up for a bare {@code data/packs} is not enough: the name is ordinary enough that
   * an unrelated folder above an installed jar could answer, and then the same config would read
   * different data depending on where the user happened to install it. A directory only counts
   * when it ALSO holds {@code fixtures/cross-language} — the folder holding the contract all five
   * implementations are tested against, which exists in this repository and nowhere else.
   *
   * @param startFrom where to start walking up from, or {@code null} when it cannot be determined
   * @return the checkout's pack folder, or {@code null} when this is not a checkout
   */
  static Path sourceCheckoutPacks(Path startFrom) {
    for (Path current = startFrom; current != null; current = current.getParent()) {
      if (Files.isDirectory(current.resolve("fixtures").resolve("cross-language"))) {
        Path packs = current.resolve("data").resolve("packs");
        if (Files.isDirectory(packs)) {
          return packs;
        }
      }
    }
    return null;
  }

  /**
   * The folder holding this class's own code — a directory of classes in a checkout, the jar file
   * itself once published. Null when the runtime declines to say, which is not an error: it only
   * means the checkout question cannot be asked and the jar's own packs answer.
   */
  private static Path ownLocation() {
    try {
      var source = DataPacks.class.getProtectionDomain().getCodeSource();
      if (source == null) {
        return null;
      }
      Path location = Path.of(source.getLocation().toURI());
      return Files.isDirectory(location) ? location : location.getParent();
    } catch (java.net.URISyntaxException | RuntimeException e) {
      return null;
    }
  }

  /**
   * The bundled packs plus whatever {@code tdcv2.config.json} adds, searched from here upward.
   *
   * <p>A pack downloaded into a project belongs to the project, not to whichever runtime happens
   * to read it. Honouring the same config file the CLI writes is what keeps a config that uses a
   * downloaded pack working in every implementation rather than only the one that fetched it.
   */
  public static DataPacks forProject(Path cwd) {
    return forProject(cwd, List.of());
  }

  /**
   * The same, plus roots named at the call site — the command line's {@code --data-path}.
   *
   * <p>They go on last, so they shadow both the config's roots and the bundled packs. Something
   * typed for this one run should beat something written down for every run.
   */
  public static DataPacks forProject(Path cwd, List<Path> extraRoots) {
    PackSource discovered = discover();
    List<PackSource> layers = new ArrayList<>();
    layers.add(discovered);
    ProjectConfig.Resolved config = ProjectConfig.load(cwd);
    for (Path dir : config.dataPaths()) {
      if (Files.isDirectory(dir)) {
        layers.add(new PackSource.Directory(dir));
      }
    }
    // The pack store is not singled out here. Bundles unpack into it at their ADDRESS path —
    // `<store>/ru/…`, `<store>/countries/france/…` — and `pack add` writes the store itself into
    // `dataPaths` once, so it arrives above like any other root and `france.docs.nir` resolves as
    // `countries/france/docs/nir.txt`, which is where it now sits.
    for (Path root : extraRoots) {
      if (Files.isDirectory(root)) {
        layers.add(new PackSource.Directory(root));
      }
    }

    List<Path> roots = new ArrayList<>(config.dataPaths());
    roots.addAll(extraRoots);
    return layers.size() == 1
        ? new DataPacks(discovered, roots)
        : new DataPacks(new PackSource.Layered(layers), roots);
  }

  /**
   * Install a bundle from the shared registry into this project, and register it.
   *
   * <p>The one call a Java project needs to add a locale: it downloads, verifies the digest,
   * unpacks into the project's pack store, and writes the path into {@code tdcv2.config.json} so
   * the next run finds it — and so any other implementation working in the same project finds it
   * too. The registry is shared, so this is not a Java-only mechanism reimplemented; it is the
   * same catalogue, the same archives and the same store the command-line tool uses.
   *
   * @param cwd the project to install into — a directory holding, or under, its config file
   * @param bundleIds the ids to install, e.g. {@code "ru"}, {@code "usa"}, {@code "common"}
   * @return the packs, with everything just installed already resolvable
   */
  public static DataPacks install(Path cwd, String... bundleIds) {
    return install(cwd, new PackRegistry(), bundleIds);
  }

  /** The same, against a registry of the caller's choosing — a mirror, or a private one. */
  public static DataPacks install(Path cwd, PackRegistry registry, String... bundleIds) {
    Path project = cwd == null ? Path.of("").toAbsolutePath() : cwd.toAbsolutePath();
    Path configPath = ProjectConfig.findProjectConfig(project);
    Path configDir = configPath == null ? project : configPath.getParent();
    ProjectConfig.Resolved resolved = ProjectConfig.load(project);
    Path store =
        resolved.packStore() != null ? resolved.packStore() : configDir.resolve("tdcv2-packs");

    PackRegistry.Index index = registry.index();
    for (String id : bundleIds) {
      registry.install(index.find(id), store);
    }
    // One entry, whatever went in: every bundle lands in this one folder at its address path.
    ProjectConfig.register(
        configPath == null ? configDir.resolve(ProjectConfig.PROJECT_CONFIG_NAME) : configPath,
        List.of(store));
    return forProject(project);
  }

  /**
   * The base language of a regional variant — {@code en-gb} to {@code en}, {@code en} to null.
   *
   * <p>One step, deliberately. A variant defers to the language it is a variant OF and to nothing
   * else; falling all the way back to English would hand a reader silently correct-looking output
   * in the wrong language, which is the failure this project exists to prevent.
   */
  public static String baseLocale(String locale) {
    if (locale == null) {
      return null;
    }
    int dash = locale.indexOf('-');
    return dash > 0 ? locale.substring(0, dash) : null;
  }

  /**
   * The names a locale is looked up by, in order: as written, in lower case, and its base language.
   *
   * <p>A language tag means the same in any case. The standard writes {@code zh-CN} and the pack is
   * called {@code zh-cn}; taken letter for letter, the standard spelling of Simplified Chinese
   * missed its own pack and stepped down to {@code zh}, which is Traditional.
   */
  public static List<String> localeSteps(String locale) {
    if (locale == null) {
      return List.of();
    }
    String lower = locale.toLowerCase(java.util.Locale.ROOT);
    return java.util.stream.Stream.of(locale, lower, baseLocale(lower))
        .filter(java.util.Objects::nonNull)
        .distinct()
        .toList();
  }

  /**
   * The address a path is found at, asked in a locale.
   *
   * <p>If the first segment names a locale, a reserved root, or a namespace some folder opens, the
   * path is already whole. Otherwise the locale goes in front, so {@code person.lastName} under
   * {@code ru} is a Russian surname. A regional variant answers for itself where it ships something
   * and defers to its base language everywhere else, one step and never a chain: {@code zh-tw} does
   * not walk on to {@code zh-cn} and hand Traditional readers Simplified data.
   */
  public String resolve(String dottedPath, String locale) {
    String request = dottedPath + "|" + locale;
    String known = resolved.get(request);
    if (known != null) {
      return known;
    }
    String head = PackLayer.headOf(dottedPath);
    String address = dottedPath;
    if (!Locales.opens(head) && layers.stream().noneMatch(layer -> layer.opens(head))) {
      address =
          localeSteps(locale).stream()
              .map(step -> step + "." + dottedPath)
              .filter(this::has)
              .findFirst()
              .orElse(locale + "." + dottedPath);
    }
    resolved.put(request, address);
    return address;
  }

  /** Does any file answer to this whole address, usable or not? */
  private boolean has(String address) {
    return layers.stream().anyMatch(layer -> layer.find(address) != null);
  }

  /** What stands at a whole address, or {@code null}. A later folder shadows an earlier one. */
  public Entry find(String address) {
    return entries.computeIfAbsent(address, this::read).orElse(null);
  }

  private Optional<Entry> read(String address) {
    for (int i = layers.size() - 1; i >= 0; i--) {
      PackLayer.Placed placed = layers.get(i).find(address);
      if (placed != null) {
        return Optional.of(PackEntryReader.read(layers.get(i), address, placed));
      }
    }
    return Optional.empty();
  }

  /**
   * Whether any file answers this path, usable or not.
   *
   * <p>A file that is there and broken is a complaint about the file, never about the address, so it
   * counts as found: see {@link #fault}.
   */
  public boolean exists(String dottedPath, String locale) {
    return find(resolve(dottedPath, locale)) != null;
  }

  /**
   * Why the pack a path leads to cannot be used, or {@code null}: its own file is broken, or it draws
   * from a pack that is broken, absent, or itself.
   *
   * @param runLocale the locale of the run. A {@code local=} on the calling {@code <gen>} picks the
   *     pack and is not handed on to what the pack's body draws.
   */
  public String fault(String dottedPath, String locale, String runLocale) {
    return reach.fault(resolve(dottedPath, locale), runLocale);
  }

  /**
   * Whether a path leads to a generator whose value is only right across a whole column. See {@link
   * PackReach#needsWholeColumn}. A plain list answers no.
   */
  public boolean needsWholeColumn(String dottedPath, String locale, String runLocale) {
    return reach.needsWholeColumn(resolve(dottedPath, locale), runLocale);
  }

  /** Whether a path leads to a generator that reaches a weighted choice in an advanced_regex. */
  public boolean hasWeightedChoice(String dottedPath, String locale, String runLocale) {
    return reach.hasWeightedChoice(resolve(dottedPath, locale), runLocale);
  }

  /**
   * Whether a pack generator both keeps a share over the whole column and rejects values with a
   * {@code <valid>} of its own.
   *
   * <p>An address with no pack behind it — a synthetic one, or one that does not resolve — is
   * neither: the validator speaks about the second.
   */
  public boolean rejectsAndApportions(String dottedPath, String locale, String runLocale) {
    return needsWholeColumn(dottedPath, locale, runLocale)
        && find(resolve(dottedPath, locale)).body().validate() != null;
  }

  /** Resolve a dotted path against a locale and load it. */
  public Entry load(String dottedPath, String locale) {
    String address = resolve(dottedPath, locale);
    Entry entry = find(address);
    if (entry == null) {
      throw new IllegalArgumentException(
          "unknown template path \""
              + dottedPath
              + "\" (looked for "
              + address.replace('.', '/')
              + ".txt in "
              + source
              + ")");
    }
    if (entry.unusable() != null) {
      throw new EmptyPack(entry.unusable());
    }
    return entry;
  }

  /**
   * The parameters a pack accepts, in the order it declares them, or {@code null} when nothing is
   * known about the path.
   *
   * <p>A pack's parameters ARE the names its body declares: writing {@code domain="example.test"} on
   * the calling {@code <gen>} replaces the sequence called {@code domain} with that constant. A
   * single-{@code <gen>} pack declares none, and a plain list of values is not a generator at all —
   * passing anything to either is always a no-op, so both return an empty set.
   */
  public Set<String> parameterNames(String dottedPath, String locale) {
    Entry entry = find(resolve(dottedPath, locale));
    if (entry == null || entry.unusable() != null) {
      return null;
    }
    Set<String> names = new LinkedHashSet<>();
    if (entry.body() != null) {
      entry.body().sequences().forEach(spec -> names.add(spec.name()));
    }
    return names;
  }

  /**
   * How many characters each parameter's own sequence produces, where that is a FACT.
   *
   * <p>A pinned parameter replaces the pack's own sequence for the run, and the packs that carry a
   * check digit compute it over a fixed layout — see {@link ParamWidth} for what counts as provable.
   */
  public Map<String, Integer> parameterWidths(String dottedPath, String locale) {
    Entry entry = find(resolve(dottedPath, locale));
    return entry == null || entry.generator() == null
        ? Map.of()
        : ParamWidth.parameterWidths(entry.generator());
  }

  /**
   * Every address these packs can answer to, in no particular order.
   *
   * <p>The quick API needs the whole list rather than a yes-or-no about one address: to say "did you
   * mean" it has to compare what was typed against all of them.
   */
  public Set<String> addressList() {
    Set<String> known = addresses;
    if (known == null) {
      known =
          layers.stream()
              .flatMap(layer -> layer.addresses().stream())
              .collect(Collectors.toUnmodifiableSet());
      addresses = known;
    }
    return known;
  }

  /**
   * What is wrong with the folders themselves: a file that lands at no address.
   *
   * <p>Said before a run whichever packs it uses, because the author of such a file has no other way
   * to learn that it was read and dropped.
   */
  public List<Diagnostic> headerWarnings() {
    return layers.stream().flatMap(layer -> layer.problems().stream()).toList();
  }
}
