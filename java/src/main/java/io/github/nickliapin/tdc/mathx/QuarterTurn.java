package io.github.nickliapin.tdc.mathx;

/**
 * Range reduction for the circular functions: how many quarter turns an angle holds, and what is
 * left over.
 *
 * <p>{@code sin(x)} for a large x is decided entirely by the remainder of x / (pi/2), and the
 * remainder is only as good as the pi it was taken with. Three pieces of pi/2 subtracted in plain
 * doubles were enough up to a few thousand: {@code sin(1e9)} came back right to seven digits, {@code
 * sin(1e15)} to one, and past 1e30 the answer was not between -1 and 1 at all.
 *
 * <p>So the argument decides how much of pi is needed: up to about 1.6 million, three 33-bit pieces
 * of pi/2 and a tail, each piece times the quadrant count being exact; above that the argument, a
 * whole number times a power of two, is multiplied by 2/pi itself, written out to 1,248 bits in
 * 24-bit digits, whose products and sums fit a double exactly.
 *
 * <p>Every line mirrors {@code typescript/src/math/quarter-turn.ts} in the same order.
 *
 * @param quadrant whole quarter turns, modulo four
 * @param remainder what is left, in [-pi/4, pi/4]
 */
record QuarterTurn(int quadrant, double remainder) {

  private static final double PIO2 = 1.5707963267948966;
  private static final double PIO4 = 0.7853981633974483;

  /** pi/2 = P1 + P2 + P3 + TAIL; the first three carry 33 bits each. */
  private static final double PIO2_1 = 1.5707963267341256;

  private static final double PIO2_2 = 6.077100506303966e-11;
  private static final double PIO2_3 = 2.0222662487111665e-21;
  private static final double PIO2_TAIL = 8.4784276603689e-32;

  /** Up to 2^20 quarter turns, a 33-bit piece times the count is exact. */
  private static final double EXACT_PIECES_BELOW = 1647099;

  /** 2/pi in base 2^24, the first digit being the one right after the point. */
  private static final double[] TWO_OVER_PI = {
    10680707, 7228996, 1387004, 2578385, 16069853, 12639074, 9804092, 4427841, 16666979, 11263675,
    12935607, 2387514, 4345298, 14681673, 3074569, 13734428, 16653803, 1880361, 10960616, 8533493,
    3062596, 8710556, 7349940, 6258241, 3772886, 3769171, 3798172, 8675211, 12450088, 3874808,
    9961438, 366607, 15675153, 9132554, 7151469, 3571407, 2607881, 12013382, 4155038, 6285869,
    7677882, 13102053, 15825725, 473591, 9065106, 15363067, 6271263, 9264392, 5636912, 4652155,
    7056368, 13614112,
  };

  private static final double DIGIT = 16777216; // 2^24
  private static final double HALF_DIGIT = 8388608;

  /** Digits kept after the point: 168 bits, of which a double can cancel 62. */
  private static final int FRACTION_DIGITS = 7;

  /** Split a finite angle into quarter turns and a remainder. */
  static QuarterTurn of(double x) {
    double a = Math.abs(x);
    if (a <= PIO4) {
      return new QuarterTurn(0, x);
    }
    QuarterTurn turned = a < EXACT_PIECES_BELOW ? byPieces(a) : byDigits(a);
    if (x > 0) {
      return turned;
    }
    return new QuarterTurn((4 - turned.quadrant) % 4, -turned.remainder);
  }

  private static QuarterTurn byPieces(double a) {
    double k = Math.floor(a / PIO2 + 0.5);
    DoubleDouble r1 = DoubleDouble.twoSum(a - k * PIO2_1, -(k * PIO2_2));
    DoubleDouble r2 = DoubleDouble.twoSum(r1.hi(), -(k * PIO2_3));
    return new QuarterTurn(
        (int) (k % 4), r2.hi() + (r2.lo() + (r1.lo() - k * PIO2_TAIL)));
  }

  private static QuarterTurn byDigits(double a) {
    // a = whole * 2^exponent, with 53 bits in `whole`.
    double whole = a;
    int exponent = 0;
    while (whole >= 9007199254740992.0) {
      whole /= 2;
      exponent += 1;
    }
    while (whole < 4503599627370496.0) {
      whole *= 2;
      exponent -= 1;
    }
    // Line the point up with a digit boundary: 2^exponent = 2^shift * 2^(24*places).
    int places = Math.floorDiv(exponent, 24);
    int shift = exponent - 24 * places;
    double[] digits = new double[4];
    double rest = whole;
    double carry = 0;
    double scale = 1;
    for (int i = 0; i < shift; i += 1) {
      scale *= 2;
    }
    for (int l = 0; l < 4; l += 1) {
      double high = Math.floor(rest / DIGIT);
      double product = (rest - high * DIGIT) * scale + carry;
      carry = Math.floor(product / DIGIT);
      digits[l] = product - carry * DIGIT;
      rest = high;
    }

    // Column p holds the digits worth 2^(-24p). Column 0 is the whole turns, and everything above
    // it is a multiple of 2^24 quarter turns — of no interest.
    double[] columns = new double[FRACTION_DIGITS + 1];
    for (int p = 0; p <= FRACTION_DIGITS; p += 1) {
      double sum = 0;
      for (int l = 0; l < 4; l += 1) {
        int at = p + places + l - 1;
        if (at >= 0) {
          sum += digits[l] * TWO_OVER_PI[at];
        }
      }
      columns[p] = sum;
    }
    for (int p = FRACTION_DIGITS; p >= 1; p -= 1) {
      double over = Math.floor(columns[p] / DIGIT);
      columns[p] -= over * DIGIT;
      columns[p - 1] += over;
    }

    int quadrant = (int) (columns[0] % 4);
    // More than half a turn left over is less than half a turn short of the next.
    boolean isShort = columns[1] >= HALF_DIGIT;
    if (isShort) {
      quadrant = (quadrant + 1) % 4;
      for (int p = 1; p <= FRACTION_DIGITS; p += 1) {
        columns[p] = DIGIT - 1 - columns[p];
      }
    }
    DoubleDouble top =
        DoubleDouble.twoSum(pair(columns, 1) / DIGIT, pair(columns, 3) / DIGIT / DIGIT / DIGIT);
    double low = pair(columns, 5) / DIGIT / DIGIT / DIGIT / DIGIT / DIGIT;
    double remainder =
        DoubleDouble.twoSum(top.hi(), top.lo() + low).times(DoubleDouble.PIO2).hi();
    return new QuarterTurn(quadrant, isShort ? -remainder : remainder);
  }

  private static double pair(double[] columns, int p) {
    return columns[p] + columns[p + 1] / DIGIT;
  }
}
