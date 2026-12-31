/**
 * Independent check-digit validators for the identifier packs, by pack address.
 *
 * Every function here is written from the published rule and never from the pack's `<compute>`
 * body, so a pack that drops its check digit, or computes the wrong one, has something to
 * disagree with. `published` holds numbers that exist outside this repository — a company's own
 * number, or the specimen an authority or a public validator prints — and never a private
 * person's. A validator that does not accept them is wrong before any pack is.
 */

export interface CheckedPack {
  readonly valid: (value: string) => boolean;
  /** Numbers published elsewhere, written the way the pack writes them; empty where none is known. */
  readonly published: readonly string[];
}

const BASE36 = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ';
/** The alphabet without I and O, which several authorities leave out as unreadable. */
const NO_I_O = 'ABCDEFGHJKLMNPQRSTUVWXYZ';

/** Digit times weight, summed over as many positions as there are weights. */
function sum(value: string, weights: readonly number[]): number {
  return weights.reduce((acc, w, i) => acc + w * Number(value[i]), 0);
}

function luhn(value: string): boolean {
  let total = 0;
  for (let i = 0; i < value.length; i++) {
    const d = Number(value[value.length - 1 - i]) * (i % 2 === 1 ? 2 : 1);
    total += d > 9 ? d - 9 : d;
  }
  return total % 10 === 0;
}

/** The remainder mod 97 of a digit string too long for a number; ISO 7064 MOD 97-10 wants 1. */
function mod97(digits: string): number {
  let r = 0;
  for (const d of digits) r = (r * 10 + Number(d)) % 97;
  return r;
}

/** ISO 7064 MOD 11,10, the hybrid system Croatia, Serbia and Germany use. */
function mod11and10(value: string): boolean {
  let p = 10;
  for (const d of value.slice(0, -1)) {
    p = (p + Number(d)) % 10 || 10;
    p = (p * 2) % 11;
  }
  return (p + Number(value.slice(-1))) % 10 === 1;
}

function realDate(day: number, month: number, year: number): boolean {
  const d = new Date(Date.UTC(year, month - 1, day));
  return d.getUTCMonth() === month - 1 && d.getUTCDate() === day;
}

/** A DDMMYY block that is a real date in at least one century. */
function realShortDate(ddmmyy: string): boolean {
  const [d, m, y] = [0, 2, 4].map((i) => Number(ddmmyy.slice(i, i + 2)));
  return [1900, 2000].some((c) => realDate(d ?? 0, m ?? 0, c + (y ?? 0)));
}

// Verhoeff, built from its definition: the dihedral group D5 and one permutation applied again
// at every position.
const d5 = (a: number, b: number): number =>
  a < 5
    ? b < 5
      ? (a + b) % 5
      : 5 + ((a + b) % 5)
    : b < 5
      ? 5 + ((((a - b) % 5) + 5) % 5)
      : (((a - b) % 5) + 5) % 5;
const VERHOEFF_STEP = [1, 5, 7, 6, 2, 8, 3, 0, 9, 4];
function verhoeff(value: string): boolean {
  let c = 0;
  for (let i = 0; i < value.length; i++) {
    let d = Number(value[value.length - 1 - i]);
    for (let k = 0; k < i % 8; k++) d = VERHOEFF_STEP[d] ?? 0;
    c = d5(c, d);
  }
  return c === 0;
}

/** The Yugoslav personal number: DDMMGGG, register, serial, Modul 11. */
function jmbg(value: string): boolean {
  if (!/^\d{13}$/.test(value)) return false;
  const year = Number(value.slice(4, 7));
  const born = year < 800 ? 2000 + year : 1000 + year;
  if (!realDate(Number(value.slice(0, 2)), Number(value.slice(2, 4)), born)) return false;
  // The federal rule writes 0 where the arithmetic gives 10; some registers skip that serial.
  return modul11(value, [7, 6, 5, 4, 3, 2, 7, 6, 5, 4, 3, 2]);
}

/** The Yugoslav Modul 11: eleven less the remainder, with 10 and 11 both written 0. */
function modul11(value: string, weights: readonly number[]): boolean {
  const raw = 11 - (sum(value, weights) % 11);
  return (raw > 9 ? 0 : raw) === Number(value.slice(-1));
}

/** Two passes with shifted weights, the Baltic personal-code rule. */
function balticCheck(value: string): boolean {
  const n = value.length - 1;
  const first = Array.from({ length: n }, (_, i) => (i % 9) + 1);
  const second = Array.from({ length: n }, (_, i) => ((i + 2) % 9) + 1);
  let r = sum(value, first) % 11;
  if (r === 10) r = (sum(value, second) % 11) % 10;
  return r === Number(value[n]);
}

const digitsOnly = (value: string): string => value.replace(/\D/g, '');

/** Weights 7,3,1 repeating from the right, the sum closed to a multiple of ten. */
function sevenThreeOne(value: string): boolean {
  let total = Number(value.slice(-1));
  for (let i = 1; i < value.length; i++) {
    total += Number(value[value.length - 1 - i]) * ([7, 3, 1][(i - 1) % 3] ?? 0);
  }
  return total % 10 === 0;
}

const aba = (v: string): boolean =>
  /^\d{9}$/.test(v) && sum(v, [3, 7, 1, 3, 7, 1, 3, 7, 1]) % 10 === 0;

const israeli = (v: string): boolean => /^\d{9}$/.test(v) && luhn(v);

const thai = (v: string): boolean =>
  /^\d{13}$/.test(v) &&
  (11 - (sum(v, [13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2]) % 11)) % 10 === Number(v[12]);

const kennitala = (v: string): boolean =>
  /^\d{6}-?\d{4}$/.test(v) && sum(digitsOnly(v), [3, 2, 7, 6, 5, 4, 3, 2, 1]) % 11 === 0;

