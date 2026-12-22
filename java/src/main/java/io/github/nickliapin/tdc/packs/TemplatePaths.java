package io.github.nickliapin.tdc.packs;

import java.util.List;
import java.util.Set;

/**
 * The template paths that mean something before any pack is asked, for a pack body that draws one and
 * for the validator.
 */
public final class TemplatePaths {

  /**
   * Template paths that are generators rather than pack files.
   *
   * <p>No pack is named after them, so looking them up on disk would report a missing address for
   * the two paths that always work.
   */
  public static final Set<String> BUILTIN = Set.of("person.b_day", "date.range");

  /** The nine canonical shapes, in the order the reference lists them. */
  public static final List<String> CANONICAL =
      List.of(
          "person.male.firstName",
          "person.female.firstName",
          "person.lastName",
          "person.male.diagnosis",
          "person.female.diagnosis",
          "person.gender",
          "person.b_day",
          "location.country",
          "date.range");

  private TemplatePaths() {}

  /**
   * Is this a path some locale ships? The difference between a typing mistake and data the locale
   * at hand does not have.
   */
  static boolean isKnown(String path, DataPacks packs) {
    return CANONICAL.contains(path)
        || packs.addressList().stream()
            .anyMatch(
                address ->
                    address.equals(path)
                        || (address.endsWith("." + path)
                            && address.indexOf('.') == address.length() - path.length() - 1));
  }
}
