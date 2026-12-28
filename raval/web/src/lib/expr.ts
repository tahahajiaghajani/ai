// Safe evaluator of form expressions (no eval/new Function): jsep parses a JavaScript expression and this file
// interprets it with the same helper functions as the server's ExpressionEngine (Jint). Statements, assignment,
// `this`, `new` and member calls on unknown objects are not supported — expressions only.
// Form expressions also read the context they run in (ExprContext: $me, $myUnit, $myRoles, $today — the server's
// Core/Expressions/ExprContext.cs, GET /api/forms/context), its helpers (currentUser, currentUnit, hasRole, today, age) and
// the Persian names of helpers (ALIASES): server/tests/Raval.Tests/Forms/expr-context-cases.json holds the cases of both.
import jsep from "jsep";
import { enDigits, faDigits, normalize } from "./persian";
import { validCard, validLegalId, validMobile, validNationalCode, validPostalCode, validSheba } from "./validators";
import { fromTehran, parseInstant, tehranDay, tehranOffset, toJalaali } from "./jalali";
import { jalaliDate } from "./conditions";

const DAY_MS = 86_400_000;

/**
 * A value as the date helpers (addDays, diffDays, jalali) read it, on Tehran's wall clock (ms of the wall time read as
 * UTC) — never the browser's zone, as the server's ExpressionEngine.DateValue: a Jalali date (1405/01/01, ۱۴۰۵/۰۱/۰۱) is
 * its day and a Jalali time (1405/01/01 08:30) that time in Tehran; a date (2026-03-21, 2026/3/21) is its own day; an ISO
 * time is the instant it names (parseInstant: Tehran's wall clock when it names no zone) as Tehran's clock reads it; null
 * when it is no date (server/tests/Raval.Tests/Core/date-text-cases.json).
 */
function dateValue(v: unknown): { wall: number; dateOnly: boolean } | null {
  const s = enDigits(String(v ?? "")).trim();
  const j = jalaliDate(s);
  if (j) {
    const wall = j.start + tehranOffset(j.start) * 60_000;
    return j.end === undefined ? { wall, dateOnly: false } : { wall: Math.floor(wall / DAY_MS) * DAY_MS, dateOnly: true };
  }
  const day = /^(\d{4})[-/](\d{1,2})[-/](\d{1,2})$/.exec(s);
  if (day) {
    const t = new Date(0);
    t.setUTCFullYear(+day[1], +day[2] - 1, +day[3]);
    const real = t.getUTCFullYear() === +day[1] && t.getUTCMonth() === +day[2] - 1 && t.getUTCDate() === +day[3];
    return real ? { wall: t.getTime(), dateOnly: true } : null;
  }
  const at = parseInstant(s);
  return Number.isNaN(at) ? null : { wall: at + tehranOffset(at) * 60_000, dateOnly: false };
}

/** 1405/01/01: the Jalali date of a wall-clock day. */
function jalaliText(wall: number): string {
  const t = new Date(wall);
  const j = toJalaali(t.getUTCFullYear(), t.getUTCMonth() + 1, t.getUTCDate());
  return `${String(j.jy).padStart(4, "0")}/${String(j.jm).padStart(2, "0")}/${String(j.jd).padStart(2, "0")}`;
}

const toNum = (v: unknown): number => {
  if (typeof v === "number") return v;
  if (typeof v === "boolean") return v ? 1 : 0;
  const n = Number(enDigits(String(v ?? "")).replace(/[,٬]/g, ""));
  return isFinite(n) ? n : 0;
};
const column = (rows: unknown, key: unknown): number[] =>
  Array.isArray(rows) ? rows.filter((r) => r && typeof r === "object").map((r: any) => toNum(r[String(key)])) : [];
