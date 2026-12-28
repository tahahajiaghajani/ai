// Same language and semantics as the server's ConditionEvaluator (Core/Conditions/Condition.cs) and its SQL form
// (ConditionSql): the parity tests (conditions.test.ts over server/tests/Raval.Tests/Core/condition-cases.json) hold all three
// to the same answers.
import { normalize, enDigits } from "./persian";
import { fromTehran, toGregorian, toJalaali } from "./jalali";

export type Condition =
  | { all: Condition[] }
  | { any: Condition[] }
  | { not: Condition }
  | { field: string; op: string; value?: unknown; ref?: string };

export interface ConditionContext {
  userId?: string;
  username?: string;
  orgUnitId?: string;
  groups?: string[];
  attributes?: Record<string, unknown>;
  now?: Date;
  /** The request's network address (env.ip). */
  ip?: string;
  /** Path (root … unit) of an org unit, so "inMyUnitTree" on a single unit value sees sub-units as the server does. */
  unitPath?: (unitId: string) => string[] | undefined;
}

export const OPERATORS: { op: string; label: string; needsValue: boolean }[] = [
  { op: "eq", label: "برابر", needsValue: true },
  { op: "ne", label: "نابرابر", needsValue: true },
  { op: "gt", label: "بزرگ‌تر از", needsValue: true },
  { op: "gte", label: "بزرگ‌تر یا برابر", needsValue: true },
  { op: "lt", label: "کوچک‌تر از", needsValue: true },
  { op: "lte", label: "کوچک‌تر یا برابر", needsValue: true },
  { op: "contains", label: "شامل", needsValue: true },
  { op: "ncontains", label: "شامل نباشد", needsValue: true },
  { op: "startsWith", label: "شروع با", needsValue: true },
  { op: "in", label: "یکی از", needsValue: true },
  { op: "nin", label: "هیچ‌کدام از", needsValue: true },
  { op: "between", label: "بین", needsValue: true },
  { op: "empty", label: "خالی", needsValue: false },
  { op: "notEmpty", label: "خالی نباشد", needsValue: false },
  { op: "isMe", label: "خودم", needsValue: false },
  { op: "inMyUnit", label: "واحد من", needsValue: false },
  { op: "inMyUnitTree", label: "واحد من و زیرمجموعه", needsValue: false },
  { op: "inMyGroups", label: "گروه‌های من", needsValue: false },
  { op: "withinLastDays", label: "در n روز اخیر", needsValue: true },
  { op: "olderThanDays", label: "قدیمی‌تر از n روز", needsValue: true },
  { op: "inCidr", label: "در شبکهٔ", needsValue: true },
];

// ---------------------------------------------------------------- values

/** A JSON number by its text, as the server reads one: rows parsed from JSON text keep their numbers' source. */
class JsonNumber {
  constructor(readonly text: string) {}
}

const isNumber = (v: unknown) => typeof v === "number" || v instanceof JsonNumber;
const isObject = (v: unknown): v is Record<string, unknown> =>
  v !== null && typeof v === "object" && !Array.isArray(v) && !(v instanceof JsonNumber);

/** .NET's white space (char.IsWhiteSpace), which the server's IsBlank and Trim and its SQL (NonBlank) take — not
 * JavaScript's: \s and trim() take U+FEFF and leave U+0085. */
const WHITE = "\t\n\v\f\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000";
const WHITE_ONLY = new RegExp(`^[${WHITE}]*$`);
const WHITE_ENDS = new RegExp(`^[${WHITE}]+|[${WHITE}]+$`, "g");
const trim = (s: string) => s.replace(WHITE_ENDS, "");

/** A missing value, null, an empty array or object, or text of white space only (server: IsBlank). */
const blank = (v: unknown) =>
  v === null || v === undefined || (typeof v === "string" && WHITE_ONLY.test(v)) || (Array.isArray(v) && v.length === 0) ||
  (isObject(v) && Object.keys(v).length === 0);

