// Safe evaluator of form expressions (no eval/new Function): jsep parses a JavaScript expression and this file
// interprets it with the same helper functions as the server's ExpressionEngine (Jint). Statements, assignment,
// `this`, `new` and member calls on unknown objects are not supported — expressions only.
import jsep from "jsep";
import { enDigits, faDigits, normalize } from "./persian";
import { validCard, validLegalId, validMobile, validNationalCode, validPostalCode, validSheba } from "./validators";
import { formatJalali } from "./jalali";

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
const todayTehran = () => {
  const t = new Date(Date.now() + 210 * 60000);
  return t.toISOString().slice(0, 10);
};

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
  today: () => todayTehran(),
  now: () => new Date().toISOString(),
  addDays: (d, n) => { const t = Date.parse(String(d)); if (isNaN(t)) return ""; const r = new Date(t + toNum(n) * 86400000).toISOString(); return String(d).length <= 10 ? r.slice(0, 10) : r; },
  diffDays: (a, b) => { const x = Date.parse(String(a)), y = Date.parse(String(b)); return isNaN(x) || isNaN(y) ? 0 : Math.round(((x - y) / 86400000) * 100) / 100; },
  jalali: (d) => enDigits(formatJalali(String(d ?? ""))),
  faDigits: (v) => faDigits(v),
  enDigits: (v) => enDigits(v),
  validNationalCode, validLegalId, validSheba, validCard, validMobile, validPostalCode,
};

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
