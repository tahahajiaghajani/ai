// Same language and semantics as the server's ConditionEvaluator (Core/Conditions/Condition.cs).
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
];

const blank = (v: unknown) =>
  v === null || v === undefined || (typeof v === "string" && v.trim() === "") || (Array.isArray(v) && v.length === 0) ||
  (typeof v === "object" && !Array.isArray(v) && !(v instanceof JsonNumber) && Object.keys(v as object).length === 0);
const str = (v: unknown) => (v === null || v === undefined ? "" : typeof v === "object" ? JSON.stringify(v) : String(v));
const num = (v: unknown): number | null => {
  if (typeof v === "number") return v;
  if (typeof v === "string" && v.trim() !== "") {
    const n = Number(enDigits(v).replace(/[,٬]/g, ""));
    return isFinite(n) ? n : null;
  }
  return null;
};
const date = (v: unknown): number | null => {
  if (typeof v !== "string" || !/^\d{4}-\d{2}-\d{2}/.test(v)) return null;
  const t = Date.parse(v);
  return isNaN(t) ? null : t;
};

/** A date a condition names: a Jalali day (the Tehran day from `start` to `end`, the next midnight) or an instant. */
type NamedDate = { start: number; end?: number };

const JALALI = /^([0-9]{4})[/-]([0-9]{1,2})[/-]([0-9]{1,2})(?:[ T]([0-9]{1,2}):([0-9]{2})(?::([0-9]{2}))?)?$/;

/** 1404/07/01, 1404-7-1, ۱۴۰۴/۰۷/۰۱ as its Tehran day; with a time (1404/07/01 08:30) as that instant (server: JalaliDate). */
export function jalaliDate(text: string): NamedDate | null {
  const m = JALALI.exec(enDigits(text).trim());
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

/** A value as date fields store it — ISO, a Gregorian year (not 1200–1600) — as its instant; a date alone and a time
 * without a zone are UTC, as the server reads them (server: StoredDate). An array, or the JSON text of one, is none. */
const storedDate = (v: unknown): number | null => {
  if (typeof v !== "string" || !/^[0-9]{4}-[0-9]{2}-[0-9]{2}/.test(v)) return null;
  const year = v.slice(0, 4);
  if (year >= "1200" && year <= "1600") return null;
  const text = v.length === 10 ? `${v}T00:00:00Z` : /(?:[zZ]|[+-][0-9]{2}:?[0-9]{2})$/.test(v) ? v : `${v}Z`;
  const t = Date.parse(text);
  return isNaN(t) ? null : t;
};

/** A literal as a date: a Jalali day or time, or an ISO date or instant (server: DateLiteral). */
const dateLiteral = (v: unknown): NamedDate | null => {
  if (typeof v !== "string") return null;
  const j = jalaliDate(v);
  if (j) return j;
  const t = storedDate(v);
  return t === null ? null : { start: t };
};

/** A stored date against a date literal: before (-1), within its Jalali day or on its instant (0), after (1); null when
 * they are not a stored date and a date (server: DateOrder). */
const dateOrder = (value: unknown, literal: unknown): number | null => {
  const t = storedDate(value);
  if (t === null) return null;
  const d = dateLiteral(literal);
  if (!d) return null;
  if (t < d.start) return -1;
  if (d.end !== undefined) return t >= d.end ? 1 : 0;
  return t > d.start ? 1 : 0;
};

// a number equals a number or text of that number; two texts are equal as normalised text, as the server's evaluator and a
// text column in SQL compare them (09121234567 is not 9121234567, 1,500 not 1500)
const eq = (a: unknown, b: unknown) => {
  if (blank(a) || blank(b)) return blank(a) && blank(b);
  const x = num(a), y = num(b);
  if ((typeof a === "number" || typeof b === "number") && x !== null && y !== null) return x === y;
  return normalize(str(a)) === normalize(str(b));
};
// eq, ne, in and nin (server: Equal): a stored date equals a date literal on its instant or within its Jalali day, anything
// else as eq has it; an array (tags, a multi-select, a grid's rows) holds values but is no single value, nor is a text that
// is the JSON of a non-empty array — it equals none, no date and no number either, an empty array only a blank value
// (contains asks what it holds)
const equal = (left: unknown, right: unknown) => {
  if (several(left)) return false;
  const o = dateOrder(left, right);
  return o !== null ? o === 0 : eq(left, right);
};
// ordering needs one value on each side — not blank, not several (the row's or the literal's) — before any rule for
// numbers or dates (cmp)
const orderable = (left: unknown, right: unknown) => !blank(left) && !blank(right) && !several(left) && !several(right);

// ---------------------------------------------------------------- rows (ConditionEvaluator.Row, Holds, SameJson)

/** A JSON number by its text: rows compare numbers exactly, as jsonb does (1.0 is 1; 1e400 is not 2e400). */
class JsonNumber {
  constructor(readonly text: string) {}
}

type Json = null | boolean | string | JsonNumber | Json[] | Map<string, Json>;

/**
 * The exact value of a JSON number as PostgreSQL's numeric holds it (sign, significant digits, the place of the first
 * one), or null when numeric cannot hold it: more than 131072 digits before the point, more than 16383 after it as
 * written, an exponent beyond ±1073741823 (ConditionEvaluator.ExactNumber).
 */
function exactNumber(s: string): string | null {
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
  if (first < 0) return "0";
  const place = whole.length - 1 - first + exponent;
  return place >= 131072 ? null : `${m[1]}${digits.slice(first).replace(/0+$/, "")}e${place}`;
}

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
    return parsed !== null && typeof parsed === "object" && !Array.isArray(parsed) && !(parsed instanceof JsonNumber) ? (normalized(parsed) as Map<string, Json>) : null;
  }
  return v !== null && typeof v === "object" && !Array.isArray(v) && !(v instanceof JsonNumber) ? (normalized(v) as Map<string, Json>) : null;
}

