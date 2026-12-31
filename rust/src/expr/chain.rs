//! Long expressions, walked in a loop.
//!
//! A sum is flat to the eye and deep in the tree: the parser hangs every term under the next one,
//! and a ladder of `? :` grows the same way on its other side. A walk that calls itself for each
//! of them takes a stack frame per term, and running out of stack aborts the process. So a walk
//! goes along the chain in a loop and calls itself only for what is really inside: a bracket, an
//! argument, the middle of `? :` — and the parser's ceiling limits how deep those go.

use super::Expr;

/// One binary operator and its two sides.
#[derive(Clone, Copy)]
pub struct Operator<'e> {
    pub op: &'e str,
    pub left: &'e Expr,
    pub right: &'e Expr,
}

/// `a + b - c`: the first term, and the operators in the order they are worked out, `a + b` and
/// then `… - c`. The right side of each is the term it brings in.
pub struct Chain<'e> {
    pub first: &'e Expr,
    pub operators: Vec<Operator<'e>>,
}

pub fn chain_of(last: &Expr) -> Chain<'_> {
    let mut operators = Vec::new();
    let mut first = last;
    while let Expr::Binary(op, left, right) = first {
        operators.push(Operator { op, left, right });
        first = left;
    }
    operators.reverse();
    Chain { first, operators }
}

/// `a ? 1 : b ? 2 : 3`: each test with its answer, and the answer where every test has failed.
pub fn arms_of(ladder: &Expr) -> (Vec<(&Expr, &Expr)>, &Expr) {
    let mut arms: Vec<(&Expr, &Expr)> = Vec::new();
    let mut rest = ladder;
    while let Expr::Conditional(test, answer, otherwise) = rest {
        arms.push((test, answer));
        rest = otherwise;
    }
    (arms, rest)
}

/// Every node of an expression, in the order it is written.
pub fn each_node(root: &Expr) -> impl Iterator<Item = &Expr> + '_ {
    let mut left = vec![root];
    std::iter::from_fn(move || {
        let node = left.pop()?;
        match node {
            Expr::Unary(_, inner) | Expr::Computed(inner) => left.push(inner),
            Expr::Binary(_, a, b) => left.extend([b.as_ref(), a.as_ref()]),
            Expr::Conditional(test, yes, no) => {
                left.extend([no.as_ref(), yes.as_ref(), test.as_ref()]);
            }
            Expr::Call(_, items) | Expr::Array(items) => left.extend(items.iter().rev()),
            _ => {}
        }
        Some(node)
    })
}

/// A tree is let go of as it is walked: along the chain in a loop, not a call per term.
impl Drop for Expr {
    fn drop(&mut self) {
        let mut rest = take_rest(self);
        while let Some(mut node) = rest {
            rest = take_rest(&mut node);
        }
    }
}

/// The side of a node that a long chain grows on, taken out of it.
fn take_rest(node: &mut Expr) -> Option<Expr> {
    match node {
        Expr::Binary(_, rest, _) | Expr::Conditional(_, _, rest) | Expr::Computed(rest) => {
            Some(std::mem::replace(rest.as_mut(), Expr::Null))
        }
        _ => None,
    }
}