const czechoslovakAccount = (v: string): boolean =>
  /^\d{6}-\d{10}\/\d{4}$/.test(v) &&
  sum(v, [10, 5, 8, 4, 2, 1]) % 11 === 0 &&
  sum(v.slice(7), [6, 3, 7, 9, 10, 5, 8, 4, 2, 1]) % 11 === 0;

const birthNumber = (v: string): boolean =>
  /^\d{6}\/\d{4}$/.test(v) && Number(digitsOnly(v)) % 11 === 0;

/** The company number shared by Czechia and Slovakia. */
const ico = (v: string): boolean =>
  /^\d{8}$/.test(v) && (11 - (sum(v, [8, 7, 6, 5, 4, 3, 2]) % 11)) % 10 === Number(v[7]);

const eik = (v: string): boolean => {
  if (!/^\d{9}/.test(v)) return false;
  let r = sum(v, [1, 2, 3, 4, 5, 6, 7, 8]) % 11;
  if (r === 10) r = (sum(v, [3, 4, 5, 6, 7, 8, 9, 10]) % 11) % 10;
  return r === Number(v[8]);
};

const latvianPerson = (v: string): boolean => {
  const n = digitsOnly(v);
  return (
    /^\d{6}-\d{5}$/.test(v) &&
    ((1101 - sum(n, [1, 6, 3, 7, 9, 10, 5, 8, 4, 2])) % 11) % 10 === Number(n[10])
  );
};

const norwegianPerson = (v: string): boolean =>
  /^\d{11}$/.test(v) &&
  sum(v, [3, 7, 6, 1, 8, 9, 4, 5, 2, 1]) % 11 === 0 &&
  sum(v, [5, 4, 3, 2, 7, 6, 5, 4, 3, 2, 1]) % 11 === 0;

/** Weights 7, 3, 1 over and over, letters counted from A = 10: order 251 of the Interior Ministry. */
const belarusianPerson = (v: string): boolean =>
  /^\d{7}[A-Z]\d{3}[A-Z]{2}\d$/.test(v) &&
  [7, 3, 1, 7, 3, 1, 7, 3, 1, 7, 3, 1, 7].reduce(
    (acc, w, i) => acc + w * BASE36.indexOf(v[i] ?? ''),
    0,
  ) %
    10 ===
    Number(v[13]);

const japaneseCorporate = (v: string): boolean =>
  /^[1-9]\d{12}$/.test(v) &&
  9 - (sum(v.slice(1), [2, 1, 2, 1, 2, 1, 2, 1, 2, 1, 2, 1]) % 9) === Number(v[0]);

const korean13 = (v: string): boolean =>
  /^\d{13}$/.test(v) &&
  (11 - (sum(v, [2, 3, 4, 5, 6, 7, 8, 9, 2, 3, 4, 5]) % 11)) % 10 === Number(v[12]);

/** Taiwan: the letter becomes a two-digit number by a table that follows no order. */
const taiwanese = (v: string): boolean => {
  if (!/^[A-Z]\d{9}$/.test(v)) return false;
  const code = 10 + 'ABCDEFGHJKLMNPQRSTUVXYWZIO'.indexOf(v[0] ?? '');
  return sum(String(code) + v.slice(1), [1, 9, 8, 7, 6, 5, 4, 3, 2, 1, 1]) % 10 === 0;
};

const moldovan = (v: string): boolean =>
  /^\d{13}$/.test(v) && sum(v, [7, 3, 1, 7, 3, 1, 7, 3, 1, 7, 3, 1]) % 10 === Number(v[12]);

const nzIrd = (v: string): boolean => {
  const n = digitsOnly(v).padStart(9, '0');
  if (n.length !== 9) return false;
  let r = (11 - (sum(n, [3, 2, 7, 6, 5, 4, 3, 2]) % 11)) % 11;
  if (r === 10) r = (11 - (sum(n, [7, 4, 3, 2, 5, 2, 7, 6]) % 11)) % 11;
  return r === Number(n[8]);
};

/** ICAO 9303, the second line of a passport: four field checks and one over all of them. */
const passportLine = (v: string): boolean => {
  if (!/^[A-Z0-9<]{44}$/.test(v)) return false;
  const icao = (field: string): string => {
    let total = 0;
    for (let i = 0; i < field.length; i++) {
      total += Math.max(BASE36.indexOf(field[i] ?? ''), 0) * ([7, 3, 1][i % 3] ?? 0);
    }
    return String(total % 10);
  };
  const personal = v.slice(28, 42);
  const personalCheck = v[42] === '<' && /^<+$/.test(personal) ? '0' : v[42];
  return (
    icao(v.slice(0, 9)) === v[9] &&
    icao(v.slice(13, 19)) === v[19] &&
    icao(v.slice(21, 27)) === v[27] &&
    icao(personal) === personalCheck &&
    icao(v.slice(0, 10) + v.slice(13, 20) + v.slice(21, 43)) === v[43]
  );
};
const PASSPORT_SPECIMEN = 'L898902C36UTO7408122F1204159ZE184226B<<<<<10';

const canadianAccount = (v: string): boolean =>
  /^\d{9}(RC|RM|RP|RR|RT)\d{4}$/.test(v) && luhn(v.slice(0, 9));

const ghanaianTin = (v: string): boolean =>
  /^[PCGVQ]00\d{7}[\dX]$/.test(v) &&
  sum(v.slice(1), [1, 2, 3, 4, 5, 6, 7, 8, 9]) % 11 === '0123456789X'.indexOf(v[10] ?? '');

const voen = (v: string): boolean =>
  /^\d{9}[12]$/.test(v) && sum(v, [4, 1, 8, 6, 2, 7, 5, 3]) % 11 === Number(v[8]);

