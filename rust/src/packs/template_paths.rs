//! The template paths that mean something before any pack is asked, for a pack body that draws one
//! and for the validator.

use super::DataPacks;

/// Template paths that are generators rather than pack files.
///
/// No pack is named after them, so looking them up on disk would report a missing address for the
/// two paths that always work.
pub const BUILTIN: [&str; 2] = ["person.b_day", "date.range"];

/// The nine canonical shapes, in the order the reference lists them.
pub const CANONICAL: [&str; 9] = [
    "person.male.firstName",
    "person.female.firstName",
    "person.lastName",
    "person.male.diagnosis",
    "person.female.diagnosis",
    "person.gender",
    "person.b_day",
    "location.country",
    "date.range",
];

/// Is this a path some locale ships? The difference between a typing mistake and data the locale at
/// hand does not have.
pub(super) fn is_known(path: &str, packs: &DataPacks) -> bool {
    CANONICAL.contains(&path)
        || packs.address_list().iter().any(|address| {
            address == path || address.split_once('.').map(|(_, rest)| rest) == Some(path)
        })
}
