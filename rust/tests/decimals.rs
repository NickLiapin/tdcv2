//! Arithmetic on the numbers as they are written, against answers worked out on fractions.

mod common;

use tdcv2::json::Value;
use tdcv2::{decimals, numbers};

fn list<'a>(of: &'a Value, field: &str) -> &'a [Value] {
    of.get(field).and_then(Value::as_array).expect(field)
}

fn number(of: &Value, field: &str) -> f64 {
    of.get(field).and_then(Value::as_f64).expect(field)
}

fn text<'a>(of: &'a Value, field: &str) -> &'a str {
    of.get(field).and_then(Value::as_str).expect(field)
}

#[test]
fn an_operator_gives_the_double_nearest_to_the_exact_answer() {
    let fixture = common::read_fixture("decimal-vectors.json");
    let vectors = list(&fixture, "arithmetic");
    assert!(vectors.len() > 1000);
    for v in vectors {
        let (a, b) = (number(v, "a"), number(v, "b"));
        let op = text(v, "op");
        let got = match op {
            "+" => decimals::plus(a, b),
            "-" => decimals::minus(a, b),
            "*" => decimals::times(a, b),
            "/" => decimals::divided_by(a, b),
            "%" => decimals::remainder(a, b),
            "pow" => decimals::power(a, b),
            other => panic!("{other}"),
        };
        let value = number(v, "value");
        assert_eq!(
            got.to_bits(),
            value.to_bits(),
            "{a} {op} {b}: {got}, not {value}"
        );
    }
}

#[test]
fn what_is_rounded_is_the_number_that_is_printed() {
    let fixture = common::read_fixture("decimal-vectors.json");
    for v in list(&fixture, "rounding") {
        let (value, places) = (number(v, "number"), number(v, "decimals"));
        assert_eq!(
            numbers::to_fixed(value, places as usize),
            text(v, "text"),
            "{value} at {places}"
        );
    }
}

#[test]
fn what_is_no_number_is_left_to_the_double() {
    assert!(decimals::plus(f64::NAN, 1.0).is_nan());
    assert_eq!(decimals::times(f64::INFINITY, 2.0), f64::INFINITY);
    assert_eq!(decimals::divided_by(1.0, 0.0), f64::INFINITY);
    assert!(decimals::divided_by(0.0, 0.0).is_nan());
}