/** Text as System.Text.Json writes it (the server's ToJsonString): everything but printable ASCII, and the quote, the
 * HTML-sensitive characters and the backslash, escaped — \u0022 for a quote, \u0627 for «ا». */
const netString = (s: string) =>
  '"' +
  s.replace(/[^\x20-\x7e]|["\\<>&'+`]/g, (ch) => {
    switch (ch) {
      case "\\": return "\\\\";
      case "\n": return "\\n";
      case "\r": return "\\r";
      case "\t": return "\\t";
      case "\b": return "\\b";
      case "\f": return "\\f";
      default: return "\\u" + ch.charCodeAt(0).toString(16).toUpperCase().padStart(4, "0");
    }
  }) +
  '"';

/** An array or object as the server's Str writes it: compact JSON, text escaped as System.Text.Json escapes it. */
function netJson(v: unknown): string {
  if (v === null || v === undefined) return "null";
  if (typeof v === "string") return netString(v);
  if (v instanceof JsonNumber) return v.text;
  if (typeof v !== "object") return typeof v === "number" && !isFinite(v) ? "null" : String(v);
  if (Array.isArray(v)) return "[" + v.map(netJson).join(",") + "]";
  return "{" + Object.entries(v).map(([k, x]) => netString(k) + ":" + netJson(x)).join(",") + "}";
}

/** A value's text (server: Str): text as it is, true or false, a number by its JSON text, an array or object as its JSON. */
const str = (v: unknown): string =>
  v === null || v === undefined ? "" : typeof v === "string" ? v : v instanceof JsonNumber ? v.text : typeof v === "object" ? netJson(v) : String(v);

// ---------------------------------------------------------------- numbers (ConditionEvaluator.Number, ExactNumber)

/** A number as PostgreSQL's numeric holds it: its sign, its significant digits and the place of the first one. */
interface Exact {
  sign: -1 | 0 | 1;
  digits: string;
  place: number;
}

/**
 * The exact number a JSON number's text writes (1.0 is 1, -0 is 0; 1e400 is not 2e400), or null when numeric cannot hold
 * it: more than 131072 digits before the point, more than 16383 after it as written, an exponent beyond ±1073741823.
 */
function exact(s: string): Exact | null {
  const m = /^(-?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?)(\d+))?$/.exec(s);
  if (!m) return null;
  const whole = m[2], fraction = m[3] ?? "";
  if (whole.length + fraction.length === 0) return null;
  const exp = (m[5] ?? "0").replace(/^0+(?=\d)/, "");
  if (exp.length > 10 || Number(exp) > 1073741823) return null;
  const exponent = m[4] === "-" ? -Number(exp) : Number(exp);
  if (Math.max(0, fraction.length - exponent) > 16383) return null;
  const digits = whole + fraction;
  const first = digits.search(/[1-9]/);
  if (first < 0) return { sign: 0, digits: "", place: 0 };
  const place = whole.length - 1 - first + exponent;
  return place >= 131072 ? null : { sign: m[1] === "-" ? -1 : 1, digits: digits.slice(first).replace(/0+$/, ""), place };
}

const sameExact = (a: Exact, b: Exact) => a.sign === b.sign && a.digits === b.digits && a.place === b.place;

function compareExact(a: Exact, b: Exact): number {
  if (a.sign !== b.sign) return a.sign < b.sign ? -1 : 1;
  if (a.sign === 0) return 0;
  if (a.place !== b.place) return a.place > b.place ? a.sign : -a.sign;
  const width = Math.max(a.digits.length, b.digits.length);
  const x = a.digits.padEnd(width, "0"), y = b.digits.padEnd(width, "0");
  return x === y ? 0 : x > y ? a.sign : -a.sign;
}

const NUMBER_TEXT = /^[ \t\n\v\f\r]*([-+]?)([0-9]*)(?:\.([0-9]*))?[ \t\n\v\f\r]*$/;

