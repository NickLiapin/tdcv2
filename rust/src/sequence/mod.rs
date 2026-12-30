//! Constraints that hold BETWEEN rows or between columns, rather than inside one
//! value.

pub mod assertions;
pub mod bound_columns;
pub mod cell_notes;
pub mod composed;
pub mod distinct_repair;
pub mod instants;
pub mod list_items;
pub mod pool;
pub mod pool_uniq;
pub mod row_link_scope;
pub mod row_pool;
pub mod settled_cells;
pub mod uniq;
pub mod uniq_blocks;
pub mod uniq_redraw;