/** Whether PostgreSQL's jsonb can hold the value: no U+0000 in a name or a text, every number within numeric's range. */
function storable(v: Json): boolean {
  if (typeof v === "string") return !v.includes("\0");
  if (v instanceof JsonNumber) return exactNumber(v.text) !== null;
  if (Array.isArray(v)) return v.every(storable);
  if (v instanceof Map) return [...v].every(([k, x]) => !k.includes("\0") && storable(x));
  return true;
}

/** Equality of normalised JSON values as jsonb has it: names and values, elements in order, numbers exactly. */
function sameJson(a: Json, b: Json): boolean {
  if (a instanceof JsonNumber || b instanceof JsonNumber) {
    const x = a instanceof JsonNumber ? exactNumber(a.text) : null, y = b instanceof JsonNumber ? exactNumber(b.text) : null;
    return x !== null && x === y;
  }
  if (Array.isArray(a) || Array.isArray(b)) return Array.isArray(a) && Array.isArray(b) && a.length === b.length && a.every((x, i) => sameJson(x, b[i]));
  if (a instanceof Map || b instanceof Map)
    return a instanceof Map && b instanceof Map && a.size === b.size && [...a].every(([k, x]) => b.has(k) && sameJson(x, b.get(k) as Json));
  return a === b;
}

/** Whether an array holds the value: a row when an element is the same JSON value (a row jsonb cannot hold is held by
 * none, an element it cannot hold holds none), anything else as eq has it. */
function holds(elements: unknown[], value: unknown): boolean {
  const r = row(value);
  if (!r) return elements.some((x) => eq(x, value));
  return storable(r) && elements.some((x) => {
    const e = row(x);
    return !!e && storable(e) && sameJson(e, r);
  });
}

/** The elements of a text that is the JSON of an array jsonb can hold, as the server reads such a text (a process variable
 * its SQL reads as text); null for other values. */