/**
 * A value as a number of the language, exactly (server: Number; SQL core.cond_number): a JSON number, or text of one as
 * people write it — Persian or Arabic digits, «٬» or "," between thousands, «٫» or "." before decimals, one sign, ASCII
 * white space around it, no exponent ("1e3" is text). Null for anything else, true and false included.
 */
function num(v: unknown): Exact | null {
  if (typeof v === "number") return exact(String(v));
  if (v instanceof JsonNumber) return exact(v.text);
  if (typeof v !== "string") return null;
  const m = NUMBER_TEXT.exec(enDigits(v).replace(/[,٬]/g, "").replace(/٫/g, "."));
  if (!m || m[2].length + (m[3]?.length ?? 0) === 0) return null;
  return exact((m[1] === "-" ? "-" : "") + m[2] + (m[3] !== undefined ? "." + m[3] : ""));
}

const toDouble = (n: Exact) => (n.sign === 0 ? 0 : Number(`${n.sign < 0 ? "-" : ""}0.${n.digits}e${n.place + 1}`));

// ---------------------------------------------------------------- dates (instants in microseconds, as PostgreSQL keeps them)

const leap = (y: number) => y % 4 === 0 && (y % 100 !== 0 || y % 400 === 0);
const daysInMonth = (y: number, m: number) => [31, leap(y) ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][m - 1];

/** A UTC wall time of the Gregorian calendar (years 1–9999) as microseconds since 1970. */
function micros(y: number, mo: number, d: number, hh = 0, mi = 0, ss = 0): bigint {
  const t = new Date(0);
  t.setUTCFullYear(y, mo - 1, d);
  t.setUTCHours(hh, mi, ss, 0);
  return BigInt(t.getTime()) * 1000n;
}

/** The first and the last instant .NET's DateTime holds (MinValue; MaxValue, to the microsecond). */
const MIN = micros(1, 1, 1);
const MAX = micros(9999, 12, 31, 23, 59, 59) + 999999n;

const STORED = /^([0-9]{4})-([0-9]{2})-([0-9]{2})(?:[T ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]+))?)?(Z|[-+][0-9]{2}(?::?[0-9]{2})?)?)?$/;

/** Minutes fromTehran takes from a Tehran wall-clock time given in microseconds as if it were UTC (lib/jalali). */
function wallOffset(wall: bigint): number {
  const ms = Number(wall >= 0n ? wall / 1000n : -((-wall + 999n) / 1000n));
  return (ms - fromTehran(ms)) / 60_000;
}

/**
 * A value as date fields store it — an ISO date or instant of the Gregorian calendar: 2025-10-07, 2025-10-07T10:00,
 * 2025-10-07 10:00:00.1234567Z, …+03:30, …+0330, …+03 — as its instant: a real day of its month, hours 00–23, minutes and
 * seconds 00–59, an offset up to 14:59, a second's fraction cut to microseconds; a date or time without an offset is
 * Tehran's wall clock (a date alone its Tehran midnight, as lib/jalali's parseInstant reads text). A year of 1200–1600 is
 * the Jalali calendar's. Null for anything else (server: StoredDate; SQL core.cond_date).
 */
function storedDate(v: unknown): bigint | null {
  if (typeof v !== "string") return null;
  const m = STORED.exec(v);
  if (!m) return null;
  const y = Number(m[1]), mo = Number(m[2]), d = Number(m[3]);
  if (y === 0 || (y >= 1200 && y <= 1600) || mo < 1 || mo > 12 || d < 1 || d > daysInMonth(y, mo)) return null;
  let hh = 0, mi = 0, ss = 0, us = 0;
  let offset: number | null = null;
  if (m[4] !== undefined) {
    hh = Number(m[4]);
    mi = Number(m[5]);
    ss = m[6] !== undefined ? Number(m[6]) : 0;
    if (hh > 23 || mi > 59 || ss > 59) return null;
    if (m[7] !== undefined) us = Number(m[7].padEnd(6, "0").slice(0, 6));
    if (m[8] === "Z") offset = 0;
    else if (m[8] !== undefined) {
      const z = m[8], oh = Number(z.slice(1, 3)), om = z.length > 3 ? Number(z.replace(":", "").slice(3)) : 0;
      if (oh > 14 || om > 59) return null;
      offset = (z[0] === "-" ? -1 : 1) * (oh * 60 + om);
    }
  }
  const wall = micros(y, mo, d, hh, mi, ss) + BigInt(us);
  const t = wall - BigInt(offset ?? wallOffset(wall)) * 60000000n;
  return t < MIN || t > MAX ? null : t;
}

