package io.github.nickliapin.tdc.packs;

import java.util.Set;

/**
 * The locale codes a pack address may begin with, and the two other roots that are not countries.
 *
 * <p>The reference's own list, held to it by {@code fixtures/cross-language/pack-locales.json}. It
 * answers one question the folders cannot: whether the {@code locale: xx} of a pack header names a
 * locale at all. A country needs no list, because a folder says it is one by where it stands.
 */
final class Locales {

  static final Set<String> CANONICAL =
      Set.of(
          "af", "ar", "ar-dz", "ar-kw", "ar-ly", "ar-ma", "ar-sa", "ar-tn", "az", "be", "bg",
          "bm", "bn", "bn-bd", "bo", "br", "bs", "ca", "cs", "cv", "cy", "da", "de", "de-at",
          "de-ch", "dv", "el", "en", "en-au", "en-ca", "en-gb", "en-ie", "en-il", "en-in",
          "en-nz", "en-sg", "eo", "es", "es-do", "es-mx", "es-us", "et", "eu", "fa", "fi", "fil",
          "fo", "fr", "fr-ca", "fr-ch", "fy", "ga", "gd", "gl", "gom-deva", "gom-latn", "gu",
          "he", "hi", "hr", "hu", "hy-am", "id", "is", "it", "it-ch", "ja", "jv", "ka", "kk",
          "km", "kn", "ko", "ku", "ky", "lb", "lo", "lt", "lv", "me", "mi", "mk", "ml", "mn",
          "mr", "ms", "ms-my", "mt", "my", "nb", "ne", "nl", "nl-be", "nn", "oc-lnc", "pa-in",
          "pl", "pt", "pt-br", "ro", "ru", "sd", "se", "si", "sk", "sl", "sq", "sr", "sr-cyrl",
          "ss", "sv", "sw", "ta", "te", "tet", "tg", "th", "tk", "tl-ph", "tlh", "tr", "tzl",
          "tzm", "tzm-latn", "ug-cn", "uk", "ur", "uz", "uz-latn", "vi", "x-pseudo", "yo", "zh",
          "zh-cn", "zh-hk", "zh-mo", "zh-tw");

  private Locales() {}

  /** {@code common} is data of no language, {@code user} is the user's own private area. */
  static boolean isReserved(String head) {
    return head.equals("common") || head.equals("user");
  }

  /** A locale or a reserved root: an address beginning with it is already absolute. */
  static boolean opens(String head) {
    return isReserved(head) || CANONICAL.contains(head);
  }
}
