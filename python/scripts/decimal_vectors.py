"""Write ``fixtures/cross-language/decimal-vectors.json``: arithmetic on numbers as written.

The answers do not come from TDC. Every operand of up to fifteen digits is taken for the decimal it
is written as, the operation is carried out on fractions, and the answer is the double nearest to
the exact one. An operand with more digits stands for itself, and the operation is the double's own.

    python scripts/decimal_vectors.py
"""

from __future__ import annotations

import json
import math
import random
from decimal import ROUND_HALF_UP, Decimal, localcontext
from fractions import Fraction
from pathlib import Path

TARGET = Path(__file__).resolve().parents[2] / "fixtures/cross-language/decimal-vectors.json"
EXACT_TEN = 22


def written(x: float) -> Fraction | None:
    """The decimal ``x`` stands for, or None when it takes more than fifteen digits."""
    _, digits, exponent = Decimal(repr(x)).normalize().as_tuple()
    assert isinstance(exponent, int)
    places = max(0, -exponent)
    if abs(x) >= 1e15 or len(digits) > 15 or places > EXACT_TEN:
        return None
    # Zeros between the point and the last digit take room too: 1e15 units is the most there are.
    return Fraction(repr(x))


def answer(op: str, a: float, b: float) -> float:
    x, y = written(a), written(b)
    if op == "pow":
        if x and b == int(b) and b != 0:
            power = x ** abs(int(b))
            if written(float(power)) == power:
                return float(power if b > 0 else 1 / power)
        return a**b
    if x is None or y is None:
        size = abs(b)
        return {
            "+": lambda: a + b,
            "-": lambda: a - b,
            "*": lambda: a * b,
            "/": lambda: a / b,
            "%": lambda: math.fmod(a, size) + (size if math.fmod(a, size) < 0 else 0),
        }[op]()
    exact = {
        "+": lambda: x + y,
        "-": lambda: x - y,
        "*": lambda: x * y,
        "/": lambda: x / y,
        "%": lambda: x % abs(y),
    }[op]()
    return float(exact)


def rounded(a: float, places: int) -> str:
    """Half away from zero, on the written number or, past fifteen digits, on the double itself."""
    value = Decimal(repr(a)) if written(a) is not None else Decimal(a)
    with localcontext() as context:
        context.prec = 400
        text = f"{value.quantize(Decimal(1).scaleb(-places), ROUND_HALF_UP):f}"
    return text[1:] if text.startswith("-") and float(text) == 0 else text


def operand(rng: random.Random) -> float:
    kind = rng.randrange(8)
    if kind < 3:  # an amount of money
        return rng.randrange(1, 10 ** rng.randint(1, 7)) / 100
    if kind == 3:  # a rate
        return rng.randrange(1, 2000) / 10 ** rng.randint(1, 5)
    if kind == 4:
        return float(rng.randrange(1, 10 ** rng.randint(1, 15)))
    if kind == 5:  # as many digits as there are
        return float(f"{rng.randrange(10**14, 10**15)}e-{rng.randint(0, 22)}")
    if kind == 6:  # more than there are
        return rng.random() * 10 ** rng.randint(-3, 9)
    return float(f"{rng.randrange(1, 1000)}e-{rng.randint(3, 22)}")


def main() -> None:
    rng = random.Random("decimals")
    pairs: list[tuple[str, float, float]] = [
        ("+", 0.1, 0.2),
        ("+", 1.1, 2.2),
        ("+", 1e15, 0.3),
        ("+", 999999999999999.0, 1e-22),
        ("-", 0.3, 0.1),
        ("-", 1.1, 1.0),
        ("-", 5.5, 5.5),
        ("*", 747.0, 0.075),
        ("*", 1.15, 100.0),
        ("*", 100.0, 1.1),
        ("*", -0.5, 0.0),
        ("*", 999999999999999.0, 999999999999999.0),
        ("/", 0.3, 0.1),
        ("/", 1.0, 3.0),
        ("/", 0.0, -5.5),
        ("/", 999999999999999.0, 1e-22),
        ("/", 1e-22, 999999999999999.0),
        ("%", 0.3, 0.1),
        ("%", -0.3, 0.2),
        ("%", 10.05, -0.05),
        ("%", 999999999999999.0, 7e-22),
        ("pow", 1.05, 2.0),
        ("pow", 1.1, 3.0),
        ("pow", -1.1, 3.0),
        ("pow", 10.0, -2.0),
        ("pow", 0.1, 22.0),
        ("pow", -1.0, 1001.0),
    ]
    for op in "+-*/%":
        for _ in range(220):
            a, b = operand(rng), operand(rng)
            pairs.append((op, rng.choice((1, 1, -1)) * a, rng.choice((1, 1, -1)) * b))
    vectors = [{"op": op, "a": a, "b": b, "value": answer(op, a, b) + 0.0} for op, a, b in pairs]

    halves = [56.025, 1.005, 2.675, -2.675, 0.285, -0.004, 0.005, 1e-7, 12345678.1, 0.0, 1234.5]
    numbers = halves + [
        math.copysign(operand(rng), rng.choice((1, 1, -1)))
        if rng.random() < 0.5
        else rng.randrange(1, 10**6) / 1000
        for _ in range(300)
    ]
    rounding = [
        {"number": n, "decimals": d, "text": rounded(n, d)}
        for i, n in enumerate(numbers)
        for d in ((0, 2, 10) if i < len(halves) else (rng.choice((0, 1, 2, 2, 2, 3, 6, 10)),))
    ]
    body = {"schemaVersion": 1, "arithmetic": vectors, "rounding": rounding}
    TARGET.write_text(json.dumps(body, indent=2) + "\n", encoding="utf-8")
    print(f"{len(vectors)} operations, {len(rounding)} roundings")


if __name__ == "__main__":
    main()