/** A date a condition names: a Jalali day (the Tehran day from `start` to `end`, the next midnight) or an instant. */
type NamedDate = { start: number; end?: number };

const JALALI = /^([0-9]{4})[/-]([0-9]{1,2})[/-]([0-9]{1,2})(?:[ T]([0-9]{1,2}):([0-9]{2})(?::([0-9]{2}))?)?$/;

/** 1404/07/01, 1404-7-1, ۱۴۰۴/۰۷/۰۱ as its Tehran day; with a time (1404/07/01 08:30) as that instant; milliseconds since
 * 1970 (server: JalaliDate). */
export function jalaliDate(text: string): NamedDate | null {
  const m = JALALI.exec(trim(enDigits(text)));
  if (!m) return null;
  const y = Number(m[1]), mo = Number(m[2]), d = Number(m[3]);
  if (y < 1200 || y > 1600 || mo < 1 || mo > 12 || d < 1) return null;
  const g = toGregorian(y, mo, d);
  const back = toJalaali(g.gy, g.gm, g.gd);
  if (back.jy !== y || back.jm !== mo || back.jd !== d) return null; // no such day in that month
  if (m[4] !== undefined) {
    const hh = Number(m[4]), mm = Number(m[5]), ss = m[6] === undefined ? 0 : Number(m[6]);
    if (hh > 23 || mm > 59 || ss > 59) return null;
    return { start: fromTehran(Date.UTC(g.gy, g.gm - 1, g.gd, hh, mm)) + ss * 1000 };
  }
  return { start: fromTehran(Date.UTC(g.gy, g.gm - 1, g.gd)), end: fromTehran(Date.UTC(g.gy, g.gm - 1, g.gd + 1)) };
}

/** A date literal in microseconds: a Jalali day or time, or an ISO date or instant as storedDate reads it, its digits
 * Persian or Latin (server: DateLiteral). */
function dateLiteral(v: unknown): { start: bigint; end?: bigint } | null {
  if (typeof v !== "string") return null;
  const j = jalaliDate(v);
  if (j) return { start: BigInt(j.start) * 1000n, end: j.end === undefined ? undefined : BigInt(j.end) * 1000n };
  const t = storedDate(trim(enDigits(v)));
  return t === null ? null : { start: t };
}

/** A stored date against a date literal: before (-1), within its Jalali day or on its instant (0), after (1); null when
 * they are not a stored date and a date (server: DateOrder). */
function dateOrder(value: unknown, literal: unknown): number | null {
  const t = storedDate(value);
  const d = t === null ? null : dateLiteral(literal);
  if (t === null || !d) return null;
  if (t < d.start) return -1;
  if (d.end !== undefined) return t >= d.end ? 1 : 0;
  return t > d.start ? 1 : 0;
}

/** The instant n days before now (n a number of the language, else null), within the instants a date holds (server: Since). */
function since(days: unknown, nowMs: number): bigint | null {
  const n = num(days);
  if (!n) return null;
  const d = toDouble(n);
  const now = BigInt(nowMs) * 1000n;
  if (d >= Number(now - MIN) / 86400e6 - 1) return MIN;
  if (-d >= Number(MAX - now) / 86400e6 - 1) return MAX + 1n;
  const whole = Math.trunc(d);
  return now - BigInt(whole) * 86400000000n - BigInt(Math.trunc((d - whole) * 86400e6));
}