const items = (args: unknown[]) => (args.length === 1 && Array.isArray(args[0]) ? (args[0] as unknown[]) : args);
const isBlank = (v: unknown) => v === null || v === undefined || (typeof v === "string" && v.trim() === "") || (Array.isArray(v) && v.length === 0);
const own = (o: object, key: string) => Object.prototype.hasOwnProperty.call(o, key);
const missing = (v: unknown) => v === null || v === undefined;
/** JavaScript's String(v), as the server's JsString (a list joined with commas). */
const jsText = (v: unknown): string => (Array.isArray(v) ? v.map((x) => (missing(x) ? "" : jsText(x))).join(",") : String(v));

export const HELPERS: Record<string, (...a: any[]) => unknown> = {
  sum: (...a) => items(a).reduce((s: number, x) => s + toNum(x), 0),
  avg: (...a) => { const xs = items(a); return xs.length ? xs.reduce((s: number, x) => s + toNum(x), 0) / xs.length : 0; },
  min: (...a) => { const xs = items(a).map(toNum); return xs.length ? Math.min(...xs) : 0; },
  max: (...a) => { const xs = items(a).map(toNum); return xs.length ? Math.max(...xs) : 0; },
  count: (...a) => items(a).filter((x) => !isBlank(x)).length,
  // grid columns: sumOf(items, "amount") over an array of row objects
  sumOf: (rows, key) => column(rows, key).reduce((s: number, x) => s + x, 0),
  avgOf: (rows, key) => { const xs = column(rows, key); return xs.length ? xs.reduce((s: number, x) => s + x, 0) / xs.length : 0; },
  minOf: (rows, key) => { const xs = column(rows, key); return xs.length ? Math.min(...xs) : 0; },
  maxOf: (rows, key) => { const xs = column(rows, key); return xs.length ? Math.max(...xs) : 0; },
  round: (v, d) => { const p = Math.pow(10, d === undefined ? 0 : toNum(d)); return Math.round(toNum(v) * p) / p; },
  abs: (v) => Math.abs(toNum(v)),
  toNumber: (v) => toNum(v),
  toText: (v) => (v === null || v === undefined ? "" : String(v)),
  len: (v) => (Array.isArray(v) || typeof v === "string" ? v.length : 0),
  upper: (v) => String(v ?? "").toUpperCase(),
  lower: (v) => String(v ?? "").toLowerCase(),
  trim: (v) => String(v ?? "").trim(),
  contains: (h, n) => (Array.isArray(h) ? h.map(String).includes(String(n)) : normalize(h).includes(normalize(n))),
  startsWith: (h, n) => normalize(h).startsWith(normalize(n)),
  isEmpty: (v) => isBlank(v),
  coalesce: (...a) => a.find((x) => !isBlank(x)) ?? null,
  iif: (c, a, b) => (c ? a : b),
  today: () => tehranDay(Date.now()),
  now: () => new Date().toISOString(),
  // dates on Tehran's wall clock (dateValue), as the server reads them: a date stays a date, a time moves by Tehran days
  // and keeps its Tehran time of day, and is written back as the instant it then is
  addDays: (d, n) => {
    const x = dateValue(d);
    if (!x) return "";
    const wall = x.wall + toNum(n) * DAY_MS;
    return x.dateOnly ? new Date(wall).toISOString().slice(0, 10) : new Date(fromTehran(wall)).toISOString();
  },
  diffDays: (a, b) => { const x = dateValue(a), y = dateValue(b); return x && y ? Math.round(((x.wall - y.wall) / DAY_MS) * 100) / 100 : 0; },
  jalali: (d) => { const x = dateValue(d); return x ? jalaliText(x.wall) : ""; },
  faDigits: (v) => faDigits(v),
  enDigits: (v) => enDigits(v),
  validNationalCode, validLegalId, validSheba, validCard, validMobile, validPostalCode,
  // lookupValue(customer, "creditLimit"): a column of the record a lookup points to — its value keeps the columns
  // expressions read ({…, fields: {…}}, taken by the server); a lookup of several records gives the list of theirs
  lookupValue: (v, col) => (Array.isArray(v) ? v.map((x) => lookupColumn(x, col)) : lookupColumn(v, col)),
};

