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

const blank = (v: unknown) => v === null || v === undefined || (typeof v === "string" && v.trim() === "") || (Array.isArray(v) && v.length === 0);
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
 * without a zone are UTC, as the server reads them (server: StoredDate). */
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
// equality of eq/ne/in/nin: a stored date equals a date literal on its instant or within its Jalali day (server: Same)
const same = (a: unknown, b: unknown) => {
  const o = dateOrder(a, b);
  return o !== null ? o === 0 : eq(a, b);
};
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
    case "in": return Array.isArray(right) && right.some((x) => same(left, x));
    case "nin": return !Array.isArray(right) || !right.some((x) => same(left, x));
    case "between": return !blank(left) && Array.isArray(right) && right.length === 2 && !blank(right[0]) && !blank(right[1]) && cmp(left, right[0]) >= 0 && cmp(left, right[1]) <= 0;
    case "contains": return Array.isArray(left) ? left.some((x) => eq(x, right)) : normalize(str(left)).includes(normalize(str(right)));
    case "ncontains": return Array.isArray(left) ? !left.some((x) => eq(x, right)) : !normalize(str(left)).includes(normalize(str(right)));
    case "startsWith": return normalize(str(left)).startsWith(normalize(str(right)));
    case "endsWith": return normalize(str(left)).endsWith(normalize(str(right)));
    case "eq": return same(left, right);
    case "ne": return !same(left, right);
    case "gt": return !blank(left) && !blank(right) && cmp(left, right) > 0;
    case "gte": return !blank(left) && !blank(right) && cmp(left, right) >= 0;
    case "lt": return !blank(left) && !blank(right) && cmp(left, right) < 0;
    case "lte": return !blank(left) && !blank(right) && cmp(left, right) <= 0;
    default: return false;
  }
}
