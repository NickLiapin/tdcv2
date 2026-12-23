//! The names that open an address by themselves: the locales and the two reserved roots.
//!
//! The reference's own list, held to it by `fixtures/cross-language/pack-locales.json`. It answers
//! for a folder nobody can ask: whether a `locale:` in a header names a locale at all, and whether
//! the folder a file stands in is one. A country needs no list, because a folder says it is one by
//! where it stands.

/// Every locale the reference knows, in order.
pub const CANONICAL: [&str; 137] = [
    "af", "ar", "ar-dz", "ar-kw", "ar-ly", "ar-ma", "ar-sa", "ar-tn", "az", "be", "bg", "bm", "bn",
    "bn-bd", "bo", "br", "bs", "ca", "cs", "cv", "cy", "da", "de", "de-at", "de-ch", "dv", "el",
    "en", "en-au", "en-ca", "en-gb", "en-ie", "en-il", "en-in", "en-nz", "en-sg", "eo", "es",
    "es-do", "es-mx", "es-us", "et", "eu", "fa", "fi", "fil", "fo", "fr", "fr-ca", "fr-ch", "fy",
    "ga", "gd", "gl", "gom-deva", "gom-latn", "gu", "he", "hi", "hr", "hu", "hy-am", "id", "is",
    "it", "it-ch", "ja", "jv", "ka", "kk", "km", "kn", "ko", "ku", "ky", "lb", "lo", "lt", "lv",
    "me", "mi", "mk", "ml", "mn", "mr", "ms", "ms-my", "mt", "my", "nb", "ne", "nl", "nl-be", "nn",
    "oc-lnc", "pa-in", "pl", "pt", "pt-br", "ro", "ru", "sd", "se", "si", "sk", "sl", "sq", "sr",
    "sr-cyrl", "ss", "sv", "sw", "ta", "te", "tet", "tg", "th", "tk", "tl-ph", "tlh", "tr", "tzl",
    "tzm", "tzm-latn", "ug-cn", "uk", "ur", "uz", "uz-latn", "vi", "x-pseudo", "yo", "zh", "zh-cn",
    "zh-hk", "zh-mo", "zh-tw",
];

/// Shared data, and the user's own: roots that belong to no locale.
const RESERVED: [&str; 2] = ["common", "user"];

pub fn is_canonical(name: &str) -> bool {
    CANONICAL.binary_search(&name).is_ok()
}

/// Does an address that starts with this name need no locale in front of it?
pub(super) fn opens(name: &str) -> bool {
    RESERVED.contains(&name) || is_canonical(name)
}