const uen = (v: string): boolean => {
  if (/^\d{8}[A-Z]$/.test(v)) {
    return 'XMKECAWLJDB'[sum(v, [10, 4, 9, 3, 8, 2, 7, 1]) % 11] === v[8];
  }
  if (/^\d{9}[A-Z]$/.test(v)) {
    return 'ZKCMDNERGWH'[sum(v, [10, 8, 6, 4, 9, 7, 5, 3, 1]) % 11] === v[9];
  }
  if (!/^T\d{2}[A-Z]{2}\d{4}[A-Z]$/.test(v)) return false;
  const alphabet = 'ABCDEFGHJKLMNPQRSTUVWX0123456789';
  const total = [4, 3, 5, 3, 10, 2, 2, 5, 7].reduce(
    (acc, w, i) => acc + w * alphabet.indexOf(v[i] ?? ''),
    0,
  );
  return alphabet[(total - 5) % 11] === v[9];
};

/** How many municipalities each of Guatemala's 22 departments has. */
const GUATEMALA = [
  17, 8, 16, 16, 13, 14, 19, 8, 24, 21, 9, 30, 32, 21, 8, 17, 14, 5, 11, 11, 7, 17,
];

const YU = ['1001939010017', '2001939010010', '0101006500006'];

/** Every country identifier with a check digit that is held to an independent rule here. */
export const CHECKED: Readonly<Record<string, CheckedPack>> = {
  // --- Asia-Pacific -----------------------------------------------------------------------
  'australia.docs.medicare': {
    valid: (v) => /^[2-6]\d{9}$/.test(v) && sum(v, [1, 3, 7, 9, 1, 3, 7, 9]) % 10 === Number(v[8]),
    published: ['2123456701'],
  },
  'australia.docs.tfn': {
    valid: (v) => /^\d{9}$/.test(v) && sum(v, [1, 4, 3, 7, 5, 8, 6, 9, 10]) % 11 === 0,
    published: ['123456782'],
  },
  'australia.tax.abn': {
    valid: (v) =>
      /^[1-9]\d{10}$/.test(v) && (sum(v, [10, 1, 3, 5, 7, 9, 11, 13, 15, 17, 19]) - 10) % 89 === 0,
    published: ['51824753556'],
  },
  'australia.tax.acn': {
    valid: (v) => /^\d{9}$/.test(v) && sum(v, [8, 7, 6, 5, 4, 3, 2, 1, 1]) % 10 === 0,
    published: ['004085616', '000000019'],
  },
  'bangladesh.finance.routingNumber': {
    // The remainder is the digit itself; this is not the American 3-7-1.
    valid: (v) => /^\d{9}$/.test(v) && sum(v, [5, 3, 9, 5, 3, 9, 5, 3]) % 10 === Number(v[8]),
    published: [],
  },
  'indonesia.tax.npwp': {
    valid: (v) =>
      /^\d{2}\.\d{3}\.\d{3}\.\d-\d{3}\.\d{3}$/.test(v) && luhn(digitsOnly(v).slice(0, 9)),
    published: ['01.000.013.1-093.000', '01.001.664.0-051.000', '01.001.609.5-093.000'],
  },
  'india.docs.aadhaar': {
    valid: (v) => /^[2-9]\d{11}$/.test(v) && verhoeff(v),
    published: ['234123412346'],
  },
  'india.tax.gstin': {
    valid: (v) => {
      if (!/^\d{2}[A-Z]{5}\d{4}[A-Z][1-9A-Z]Z[0-9A-Z]$/.test(v)) return false;
      let total = 0;
      for (let i = 0; i < 14; i++) {
        const p = BASE36.indexOf(v[i] ?? '') * (i % 2 === 0 ? 1 : 2);
        total += Math.floor(p / 36) + (p % 36);
      }
      return BASE36[(36 - (total % 36)) % 36] === v[14];
    },
    published: ['27AAPFU0939F1ZV'],
  },
  'japan.docs.myNumber': {
    valid: (v) => {
      if (!/^\d{12}$/.test(v)) return false;
      const r = sum(v, [6, 5, 4, 3, 2, 7, 6, 5, 4, 3, 2]) % 11;
      return (r <= 1 ? 0 : 11 - r) === Number(v[11]);
    },
    published: ['621498320257'],
  },
  'japan.tax.corporateNumber': { valid: japaneseCorporate, published: ['5835678256246'] },
  'japan.tax.vat': {
    valid: (v) => v.startsWith('T') && japaneseCorporate(v.slice(1)),
    published: ['T5835678256246'],
  },
  'south_korea.docs.rrn': { valid: korean13, published: ['9710139019902'] },
  'south_korea.docs.foreignerRegistration': { valid: korean13, published: ['9710139019902'] },
  'south_korea.docs.corporateNumber': {
    valid: (v) => /^\d{13}$/.test(v) && sum(v, [1, 2, 1, 2, 1, 2, 1, 2, 1, 2, 1, 2, 1]) % 10 === 0,
    published: ['1301110006246'],
  },
  'south_korea.tax.businessNumber': {
    valid: (v) =>
      /^\d{10}$/.test(v) &&
      (sum(v, [1, 3, 7, 1, 3, 7, 1, 3, 5, 1]) + Math.floor((Number(v[8]) * 5) / 10)) % 10 === 0,
    published: ['1168200276'],
  },
  'taiwan.docs.nationalId': { valid: taiwanese, published: ['A123456789'] },
  'taiwan.docs.uiNumber': { valid: taiwanese, published: ['A800000014'] },
  'taiwan.tax.ubn': {
    valid: (v) => {
      if (!/^\d{8}$/.test(v)) return false;
      const total = [1, 2, 1, 2, 1, 2, 4, 1].reduce((acc, w, i) => {
        const p = w * Number(v[i]);
        return acc + Math.floor(p / 10) + (p % 10);
      }, 0);
      // A 7 in the seventh place multiplies to 28, whose digits may count as 10 or as 1 + 0.
      return total % 10 === 0 || (v[6] === '7' && (total + 1) % 10 === 0);
    },
    published: ['11083673'],
  },
  'sri_lanka.finance.bankCode': {
    valid: (v) => /^\d{4}$/.test(v) && sum(v, [7, 3, 1, 1]) % 10 === 0,
    published: ['7278'],
  },
  'thailand.finance.promptPayId': {
    valid: (v) => (v.length === 10 ? /^0[689]\d{8}$/.test(v) : thai(v)),
    published: ['3100600445635'],
  },
  'thailand.docs.nationalId': { valid: thai, published: ['3100600445635'] },
  'thailand.tax.corporateTin': { valid: thai, published: ['3100600445635'] },
  'vietnam.tax.mst': {
    valid: (v) =>
      /^\d{10}$/.test(v) && 10 - (sum(v, [31, 29, 23, 19, 17, 13, 7, 5, 3]) % 11) === Number(v[9]),
    published: ['0100112437', '0300588569', '0101248141'],
  },
  'new_zealand.docs.ird': { valid: nzIrd, published: ['049091850'] },
  'new_zealand.docs.irdFormatted': { valid: nzIrd, published: ['049-091-850'] },
  'new_zealand.docs.nhi': {
    valid: (v) => {
      if (!/^[A-HJ-NP-Z]{3}(\d{4}|\d{2}[A-HJ-NP-Z]{2})$/.test(v)) return false;
      const value = (c: string): number => (/\d/.test(c) ? Number(c) : NO_I_O.indexOf(c) + 1);
      const total = [7, 6, 5, 4, 3, 2].reduce((acc, w, i) => acc + w * value(v[i] ?? ''), 0);
      const last = v[6] ?? '';
      if (/\d/.test(last)) return total % 11 !== 0 && (11 - (total % 11)) % 10 === Number(last);
      return total % 23 !== 0 && 23 - (total % 23) === value(last);
    },
    published: ['ZZZ0016', 'ZZZ0024', 'ZZZ00AC', 'ZBN77VL', 'ZDR69YX'],
  },
  'new_zealand.finance.account': {
    valid: (v) => {
      const m = /^(\d{2})-(\d{4})-(\d{7})-\d{2,3}$/.exec(v);
      if (m === null) return false;
      const [, bank = '', branch = '', body = ''] = m;
      if (bank === '08') return sum(body, [7, 6, 5, 4, 3, 2, 1]) % 11 === 0;
      return sum(branch + body, [6, 3, 7, 9, 0, 10, 5, 8, 4, 2, 1]) % 11 === 0;
    },
    published: ['01-0902-0068389-00', '08-6523-1954512-001', '01-0242-0100194-00'],
  },
  'philippines.finance.brstn': { valid: aba, published: ['111000025'] },
  'singapore.docs.fin': {
    // G adds 4 to the sum and M adds 3, and M has one letter of its own in the alphabet.
    valid: (v) => {
      if (!/^[FGM]\d{7}[A-Z]$/.test(v)) return false;
      const shift = 'F  MG'.indexOf(v[0] ?? '');
      const alphabet = v.startsWith('M') ? 'XWUTRQPNJLK' : 'XWUTRQPNMLK';
      return alphabet[(sum(v.slice(1), [2, 7, 6, 5, 4, 3, 2]) + shift) % 11] === v[8];
    },
    published: ['G5872776N'],
  },
  'singapore.docs.nric': {
    valid: (v) =>
      /^[ST]\d{7}[A-Z]$/.test(v) &&
      'JZIHGFEDCBA'[(sum(v.slice(1), [2, 7, 6, 5, 4, 3, 2]) + (v.startsWith('T') ? 4 : 0)) % 11] ===
        v[8],
    published: ['S1234567D'],
  },
  'singapore.tax.uen': { valid: uen, published: ['00192200M', '197401143C', 'T01FC6132D'] },
  'singapore.tax.vat': { valid: uen, published: ['00192200M', '197401143C', 'T01FC6132D'] },
  'singapore.vehicle.plate': {
    valid: (v) => {
      const m = /^([A-Z]{3})(\d{1,4})([A-Z])$/.exec(v);
      if (m === null) return false;
      const [, prefix = '', number = '', check] = m;
      const values = [
        ...prefix
          .slice(1)
          .split('')
          .map((c) => BASE36.indexOf(c) - 9),
        ...number.padStart(4, '0').split('').map(Number),
      ];
      const total = [9, 4, 5, 4, 3, 2].reduce((acc, w, i) => acc + w * (values[i] ?? 0), 0);
      return 'AZYXUTSRPMLKJHGEDCB'[total % 19] === check;
    },
    published: ['SBS9889U', 'SNB9538E'],
  },
  // --- Europe -----------------------------------------------------------------------------
  'azerbaijan.tax.voen': { valid: voen, published: ['1400057421', '1700767721', '9900003611'] },
  'azerbaijan.tax.vat': { valid: voen, published: ['1400057421', '1700767721', '9900003611'] },
  'belarus.docs.personalNumber': { valid: belarusianPerson, published: ['0000000A000PB2'] },
  'belarus.docs.unp': {
    valid: (v) =>
      /^[1-7]\d{8}$/.test(v) && sum(v, [29, 23, 19, 17, 13, 7, 5, 3]) % 11 === Number(v[8]),
    published: ['200988541', '100217336', '400051902'],
  },
  'bosnia_and_herzegovina.docs.jmbg': { valid: jmbg, published: YU },
  'bosnia_and_herzegovina.finance.account': {
    valid: (v) => /^\d{16}$/.test(v) && mod97(v) === 1,
    published: ['1990000000000023', '5550000000000018', '1321000185060197'],
  },
  'bosnia_and_herzegovina.tax.jib': {
    valid: (v) => /^4\d{12}$/.test(v) && modul11(v, [7, 6, 5, 4, 3, 2, 7, 6, 5, 4, 3, 2]),
    published: ['4200211100005', '4200225150005', '4402955260002'],
  },
  'bosnia_and_herzegovina.tax.vat': {
    // The VAT number is the JIB without its leading 4, and only checks once that is put back.
    valid: (v) => /^\d{12}$/.test(v) && modul11(`4${v}`, [7, 6, 5, 4, 3, 2, 7, 6, 5, 4, 3, 2]),
    published: ['200211100005', '200225150005'],
  },
  'bulgaria.docs.egn': {
    valid: (v) =>
      /^\d{10}$/.test(v) && (sum(v, [2, 4, 8, 5, 10, 9, 7, 3, 6]) % 11) % 10 === Number(v[9]),
    published: ['7523169263'],
  },
  'bulgaria.tax.eik': { valid: (v) => v.length === 9 && eik(v), published: ['175074752'] },
  'bulgaria.tax.bulstat': {
    valid: (v) => {
      if (!/^\d{13}$/.test(v) || !eik(v)) return false;
      let r = sum(v.slice(8), [2, 7, 3, 5]) % 11;
      if (r === 10) r = (sum(v.slice(8), [4, 9, 5, 7]) % 11) % 10;
      return r === Number(v[12]);
    },
    published: [],
  },
  'croatia.docs.oib': {
    valid: (v) => /^\d{11}$/.test(v) && mod11and10(v),
    published: ['33392005961'],
  },
  'croatia.tax.mbs': {
    valid: (v) => /^\d{9}$/.test(v) && mod11and10(v),
    published: ['080000014'],
  },
  'cyprus.tax.tic': {
    valid: (v) => {
      if (!/^\d{8}[A-Z]$/.test(v)) return false;
      const odd = [1, 0, 5, 7, 9, 13, 15, 17, 19, 21];
      let total = 0;
      for (let i = 0; i < 8; i++) {
        const d = Number(v[i]);
        total += i % 2 === 0 ? (odd[d] ?? 0) : d;
      }
      return String.fromCharCode(65 + (total % 26)) === v[8];
    },
    published: ['10259033P'],
  },
  'czechia.docs.rodneCislo': { valid: birthNumber, published: ['710319/2745'] },
  'czechia.finance.accountNumber': {
    valid: czechoslovakAccount,
    published: ['000019-2000145399/0800'],
  },
  'czechia.tax.ico': { valid: ico, published: ['25123891'] },
  'estonia.docs.isikukood': {
    valid: (v) => /^\d{11}$/.test(v) && balticCheck(v),
    published: ['36805280109'],
  },
  'estonia.docs.registrikood': {
    valid: (v) => /^\d{8}$/.test(v) && balticCheck(v),
    published: ['12345678'],
  },
  'estonia.finance.accountNumber': {
    valid: (v) => /^\d{12}$/.test(v) && sevenThreeOne(v),
    published: ['221013264447'],
  },
  'estonia.finance.referenceNumber': {
    valid: (v) => /^\d{2,20}$/.test(v) && sevenThreeOne(v),
    published: ['121312952'],
  },
  'hungary.docs.taj': {
    valid: (v) => /^\d{9}$/.test(v) && sum(v, [3, 7, 3, 7, 3, 7, 3, 7]) % 10 === Number(v[8]),
    published: ['673457015'],
  },
  'hungary.docs.szemelyiAzonosito': {
    // Weighted 1-10 for people born up to 1996, 10-1 from 1997 on.
    valid: (v) => {
      if (!/^[1-4]\d{10}$/.test(v)) return false;
      const early = v < '3' && Number(v.slice(1, 3)) < 97;
      const weights = Array.from({ length: 10 }, (_, i) => (early ? i + 1 : 10 - i));
      return sum(v, weights) % 11 === Number(v[10]);
    },
    published: [],
  },
  'hungary.finance.account': {
    valid: (v) =>
      /^\d{8}-\d{8}$/.test(v) &&
      sum(v, [9, 7, 3, 1, 9, 7, 3, 1]) % 10 === 0 &&
      sum(v.slice(9), [9, 7, 3, 1, 9, 7, 3, 1]) % 10 === 0,
    published: ['10032000-06056353'],
  },
  'hungary.tax.adoazonosito': {
    valid: (v) => /^8\d{9}$/.test(v) && sum(v, [1, 2, 3, 4, 5, 6, 7, 8, 9]) % 11 === Number(v[9]),
    published: ['8123456786'],
  },
  'hungary.tax.adoszam': {
    valid: (v) => /^\d{8}-[1-5]-\d{2}$/.test(v) && sum(v, [9, 7, 3, 1, 9, 7, 3, 1]) % 10 === 0,
    published: ['10625790-4-44', '10537914-4-44'],
  },
  'iceland.docs.kennitala': { valid: kennitala, published: ['450401-3150'] },
  'iceland.docs.kennitalaCompany': { valid: kennitala, published: ['450401-3150'] },
  'iceland.docs.kennitalaDigits': { valid: kennitala, published: ['4504013150'] },
  'ireland.docs.pps': {
    valid: (v) =>
      /^\d{7}[A-W]$/.test(v) &&
      'WABCDEFGHIJKLMNOPQRSTUV'[sum(v, [8, 7, 6, 5, 4, 3, 2]) % 23] === v[7],
    published: ['6433435F'],
  },
  'ireland.tax.vat': {
    valid: (v) =>
      /^IE\d{7}[A-W]$/.test(v) &&
      'WABCDEFGHIJKLMNOPQRSTUV'[sum(v.slice(2), [8, 7, 6, 5, 4, 3, 2]) % 23] === v[9],
    published: ['IE6388047V', 'IE8256796U', 'IE6433435F'],
  },
  'denmark.tax.vat': {
    valid: (v) => /^DK[1-9]\d{7}$/.test(v) && sum(v.slice(2), [2, 7, 6, 5, 4, 3, 2, 1]) % 11 === 0,
    published: ['DK24256790', 'DK54562519', 'DK13585628'],
  },
  'netherlands.tax.vat': {
    valid: (v) =>
      /^NL\d{9}B(?!00)\d{2}$/.test(v) && sum(v.slice(2), [9, 8, 7, 6, 5, 4, 3, 2, -1]) % 11 === 0,
    published: ['NL805734958B01', 'NL820471616B01', 'NL810433941B01'],
  },
  'latvia.docs.personasKodsPre2017': { valid: latvianPerson, published: ['161175-19997'] },
  'latvia.docs.personasKods32': { valid: latvianPerson, published: ['161175-19997'] },
  'latvia.docs.personasKods': { valid: latvianPerson, published: ['161175-19997'] },
  'latvia.docs.registracijasNumurs': {
    valid: (v) => /^[4-9]\d{10}$/.test(v) && sum(v, [9, 1, 4, 8, 3, 10, 2, 5, 7, 6, 1]) % 11 === 3,
    published: ['40003521600'],
  },
  'lithuania.docs.asmensKodas': {
    valid: (v) => /^\d{11}$/.test(v) && balticCheck(v),
    published: ['33309240064'],
  },
  'lithuania.docs.imonesKodas': {
    valid: (v) => /^\d{9}$/.test(v) && balticCheck(v),
    published: ['119511515'],
  },
  'luxembourg.docs.matricule': {
    valid: (v) =>
      /^\d{13}$/.test(v) && luhn(v.slice(0, 12)) && verhoeff(v.slice(0, 11) + v.slice(12)),
    published: ['1893120105732'],
  },
  'moldova.docs.idnp': { valid: moldovan, published: ['1002600003778'] },
  'moldova.tax.idno': { valid: moldovan, published: ['1002600003778', '1008600038413'] },
  'montenegro.docs.jmbg': { valid: jmbg, published: YU },
  'north_macedonia.docs.embg': { valid: jmbg, published: YU },
  'north_macedonia.finance.account': {
    valid: (v) => /^\d{3}-\d{10}-\d{2}$/.test(v) && mod97(digitsOnly(v)) === 1,
    published: ['300-0000019022-06', '200-0009095303-86'],
  },
  'north_macedonia.tax.edb': {
    valid: (v) => /^4\d{12}$/.test(v) && modul11(v, [7, 6, 5, 4, 3, 2, 7, 6, 5, 4, 3, 2]),
    published: ['4030946257762', '4030997339640', '4030989254937'],
  },
  'norway.docs.fodselsnummer': { valid: norwegianPerson, published: ['15108695088'] },
  'norway.docs.dnummer': { valid: norwegianPerson, published: ['15108695088'] },
  'norway.docs.testFodselsnummer': { valid: norwegianPerson, published: ['15108695088'] },
  'norway.docs.organisasjonsnummer': {
    valid: (v) => /^\d{9}$/.test(v) && sum(v, [3, 2, 7, 6, 5, 4, 3, 2, 1]) % 11 === 0,
    published: ['988077917'],
  },
  'norway.finance.accountNumber': {
    valid: (v) => /^\d{11}$/.test(v) && sum(v, [5, 4, 3, 2, 7, 6, 5, 4, 3, 2, 1]) % 11 === 0,
    published: ['86011117947'],
  },
  'portugal.docs.cc': {
    valid: (v) => {
      if (!/^\d{8} \d [A-Z]{2}\d$/.test(v)) return false;
      const n = v.replace(/ /g, '');
      const raw = 11 - (sum(n, [9, 8, 7, 6, 5, 4, 3, 2]) % 11);
      if ((raw > 9 ? 0 : raw) !== Number(n[8])) return false;
      let total = 0;
      for (let i = 0; i < 12; i++) {
        const value = BASE36.indexOf(n[i] ?? '') * (i % 2 === 0 ? 2 : 1);
        total += i % 2 === 0 && value > 9 ? value - 9 : value;
      }
      return total % 10 === 0;
    },
    published: ['00000000 0 ZZ4'],
  },
  'romania.docs.cnp': {
    valid: (v) =>
      /^\d{13}$/.test(v) &&
      '01234567891'[sum(v, [2, 7, 9, 1, 4, 6, 3, 5, 8, 2, 7, 9]) % 11] === v[12],
    published: ['1630615123457'],
  },
  'romania.tax.cui': {
    valid: (v) =>
      /^[1-9]\d{1,9}$/.test(v) &&
      ((sum(v.slice(0, -1).padStart(9, '0'), [7, 5, 3, 2, 1, 7, 5, 3, 2]) * 10) % 11) % 10 ===
        Number(v.slice(-1)),
    published: ['18547290'],
  },
  'serbia.docs.jmbg': { valid: jmbg, published: YU },
  'serbia.docs.ebs': { valid: jmbg, published: YU },
  'serbia.finance.account': {
    valid: (v) => /^\d{3}-\d{13}-\d{2}$/.test(v) && mod97(digitsOnly(v)) === 1,
    published: ['908-0000000016001-87', '908-0000000020501-70'],
  },
  'serbia.tax.maticniBroj': {
    valid: (v) => /^\d{8}$/.test(v) && modul11(v, [2, 7, 6, 5, 4, 3, 2]),
    published: ['07759231', '07737068', '17335600'],
  },
  'serbia.tax.pib': {
    valid: (v) => /^\d{9}$/.test(v) && mod11and10(v),
    published: ['101134702', '100002887'],
  },
  'serbia.tax.vat': {
    valid: (v) => /^\d{9}$/.test(v) && mod11and10(v),
    published: ['101134702', '100002887'],
  },
  'slovakia.docs.rodneCislo': { valid: birthNumber, published: ['710319/2745'] },
  'slovakia.finance.accountNumber': {
    valid: czechoslovakAccount,
    published: ['000019-8742637541/1200'],
  },
  'slovakia.tax.dic': {
    valid: (v) => /^\d{10}$/.test(v) && Number(v) % 11 === 0,
    published: ['2022749619'],
  },
  'slovakia.tax.ico': { valid: ico, published: ['36421928'] },
  'slovenia.docs.emso': { valid: jmbg, published: YU },
  'slovenia.tax.davcnaStevilka': {
    valid: (v) => {
      const r = sum(v, [8, 7, 6, 5, 4, 3, 2]) % 11;
      return /^[1-9]\d{7}$/.test(v) && r !== 0 && (11 - r) % 10 === Number(v[7]);
    },
    published: ['50223054', '82646716'],
  },
  'slovenia.tax.maticnaStevilka': {
    valid: (v) => {
      const r = sum(v, [7, 6, 5, 4, 3, 2]) % 11;
      return /^\d{7}$/.test(v) && r !== 0 && (11 - r) % 10 === Number(v[6]);
    },
    published: ['5043611', '5063345'],
  },
  'turkey.docs.tckn': {
    valid: (v) => {
      if (!/^[1-9]\d{10}$/.test(v)) return false;
      const tenth = sum(v, [7, -1, 7, -1, 7, -1, 7, -1, 7]) % 10;
      return (
        (tenth + 10) % 10 === Number(v[9]) &&
        sum(v, [1, 1, 1, 1, 1, 1, 1, 1, 1, 1]) % 10 === Number(v[10])
      );
    },
    published: ['17291716060'],
  },
  'turkey.tax.vkn': {
    valid: (v) => {
      if (!/^\d{10}$/.test(v)) return false;
      let total = 0;
      for (let i = 0; i < 9; i++) {
        const moved = (Number(v[i]) + 9 - i) % 10;
        // 9 doubled any number of times is still 0 mod 9, and the rule writes that 0 as 9.
        if (moved !== 0) total += (moved * 2 ** (9 - i)) % 9 || 9;
      }
      return (10 - (total % 10)) % 10 === Number(v[9]);
    },
    published: ['4540536920'],
  },
  'ukraine.docs.unzr': {
    valid: (v) =>
      /^\d{8}-\d{5}$/.test(v) &&
      sum(digitsOnly(v), [7, 3, 1, 7, 3, 1, 7, 3, 1, 7, 3, 1]) % 10 === Number(v[13]),
    published: [],
  },
  'ukraine.tax.edrpou': {
    valid: (v) => {
      if (!/^\d{8}$/.test(v)) return false;
      const middle = v >= '30000000' && v < '60000000';
      const weights = middle ? [7, 1, 2, 3, 4, 5, 6] : [1, 2, 3, 4, 5, 6, 7];
      let r = sum(v, weights) % 11;
      if (r === 10) {
        r =
          (sum(
            v,
            weights.map((w) => w + 2),
          ) %
            11) %
          10;
      }
      return r === Number(v[7]);
    },
    published: ['32855961', '00032129'],
  },
  'ukraine.tax.rnokpp': {
    valid: (v) =>
      /^\d{10}$/.test(v) &&
      (((sum(v, [-1, 5, 7, 9, 4, 6, 10, 5, 7]) % 11) + 11) % 11) % 10 === Number(v[9]),
    published: ['1759013776'],
  },
  'united_kingdom.docs.nhs': {
    valid: (v) => /^\d{10}$/.test(v) && sum(v, [10, 9, 8, 7, 6, 5, 4, 3, 2, 1]) % 11 === 0,
    published: ['9434765870'],
  },
  'united_kingdom.tax.utr': {
    valid: (v) =>
      /^\d{10}$/.test(v) &&
      '21987654321'[sum(v.slice(1), [6, 7, 8, 9, 10, 5, 4, 3, 2]) % 11] === v[0],
    published: ['2234567890', '2108834503', '1097172564'],
  },
  'uzbekistan.docs.pinfl': {
    valid: (v) =>
      /^\d{14}$/.test(v) && sum(v, [7, 3, 1, 7, 3, 1, 7, 3, 1, 7, 3, 1, 7]) % 10 === Number(v[13]),
    published: ['31210932040247', '40201902050010'],
  },
  // --- the Americas -----------------------------------------------------------------------
  'canada.docs.health_card': {
    valid: (v) => /^\d{4}-\d{3}-\d{3} [A-Z]{2}$/.test(v) && luhn(digitsOnly(v)),
    published: [],
  },
  'canada.tax.bn': {
    valid: (v) => /^\d{9}$/.test(v) && luhn(v),
    published: ['123026635', '100007780', '800500001'],
  },
  'canada.tax.program_account': {
    valid: canadianAccount,
    published: ['123026635RC0001', '100007780RC0001', '800500001RC0001'],
  },
  'canada.tax.gst': {
    valid: (v) => v.endsWith('RT0001') && canadianAccount(v),
    published: ['123026635RT0001', '100007780RT0001'],
  },
  'el_salvador.tax.nit': {
    valid: (v) => {
      if (!/^[01]\d{13}$/.test(v) || !realShortDate(v.slice(4, 10))) return false;
      if (Number(v.slice(10, 13)) <= 100) return false;
      return modul11(v, [2, 7, 6, 5, 4, 3, 2, 7, 6, 5, 4, 3, 2]);
    },
    published: ['06140507071048', '06141104161078', '06141002151035'],
  },
  'guatemala.docs.cui': {
    valid: (v) => {
      const municipality = Number(v.slice(11));
      return (
        /^\d{13}$/.test(v) &&
        sum(v, [2, 3, 4, 5, 6, 7, 8, 9]) % 11 === Number(v[8]) &&
        municipality >= 1 &&
        municipality <= (GUATEMALA[Number(v.slice(9, 11)) - 1] ?? 0)
      );
    },
    published: ['1924118530114', '3463426000101', '2643138600101'],
  },
  'guatemala.tax.nit': {
    valid: (v) => {
      if (!/^[1-9]\d{0,10}[\dK]$/.test(v)) return false;
      let total = '0123456789K'.indexOf(v.slice(-1));
      for (let i = 1; i < v.length; i++) total += Number(v[v.length - 1 - i]) * (i + 1);
      return total % 11 === 0;
    },
    published: ['576937K', '39525503', '71080'],
  },
  'puerto_rico.finance.aba_routing': { valid: aba, published: ['111000025'] },
  // --- Africa and the Middle East ---------------------------------------------------------
  'equatorial_guinea.finance.account': {
    // The franc-zone account: the whole number is divisible by 97.
    valid: (v) => /^\d{23}$/.test(v) && mod97(v) === 0,
    published: ['30006000011234567890189'],
  },
  'ghana.tax.tin': {
    valid: (v) => v.startsWith('P') && ghanaianTin(v),
    published: ['P0012345679'],
  },
  'ghana.tax.tinCorporate': {
    valid: ghanaianTin,
    published: ['C0000803561', 'C0002147866', 'C000261992X'],
  },
  'iran.docs.codeMelli': {
    valid: (v) => {
      const r = sum(v, [10, 9, 8, 7, 6, 5, 4, 3, 2]) % 11;
      return /^\d{10}$/.test(v) && (r < 2 ? r : 11 - r) === Number(v[9]);
    },
    published: ['0499370899'],
  },
  'iran.tax.shenaseMelli': {
    valid: (v) => {
      if (!/^\d{11}$/.test(v)) return false;
      const shift = Number(v[9]) + 2;
      const total = [29, 27, 23, 19, 17, 29, 27, 23, 19, 17].reduce(
        (acc, w, i) => acc + w * (Number(v[i]) + shift),
        0,
      );
      return (total % 11) % 10 === Number(v[10]);
    },
    published: ['10380284790', '10100360794'],
  },
  'israel.docs.teudatZehut': { valid: israeli, published: ['039337423'] },
  'israel.tax.companyNumber': { valid: israeli, published: ['516179157'] },
  'israel.tax.vat': { valid: israeli, published: ['516179157'] },
  'kuwait.docs.civilId': {
    valid: (v) =>
      /^[23]\d{11}$/.test(v) &&
      realDate(
        Number(v.slice(5, 7)),
        Number(v.slice(3, 5)),
        (v.startsWith('2') ? 1900 : 2000) + Number(v.slice(1, 3)),
      ) &&
      11 - (sum(v, [2, 1, 6, 3, 7, 9, 10, 5, 8, 4, 2]) % 11) === Number(v[11]),
    published: ['286101901541', '300092400929', '282040701483'],
  },
  'mauritius.docs.nid': {
    valid: (v) => {
      if (!/^[A-Z]\d{12}[0-9A-G]$/.test(v) || !realShortDate(v.slice(1, 7))) return false;
      let total = 0;
      for (let i = 0; i < 14; i++) total += (14 - i) * BASE36.indexOf(v[i] ?? '');
      return total % 17 === 0;
    },
    published: ['A0503022303817', 'B120106274060E', 'D110163477627F'],
  },
  'nigeria.finance.nubanWithBank': {
    valid: (v) =>
      /^\d{3} \d{10}$/.test(v) &&
      sum(digitsOnly(v), [3, 7, 3, 3, 7, 3, 3, 7, 3, 3, 7, 3, 1]) % 10 === 0,
    published: ['058 0016563228'],
  },
  'mozambique.docs.nuit': {
    valid: (v) =>
      /^\d{9}$/.test(v) && '01234567891'[sum(v, [8, 9, 4, 5, 6, 7, 8, 9]) % 11] === v[8],
    published: ['400339910', '400005834', '500024240'],
  },
  'south_africa.docs.id': {
    valid: (v) => /^\d{13}$/.test(v) && luhn(v),
    published: ['7503305044089'],
  },
  'south_africa.tax.taxRef': {
    valid: (v) => /^[01239]\d{9}$/.test(v) && luhn(v),
    published: ['0001339050', '0667056642', '0843089848'],
  },
  'tanzania.tax.tin': {
    valid: (v) => /^1\d{8}$/.test(v) && sum(v, [8, 9, 4, 5, 6, 7, 8, 9]) % 11 === Number(v[8]),
    published: ['100181517', '165046420'],
  },
  'zimbabwe.docs.nationalId': {
    valid: (v) => {
      const m = /^(\d{2})-(\d{6,7})([A-Z]) \d{2}$/.exec(v);
      if (m === null) return false;
      const [, office = '', number = '', check] = m;
      return 'ZABCDEFGHJKLMNPQRSTVWXY'[Number(office + number) % 23] === check;
    },
    published: [],
  },
  // --- numbers with an international rule ---------------------------------------------------
  'armenia.product.barcode': {
    valid: (v) => /^\d{13}$/.test(v) && sum(v, [1, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1, 3, 1]) % 10 === 0,
    published: ['9780471117094'],
  },
  'bhutan.docs.passportMrz': { valid: passportLine, published: [PASSPORT_SPECIMEN] },
  'laos.docs.passportMrz': { valid: passportLine, published: [PASSPORT_SPECIMEN] },
  'myanmar.docs.passportMrz': { valid: passportLine, published: [PASSPORT_SPECIMEN] },
};

/** ISO 13616: country and check digits moved to the end, letters as numbers, mod 97 is 1. */
export function ibanValid(value: string): boolean {
  if (!/^[A-Z]{2}\d{2}[A-Z0-9]{11,30}$/.test(value)) return false;
  const moved = value.slice(4) + value.slice(0, 4);
  return mod97(moved.replace(/[A-Z]/g, (c) => String(BASE36.indexOf(c)))) === 1;
}