/** A column of one lookup's record (its own `fields` member only), null when it has none (server: ExpressionEngine.LookupValue). */
function lookupColumn(v: unknown, col: unknown): unknown {
  if (!v || typeof v !== "object" || Array.isArray(v)) return null;
  const fields = (v as { fields?: unknown }).fields;
  if (!fields || typeof fields !== "object" || Array.isArray(fields)) return null;
  const key = col === null || col === undefined ? "" : String(col);
  return Object.prototype.hasOwnProperty.call(fields, key) ? ((fields as Record<string, unknown>)[key] ?? null) : null;
}

// ============================================================================ context (server: ExprContext)

/** The person and the day a form expression runs for: the person, their unit, the codes of the roles they hold and the
 *  day (yyyy-mm-dd, Tehran). The server fills it for whoever saves and decides with it; the browser previews with its copy
 *  (GET /api/forms/context, components/forms/context.ts). */
export interface ExprContext {
  $me: { type: "user"; id: string; name: string; username?: string; title?: string | null } | null;
  $myUnit: { type: "org_unit"; id: string; name: string; code?: string | null } | null;
  $myRoles: string[];
  $today: string;
}

/** The context's variables, in the order the designer offers them. */
export const CONTEXT_VARS = ["$me", "$myUnit", "$myRoles", "$today"] as const;

/** The context's variables for an expression's scope (server: ExprContext.AddTo): no person, no unit and no roles without
 *  one, and the day Tehran's today. */
export function contextVars(c?: ExprContext | null): Record<string, unknown> {
  return { $me: c?.$me ?? null, $myUnit: c?.$myUnit ?? null, $myRoles: c?.$myRoles ?? [], $today: c?.$today || tehranDay(Date.now()) };
}

/** The context's day as an expression reads it: $today, Tehran's today without it. */
const dayOf = (vars: Record<string, unknown>): string => {
  const d = own(vars, "$today") && !missing(vars.$today) ? jsText(vars.$today) : "";
  return d || tehranDay(Date.now());
};

/** Jalali year, month and day of a wall-clock instant. */
const jalaliParts = (wall: number) => {
  const t = new Date(wall);
  return toJalaali(t.getUTCFullYear(), t.getUTCMonth() + 1, t.getUTCDate());
};

/**
 * Helpers that read the context of the expression (its variables), as the server's ExpressionEngine.ContextHelpers:
 * currentUser() and currentUnit() are the person and their unit (null without them), hasRole(code…) whether the person
 * holds any of the roles (codes, or one list of them), today() the context's day and age(date[, at]) the whole Jalali years
 * from date to at (default today()): a birthday counts on its Jalali day; null when either is no date.
 */
const CONTEXT_HELPERS: Record<string, (vars: Record<string, unknown>, ...a: any[]) => unknown> = {
  currentUser: (vars) => (own(vars, "$me") && !missing(vars.$me) ? vars.$me : null),
  currentUnit: (vars) => (own(vars, "$myUnit") && !missing(vars.$myUnit) ? vars.$myUnit : null),
  hasRole: (vars, ...codes) => {
    const roles = own(vars, "$myRoles") ? vars.$myRoles : undefined;
    if (!Array.isArray(roles)) return false;
    const held = new Set(roles.map((r) => (missing(r) ? "" : jsText(r))));
    return items(codes).some((c) => !missing(c) && held.has(jsText(c)));
  },
  today: (vars) => dayOf(vars),
  age: (vars, date, at) => {
    const born = dateValue(date);
    const on = dateValue(missing(at) ? dayOf(vars) : at);
    if (!born || !on) return null;
    const b = jalaliParts(born.wall);
    const o = jalaliParts(on.wall);
    return o.jy - b.jy - (o.jm < b.jm || (o.jm === b.jm && o.jd < b.jd) ? 1 : 0);
  },
};