// ---------------------------------------------------------------- rows (ConditionEvaluator.Row, Holds, SameJson)

type Json = null | boolean | string | JsonNumber | Json[] | Map<string, Json>;

/** JSON text, its numbers kept as written (JsonNumber) where the engine gives their source; undefined when it is no JSON. */
function parseJson(text: string): unknown {
  try {
    const reviver = (_key: string, value: unknown, context?: { source?: string }) =>
      typeof value === "number" ? new JsonNumber(context?.source ?? String(value)) : value;
    return JSON.parse(text, reviver as (key: string, value: unknown) => unknown);
  } catch {
    return undefined;
  }
}

/** A value with its names and texts normalised; numbers by their text (a JavaScript number by its shortest form). */
function normalized(v: unknown): Json {
  if (v === null || v === undefined || typeof v === "boolean") return v ?? null;
  if (typeof v === "string") return normalize(v);
  if (typeof v === "number") return new JsonNumber(String(v));
  if (v instanceof JsonNumber) return v;
  if (Array.isArray(v)) return v.map(normalized);
  const o = new Map<string, Json>();
  for (const [k, x] of Object.entries(v as object)) o.set(normalize(k), normalized(x));
  return o;
}

/** A grid's row as conditions compare it: an object, given as one or as its JSON text, normalised; null when not one. */
function row(v: unknown): Map<string, Json> | null {
  if (typeof v === "string") {
    const text = normalize(v);
    if (!/^[ \t\r\n]*\{/.test(text)) return null;
    const parsed = parseJson(text);
    return isObject(parsed) ? (normalized(parsed) as Map<string, Json>) : null;
  }
  return isObject(v) ? (normalized(v) as Map<string, Json>) : null;
}

/** Whether PostgreSQL's jsonb can hold the value: no U+0000 in a name or a text, every number within numeric's range. */
function storable(v: Json): boolean {
  if (typeof v === "string") return !v.includes("\0");
  if (v instanceof JsonNumber) return exact(v.text) !== null;
  if (Array.isArray(v)) return v.every(storable);
  if (v instanceof Map) return [...v].every(([k, x]) => !k.includes("\0") && storable(x));
  return true;
}

/** Equality of normalised JSON values as jsonb has it: names and values, elements in order, numbers exactly. */
function sameJson(a: Json, b: Json): boolean {
  if (a instanceof JsonNumber || b instanceof JsonNumber) {
    const x = a instanceof JsonNumber ? exact(a.text) : null, y = b instanceof JsonNumber ? exact(b.text) : null;
    return x !== null && y !== null && sameExact(x, y);
  }
  if (Array.isArray(a) || Array.isArray(b)) return Array.isArray(a) && Array.isArray(b) && a.length === b.length && a.every((x, i) => sameJson(x, b[i]));
  if (a instanceof Map || b instanceof Map)
    return a instanceof Map && b instanceof Map && a.size === b.size && [...a].every(([k, x]) => b.has(k) && sameJson(x, b.get(k) as Json));
  return a === b;
}

/** The elements of a text that is the JSON of an array jsonb can hold (a text field or a variable holding such a text);
 * null for other values (server: ArrayText). */
function arrayText(text: unknown): unknown[] | null {
  if (typeof text !== "string" || !text.includes("[")) return null;
  const t = normalize(text);
  if (!/^[ \t\r\n]*\[/.test(t)) return null;
  const parsed = parseJson(t);
  return Array.isArray(parsed) && storable(normalized(parsed)) ? parsed : null;
}

/** Several values: a non-empty array, or a text that is the JSON of one (server: Several). */
const several = (v: unknown) => (Array.isArray(v) ? v.length > 0 : (arrayText(v)?.length ?? 0) > 0);

// ---------------------------------------------------------------- comparisons

/** Equality of two single values (server: EqualsLoose): a blank value equals a blank one only; a number equals a number or
 * text of that number, exactly, and nothing else (no yes/no, no list); other values as normalised text. */
function eqLoose(a: unknown, b: unknown): boolean {
  if (blank(a) || blank(b)) return blank(a) && blank(b);
  if (isNumber(a) || isNumber(b)) {
    const scalar = (v: unknown) => typeof v === "string" || isNumber(v);
    const x = scalar(a) && scalar(b) ? num(a) : null, y = x ? num(b) : null;
    return !!x && !!y && sameExact(x, y);
  }
  return normalize(str(a)) === normalize(str(b));
}

/** Whether an array holds the value: a row when an element is the same JSON value (a row jsonb cannot hold is held by
 * none, an element it cannot hold holds none), another value when an element that is no array or object equals it (server:
 * Holds). */
function holds(elements: unknown[], value: unknown): boolean {
  const r = row(value);
  if (!r) return elements.some((x) => !Array.isArray(x) && !isObject(x) && eqLoose(x, value));
  return storable(r) && elements.some((x) => {
    const e = row(x);
    return !!e && storable(e) && sameJson(e, r);
  });
}

/**
 * eq, ne, in and nin (server: Equal): a blank value equals a blank one only; an array equals a value it holds; an object
 * the same row; a text that is the JSON of a non-empty array nothing; a stored date a date literal on its instant or within
 * its Jalali day and nothing else; anything else as eqLoose has it.
 */
function equal(left: unknown, right: unknown): boolean {
  if (blank(right)) return blank(left);
  if (Array.isArray(left)) return holds(left, right);
  if (isObject(left)) {
    const l = row(left), r = row(right);
    return !!l && !!r && storable(l) && storable(r) && sameJson(l, r);
  }
  if (several(left)) return false;
  if (storedDate(left) !== null) return dateOrder(left, right) === 0;
  return eqLoose(left, right);
}

/** Ordering needs one value on each side: neither blank nor several, the row's no object; a stored date orders against a
 * date literal only and a JSON number against a number only (server: Orderable). */
const orderable = (left: unknown, right: unknown) =>
  !blank(left) && !blank(right) && !several(left) && !several(right) && !isObject(left) &&
  (storedDate(left) === null || dateLiteral(right) !== null) && (!isNumber(left) || num(right) !== null);

/** Numbers (and text of numbers) as numbers, a stored date against a date literal as instants, other text by code units, as
 * the server's ordinal comparison (not the browser's locale order). */
function cmp(a: unknown, b: unknown): number {
  const x = num(a), y = num(b);
  if (x && y) return compareExact(x, y);
  const o = dateOrder(a, b);
  if (o !== null) return o;
  const s1 = normalize(str(a)), s2 = normalize(str(b));
  return s1 < s2 ? -1 : s1 > s2 ? 1 : 0;
}

/** What contains asks: an array whether it holds the value, a text that is the JSON of an array a row it holds, other text
 * the value's text; an object holds nothing (server: Contains). */
function contains(left: unknown, right: unknown): boolean {
  if (Array.isArray(left)) return holds(left, right);
  if (isObject(left)) return false;
  const inText = row(right) ? arrayText(left) : null;
  return inText ? holds(inText, right) : normalize(str(left)).includes(normalize(str(right)));
}

function ref(path: string, ctx: ConditionContext): unknown {
  if (path.startsWith("user.attributes.")) return ctx.attributes?.[path.slice(16)];
  switch (path) {
    case "user.id": return ctx.userId;
    case "user.username": return ctx.username;
    case "user.orgUnitId": return ctx.orgUnitId;
    case "user.groups": return ctx.groups;
    case "env.now": return (ctx.now ?? new Date()).toISOString();
    case "env.ip": return ctx.ip;
    default: return undefined;
  }
}

// ---------------------------------------------------------------- networks

/** An IP address: four bytes for IPv4 (an IPv4-mapped IPv6 address is its IPv4 address), sixteen for IPv6. */
export interface IpAddress {
  v4: boolean;
  bytes: number[];
}

/** A network: its address with the bits after the prefix cleared. */
export interface IpNetwork extends IpAddress {
  prefix: number;
}

const DEC = /^[0-9]{1,3}$/;
const HEX = /^[0-9a-fA-F]{1,4}$/;

function ipv4(s: string): number[] | null {
  const parts = s.split(".");
  if (parts.length !== 4 || !parts.every((p) => DEC.test(p) && Number(p) <= 255)) return null;
  return parts.map(Number);
}

function ipv6(s: string): number[] | null {
  const halves = s.split("::");
  if (halves.length > 2) return null;
  // the groups of one side of "::" (or of the whole address); an IPv4 address only as the address's end
  const groups = (part: string, endsTheAddress: boolean): number[] | null => {
    if (part === "") return [];
    const items = part.split(":");
    const out: number[] = [];
    for (let i = 0; i < items.length; i++) {
      const g = items[i];
      if (endsTheAddress && i === items.length - 1 && g.includes(".")) {
        const four = ipv4(g);
        if (!four) return null;
        out.push((four[0] << 8) | four[1], (four[2] << 8) | four[3]);
      } else if (HEX.test(g)) out.push(parseInt(g, 16));
      else return null;
    }
    return out;
  };
  const head = groups(halves[0], halves.length === 1);
  const tail = halves.length === 2 ? groups(halves[1], true) : [];
  if (!head || !tail) return null;
  const count = head.length + tail.length;
  // without "::" all eight groups; with it at least one zero group is left out
  if (halves.length === 1 ? count !== 8 : count > 7) return null;
  return [...head, ...Array<number>(8 - count).fill(0), ...tail].flatMap((g) => [g >> 8, g & 0xff]);
}

/** The address of exactly this text (Latin digits, no white space), IPv4-mapped ones as IPv4. */
function exactAddress(s: string): IpAddress | null {
  const bytes = s.includes(":") ? ipv6(s) : ipv4(s);
  if (!bytes) return null;
  if (bytes.length === 16 && bytes.slice(0, 10).every((b) => b === 0) && bytes[10] === 0xff && bytes[11] === 0xff)
    return { v4: true, bytes: bytes.slice(12) };
  return { v4: bytes.length === 4, bytes };
}

/**
 * The IP address a text names, by the server's one grammar (Core/Security/Networks.cs, SQL core.cond_inet) for the allow
 * list, the network rules, API tokens and inCidr: IPv4 as four decimal numbers 0–255 (leading zeros are decimal), IPv6 as
 * eight groups of 1–4 hex digits with "::" once and an optional IPv4 end, no zone; ::ffff:a.b.c.d is a.b.c.d. Persian
 * digits are digits and white space around it (.NET's) is none of it. Null for anything else.
 */
export function address(text: unknown): IpAddress | null {
  return typeof text === "string" ? exactAddress(trim(enDigits(text))) : null;
}

/** The network an entry names — an address with an optional "/prefix" of 1–3 digits (≤ 32, ≤ 128), the bits after it
 * cleared — or null (server: Networks.TryParse). */
export function network(text: unknown): IpNetwork | null {
  if (typeof text !== "string") return null;
  const s = trim(enDigits(text));
  const slash = s.indexOf("/");
  const a = exactAddress(slash < 0 ? s : s.slice(0, slash));
  if (!a) return null;
  const bits = a.v4 ? 32 : 128;
  let prefix = bits;
  if (slash >= 0) {
    const p = s.slice(slash + 1);
    if (!DEC.test(p) || Number(p) > bits) return null;
    prefix = Number(p);
  }
  return { v4: a.v4, prefix, bytes: a.bytes.map((b, i) => b & mask(prefix, i)) };
}

/** The bits of byte i a prefix keeps. */
const mask = (prefix: number, i: number) => (0xff << (8 - Math.min(Math.max(prefix - i * 8, 0), 8))) & 0xff;

/** Whether the address is in the network: the same family and the same first prefix bits. */
export function inNetwork(a: IpAddress, n: IpNetwork): boolean {
  return a.v4 === n.v4 && a.bytes.every((b, i) => (b & mask(n.prefix, i)) === n.bytes[i]);
}

/** The networks inCidr is given: a text, or each text of a list, that names one (server: ConditionEvaluator.Cidrs). */
const cidrs = (right: unknown): IpNetwork[] =>
  (Array.isArray(right) ? right : [right]).map(network).filter((n): n is IpNetwork => n !== null);

export function evaluate(c: Condition | null | undefined, field: (name: string) => unknown, ctx: ConditionContext = {}): boolean {
  if (!c) return true;
  if ("all" in c) return c.all.every((x) => evaluate(x, field, ctx));
  if ("any" in c) return c.any.length === 0 || c.any.some((x) => evaluate(x, field, ctx));
  if ("not" in c) return !evaluate(c.not, field, ctx);
  const left = c.field.startsWith("user.") || c.field.startsWith("env.") ? ref(c.field, ctx) : field(c.field);
  const right = c.ref ? ref(c.ref, ctx) : c.value;
  const now = (ctx.now ?? new Date()).getTime();
  switch (c.op ?? "eq") {
    case "empty": return blank(left);
    case "notEmpty": return !blank(left);
    case "isMe": return str(left) === ctx.userId;
    case "inMyUnit": return !!ctx.orgUnitId && str(left) === ctx.orgUnitId;
    case "inMyUnitTree": {
      // the row's unit path contains the person's unit, or the row's unit is theirs or one below it
      const mine = ctx.orgUnitId;
      if (!mine) return false;
      if (Array.isArray(left)) return left.map(str).includes(mine);
      return str(left) === mine || (ctx.unitPath?.(str(left)) ?? []).includes(mine);
    }
    case "inMyGroups": return left !== null && left !== undefined && (ctx.groups ?? []).includes(str(left));
    // a stored date — no other text, number or list — against a number of days (no number: nothing)
    case "withinLastDays": { const d = storedDate(left), s = d === null ? null : since(right, now); return d !== null && s !== null && d >= s; }
    case "olderThanDays": { const d = storedDate(left), s = d === null ? null : since(right, now); return d !== null && s !== null && d < s; }
    case "in": return Array.isArray(right) && right.some((x) => equal(left, x));
    case "nin": return !Array.isArray(right) || !right.some((x) => equal(left, x));
    case "between":
      return Array.isArray(right) && right.length === 2 && orderable(left, right[0]) && orderable(left, right[1]) && cmp(left, right[0]) >= 0 && cmp(left, right[1]) <= 0;
    case "contains": return contains(left, right);
    case "ncontains": return !contains(left, right);
    // an array or an object is no text: it starts and ends with nothing
    case "startsWith": return !Array.isArray(left) && !isObject(left) && normalize(str(left)).startsWith(normalize(str(right)));
    case "endsWith": return !Array.isArray(left) && !isObject(left) && normalize(str(left)).endsWith(normalize(str(right)));
    case "eq": return equal(left, right);
    case "ne": return !equal(left, right);
    case "gt": return orderable(left, right) && cmp(left, right) > 0;
    case "gte": return orderable(left, right) && cmp(left, right) >= 0;
    case "lt": return orderable(left, right) && cmp(left, right) < 0;
    case "lte": return orderable(left, right) && cmp(left, right) <= 0;
    // a text holding an IP address in one of the networks given (no other value is an address)
    case "inCidr": {
      const at = typeof left === "string" ? address(left) : null;
      return at !== null && cidrs(right).some((n) => inNetwork(at, n));
    }
    default: return false;
  }
}
