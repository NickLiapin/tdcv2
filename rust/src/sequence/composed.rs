//! What a sequence's body asks of the engine: which parts are drawn, which fields a `uniq="true"`
//! arranges, and whether it needs the whole column at all.
//!
//! Shared by the router, which picks the engine before a row exists, and by the engines
//! themselves, so what the router says about a config and what the build does with it cannot
//! drift apart.

use crate::model::{Field, Gen, Item, SequenceSpec, Source};

/// The named fields a `uniq="true"` rearranges so that no combination repeats: every field of a
/// compound, with or without literals and constants beside them. None when an unnamed `<gen>` is
/// there, because the attribute then belongs to that draw.
///
/// A body with a `<data>` in it is read as one ordered list and not as a plain compound, and the
/// attribute used to be asked about on the plain compound alone: one constant beside the fields
/// and the same combination came out twice, with no word said.
pub fn uniq_fields(spec: &SequenceSpec) -> Vec<&Field> {
    if !spec.uniq {
        return Vec::new();
    }
    match &spec.source {
        Source::Fields(fields) => fields.iter().collect(),
        Source::Items(items) if !items.iter().any(|item| matches!(item, Item::Gen(_))) => {
            named_fields(items).collect()
        }
        _ => Vec::new(),
    }
}

/// The named generators among a body's items, in the order they are written.
pub fn named_fields(items: &[Item]) -> impl Iterator<Item = &Field> {
    items.iter().filter_map(|item| match item {
        Item::Field(field) => Some(field),
        _ => None,
    })
}

/// The named gens of a sequence, whether they are its whole body or stand among the parts of a
/// composed value.
pub fn named_gens(spec: &SequenceSpec) -> Vec<&Field> {
    match &spec.source {
        Source::Fields(compound) => compound.iter().collect(),
        Source::Items(items) => named_fields(items).collect(),
        _ => Vec::new(),
    }
}

/// Does `uniq="true"` ask this sequence for anything the row alone cannot answer?
///
/// Not on a counter, bare or with literals glued to it: every row has a number of its own. Not on
/// an `http` column either, where the attribute checks the service's answers and draws nothing.
/// Everything else is a draw without replacement or an arrangement, and needs the whole column.
pub fn uniq_needs_column(spec: &SequenceSpec) -> bool {
    if !spec.uniq {
        return false;
    }
    let part = match &spec.source {
        Source::Gen(gen) => Some(gen),
        Source::Items(items) => items.iter().find_map(|item| match item {
            Item::Gen(gen) => Some(gen),
            _ => None,
        }),
        _ => None,
    };
    !part.is_some_and(|gen| gen.gen_type == "http" || is_counter(gen))
}

/// A counter hands every row a number of its own.
pub fn is_counter(gen: &Gen) -> bool {
    gen.gen_type == "increment" || gen.gen_type == "decrement"
}

/// Does the body build a value of its own?
///
/// A body of nothing but named items has none: `${{Name}}` stays the literal marker that says the
/// author meant `${{Name.Field}}`.
pub fn composes_own_value(items: &[Item]) -> bool {
    items
        .iter()
        .any(|item| matches!(item, Item::Gen(_) | Item::Text(_)))
}

/// Does this sequence have ONE value per row, which a config-level `<uniq>` or `<distinct>` can
/// compare with another's? A compound of named fields has none.
pub fn is_scalar(spec: &SequenceSpec) -> bool {
    match &spec.source {
        Source::Gen(_) | Source::Mix(_) | Source::Switch(_) | Source::Branches(..) => true,
        Source::Items(items) => composes_own_value(items),
        Source::Fields(_) | Source::Compute(_) | Source::RowPool(_) => false,
    }
}