/** Every helper a form expression may call, by its own name (the designer lists them). */
export const HELPER_NAMES: string[] = [...Object.keys(HELPERS), ...Object.keys(CONTEXT_HELPERS).filter((h) => !own(HELPERS, h))];

/** Helpers that came after field keys did: a field may bear their name — then the name alone is that field's value and a
 *  call is still the helper (server: ExprRunner.ContextHelpers). */
export const CONTEXT_HELPER_NAMES = ["currentUser", "currentUnit", "hasRole", "age"];

/** Persian names of helpers (server: ExprAliases.Names; the same list is in expr-context-cases.json). */
export const ALIASES: Record<string, string> = {
  "امروز": "today", "اکنون": "now", "الان": "now",
  "من": "currentUser", "واحد_من": "currentUnit", "نقش_دارد": "hasRole", "سن": "age",
  "جمع": "sum", "میانگین": "avg", "کمینه": "min", "بیشینه": "max", "تعداد": "count", "گرد": "round",
  "خالی": "isEmpty", "شامل": "contains", "اگر": "iif",
  "شمسی": "jalali", "افزودن_روز": "addDays", "فاصله_روز": "diffDays",
};

/** A name as the aliases are written: Arabic yeh and kaf as Persian, a zero-width non-joiner as «_», no tatweel
 *  (server: ExprAliases.Spelling). */
export const spelling = (name: string) => name.replace(/[يى]/g, "ی").replace(/ك/g, "ک").replace(/\u200c/g, "_").replace(/\u0640/g, "");

/** The helper a call names — its own name or a Persian one — or null (server: ExprRunner.HelperName). */
export function helperName(name: string): string | null {
  if (own(HELPERS, name) || own(CONTEXT_HELPERS, name)) return name;
  const alias = spelling(name);
  return own(ALIASES, alias) ? ALIASES[alias] : null;
}

/** Whether an expression reads the person (server: FormValidator.NeedsPerson): $me, $myUnit or $myRoles, or a helper that
 *  reads them. Only then is the person's context fetched. */
export function readsPerson(src: string | undefined | null): boolean {
  if (!src || !src.trim()) return false;
  let ast: jsep.Expression;
  try {
    ast = parse(src);
  } catch {
    return false;
  }
  const walk = (n: any): boolean => {
    if (!n || typeof n !== "object") return false;
    if (n.type === "Identifier") return n.name === "$me" || n.name === "$myUnit" || n.name === "$myRoles";
    if (n.type === "CallExpression" && n.callee?.type === "Identifier" && ["currentUser", "currentUnit", "hasRole"].includes(helperName(n.callee.name) ?? "")) return true;
    if (n.type === "MemberExpression") return walk(n.object) || (n.computed && walk(n.property));
    for (const k of ["argument", "left", "right", "test", "consequent", "alternate"]) if (walk(n[k])) return true;
    for (const k of ["arguments", "elements"]) if (Array.isArray(n[k]) && n[k].some(walk)) return true;
    return false;
  };
  return walk(ast);
}

const cache = new Map<string, jsep.Expression>();

export function parse(src: string): jsep.Expression {
  let ast = cache.get(src);
  if (!ast) {
    ast = jsep(src);
    if (cache.size > 500) cache.clear();
    cache.set(src, ast);
  }
  return ast;
}

export function syntaxError(src: string): string | null {
  try {
    parse(src);
    return null;
  } catch (e: any) {
    return e?.message ?? "خطای نگارشی";
  }
}

export function evaluateExpr(src: string, vars: Record<string, unknown>): unknown {
  if (!src || !src.trim()) return undefined;
  return run(parse(src), vars, 0);
}