function arrayText(text: unknown): unknown[] | null {
  if (typeof text !== "string" || !text.includes("[")) return null;
  const t = normalize(text);
  if (!/^[ \t\r\n]*\[/.test(t)) return null;
  const parsed = parseJson(t);
  return Array.isArray(parsed) && storable(normalized(parsed)) ? parsed : null;
}

/** Several values: a non-empty array, or a text that is the JSON of one (ConditionEvaluator.Several). */
function several(v: unknown): boolean {
  return Array.isArray(v) ? v.length > 0 : (arrayText(v)?.length ?? 0) > 0;
}

/** A text that is the JSON of an array holds a row as the array does; other values it holds as any text (null). */
function arrayInText(text: unknown, value: unknown): unknown[] | null {
  return row(value) ? arrayText(text) : null;
}

const cmp = (a: unknown, b: unknown) => {
  const x = num(a), y = num(b);
  if (x !== null && y !== null) return x - y;
  const o = dateOrder(a, b);
  if (o !== null) return o;
  // code-unit order, like the server's ordinal comparison (not the browser's locale order)
  const s1 = normalize(str(a)), s2 = normalize(str(b));
  return s1 < s2 ? -1 : s1 > s2 ? 1 : 0;
};

function ref(path: string, ctx: ConditionContext): unknown {
  if (path.startsWith("user.attributes.")) return ctx.attributes?.[path.slice(16)];
  switch (path) {
    case "user.id": return ctx.userId;
    case "user.username": return ctx.username;
    case "user.orgUnitId": return ctx.orgUnitId;
    case "user.groups": return ctx.groups;
    case "env.now": return (ctx.now ?? new Date()).toISOString();
    default: return undefined;
  }
}

export function evaluate(c: Condition | null | undefined, field: (name: string) => unknown, ctx: ConditionContext = {}): boolean {
  if (!c) return true;
  if ("all" in c) return c.all.every((x) => evaluate(x, field, ctx));
  if ("any" in c) return c.any.length === 0 || c.any.some((x) => evaluate(x, field, ctx));
  if ("not" in c) return !evaluate(c.not, field, ctx);
  const left = c.field.startsWith("user.") || c.field.startsWith("env.") ? ref(c.field, ctx) : field(c.field);
  const right = c.ref ? ref(c.ref, ctx) : c.value;
  const now = (ctx.now ?? new Date()).getTime();
  switch (c.op) {
    case "empty": return blank(left);
    case "notEmpty": return !blank(left);
    case "isMe": return str(left) === ctx.userId;
    case "inMyUnit": return !!ctx.orgUnitId && (Array.isArray(left) ? left.map(str).includes(ctx.orgUnitId) : str(left) === ctx.orgUnitId);
    case "inMyUnitTree": {
      // the row's unit path contains the person's unit, or the row's unit is theirs or one below it
      const mine = ctx.orgUnitId;
      if (!mine) return false;
      if (Array.isArray(left)) return left.map(str).includes(mine);
      return str(left) === mine || (ctx.unitPath?.(str(left)) ?? []).includes(mine);
    }
    case "inMyGroups": return (ctx.groups ?? []).includes(str(left));
    case "withinLastDays": { const d = date(left), n = num(right); return d !== null && n !== null && d >= now - n * 86400000; }
    case "olderThanDays": { const d = date(left), n = num(right); return d !== null && n !== null && d < now - n * 86400000; }
    case "in": return Array.isArray(right) && right.some((x) => equal(left, x));
    case "nin": return !Array.isArray(right) || !right.some((x) => equal(left, x));
    case "between": return Array.isArray(right) && right.length === 2 && orderable(left, right[0]) && orderable(left, right[1]) && cmp(left, right[0]) >= 0 && cmp(left, right[1]) <= 0;
    case "contains":
    case "ncontains": {
      const inText = Array.isArray(left) ? left : arrayInText(left, right);
      const found = inText ? holds(inText, right) : normalize(str(left)).includes(normalize(str(right)));
      return c.op === "contains" ? found : !found;
    }
    case "startsWith": return normalize(str(left)).startsWith(normalize(str(right)));
    case "endsWith": return normalize(str(left)).endsWith(normalize(str(right)));
    case "eq": return equal(left, right);
    case "ne": return !equal(left, right);
    case "gt": return orderable(left, right) && cmp(left, right) > 0;
    case "gte": return orderable(left, right) && cmp(left, right) >= 0;
    case "lt": return orderable(left, right) && cmp(left, right) < 0;
    case "lte": return orderable(left, right) && cmp(left, right) <= 0;
    default: return false;
  }
}
