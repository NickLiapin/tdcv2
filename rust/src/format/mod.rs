//! The formatting layer: what happens to a value between generating it and
//! writing it down.

pub mod interpolate;
pub mod mask;
pub mod plain_text;
pub(crate) mod references;
pub mod transforms;
pub mod whitespace;
