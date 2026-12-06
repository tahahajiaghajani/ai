// Safe evaluator of form expressions (no eval/new Function): jsep parses a JavaScript expression and this file
// interprets it with the same helper functions as the server's ExpressionEngine (Jint). Statements, assignment,
// `this`, `new` and member calls on unknown objects are not supported — expressions only.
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
      if (n.callee.type !== "Identifier" || !(n.callee.name in HELPERS)) throw new Error(`تابع ${n.callee.name ?? ""} شناخته نیست`);
      const args = n.arguments.map((a: any) => run(a, vars, depth + 1));
      return HELPERS[n.callee.name](...args);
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