function run(n: any, vars: Record<string, unknown>, depth: number): any {
  if (depth > 64) throw new Error("عبارت بیش از حد تودرتو است");
  switch (n.type) {
    case "Literal": return n.value;
    case "Identifier":
      if (n.name === "undefined") return undefined;
      if (n.name === "null") return null;
      if (n.name === "true") return true;
      if (n.name === "false") return false;
      if (n.name in vars) return vars[n.name];
      return undefined;
    case "ArrayExpression": return n.elements.map((e: any) => (e ? run(e, vars, depth + 1) : undefined));
    case "MemberExpression": {
      const obj = run(n.object, vars, depth + 1);
      const key = n.computed ? run(n.property, vars, depth + 1) : n.property.name;
      if (obj === null || obj === undefined) return undefined;
      if (key === "length" && (Array.isArray(obj) || typeof obj === "string")) return obj.length;
      if (typeof key === "string" && (key === "__proto__" || key === "constructor" || key === "prototype")) return undefined;
      return Object.prototype.hasOwnProperty.call(obj, key) ? (obj as any)[key] : undefined;
    }
    case "UnaryExpression": {
      const v = run(n.argument, vars, depth + 1);
      switch (n.operator) {
        case "!": return !v;
        case "-": return -toNum(v);
        case "+": return toNum(v);
        default: throw new Error(`عملگر ${n.operator} پشتیبانی نمی‌شود`);
      }
    }
    case "BinaryExpression": {
      if (n.operator === "&&") return run(n.left, vars, depth + 1) && run(n.right, vars, depth + 1);
      if (n.operator === "||") return run(n.left, vars, depth + 1) || run(n.right, vars, depth + 1);
      if (n.operator === "??") return run(n.left, vars, depth + 1) ?? run(n.right, vars, depth + 1);
      const a = run(n.left, vars, depth + 1);
      const b = run(n.right, vars, depth + 1);
      switch (n.operator) {
        case "+": return typeof a === "string" || typeof b === "string" ? `${a ?? ""}${b ?? ""}` : toNum(a) + toNum(b);
        case "-": return toNum(a) - toNum(b);
        case "*": return toNum(a) * toNum(b);
        case "/": return toNum(b) === 0 ? null : toNum(a) / toNum(b);
        case "%": return toNum(a) % toNum(b);
        case "==": return a == b; // eslint-disable-line eqeqeq
        case "!=": return a != b; // eslint-disable-line eqeqeq
        case "===": return a === b;
        case "!==": return a !== b;
        case "<": return a < b;
        case "<=": return a <= b;
        case ">": return a > b;
        case ">=": return a >= b;
        default: throw new Error(`عملگر ${n.operator} پشتیبانی نمی‌شود`);
      }
    }
    case "LogicalExpression":
      if (n.operator === "&&") return run(n.left, vars, depth + 1) && run(n.right, vars, depth + 1);
      if (n.operator === "||") return run(n.left, vars, depth + 1) || run(n.right, vars, depth + 1);
      return run(n.left, vars, depth + 1) ?? run(n.right, vars, depth + 1);
    case "ConditionalExpression":
      return run(n.test, vars, depth + 1) ? run(n.consequent, vars, depth + 1) : run(n.alternate, vars, depth + 1);
    case "CallExpression": {
      // a helper by its own name or a Persian one; one that reads the context reads it from the variables
      const name = n.callee.type === "Identifier" ? helperName(n.callee.name) : null;
      if (!name) throw new Error(`تابع ${n.callee.name ?? ""} شناخته نیست`);
      const args = n.arguments.map((a: any) => run(a, vars, depth + 1));
      return own(CONTEXT_HELPERS, name) ? CONTEXT_HELPERS[name](vars, ...args) : HELPERS[name](...args);
    }
    case "Compound": throw new Error("فقط یک عبارت مجاز است");
    default: throw new Error(`ساختار ${n.type} پشتیبانی نمی‌شود`);
  }
}

/** Evaluates safely: errors become `fallback` (forms keep working while a designer fixes an expression). */
export function tryEval(src: string | undefined, vars: Record<string, unknown>, fallback: unknown = undefined): unknown {
  if (!src) return fallback;
  try {
    return evaluateExpr(src, vars);
  } catch {
    return fallback;
  }
}
