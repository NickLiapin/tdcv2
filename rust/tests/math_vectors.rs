//! `math` against the shared cross-language vectors, bit for bit.
//!
//! The reference implementation checks that `value` is within 4 ulp of the true
//! answer. What a port has to show is that it returns the SAME double, at the
//! arguments where a different order of operations or a host libm would not: next
//! to zeros and poles, and very far out.

mod common;

use tdcv2::math;

fn call(name: &str, a: &[f64]) -> f64 {
    match name {
        "sqrt" => math::sqrt(a[0]),
        "exp" => math::exp(a[0]),
        "log" => math::log(a[0]),
        "log2" => math::log2(a[0]),
        "log10" => math::log10(a[0]),
        "log1p" => math::log1p(a[0]),
        "expm1" => math::expm1(a[0]),
        "sin" => math::sin(a[0]),
        "cos" => math::cos(a[0]),
        "tan" => math::tan(a[0]),
        "asin" => math::asin(a[0]),
        "acos" => math::acos(a[0]),
        "atan" => math::atan(a[0]),
        "atan2" => math::atan2(a[0], a[1]),
        "sinh" => math::sinh(a[0]),
        "cosh" => math::cosh(a[0]),
        "tanh" => math::tanh(a[0]),
        "asinh" => math::asinh(a[0]),
        "acosh" => math::acosh(a[0]),
        "atanh" => math::atanh(a[0]),
        "cbrt" => math::cbrt(a[0]),
        "hypot" => math::hypot(a[0], a[1]),
        "pow" => math::pow(a[0], a[1]),
        "gauss" => math::gauss(a[0], a[1], a[2]),
        "erf" => math::erf(a[0]),
        "erfc" => math::erfc(a[0]),
        "gamma" => math::gamma(a[0]),
        "lgamma" => math::lgamma(a[0]),
        "digamma" => math::digamma(a[0]),
        "zeta" => math::zeta(a[0]),
        "beta" => math::beta(a[0], a[1]),
        "degrees" => math::degrees(a[0]),
        "radians" => math::radians(a[0]),
        other => panic!("no such function: {other}"),
    }
}

#[test]
fn every_function_gives_the_shared_double() {
    let fixture = common::read_fixture("math-vectors.json");
    let vectors = fixture
        .get("vectors")
        .expect("vectors")
        .as_array()
        .expect("vectors");
    assert!(vectors.len() > 500, "the fixture lost its vectors");
    for vector in vectors {
        let name = vector.get("fn").expect("fn").as_str().expect("fn");
        let args: Vec<f64> = vector
            .get("args")
            .expect("args")
            .as_array()
            .expect("args")
            .iter()
            .map(|a| a.as_f64().expect("arg"))
            .collect();
        let value = vector.get("value").expect("value").as_f64().expect("value");
        let mine = call(name, &args);
        assert_eq!(
            mine.to_bits(),
            value.to_bits(),
            "{name}({args:?}) is {mine}, expected {value}"
        );
    }
}
