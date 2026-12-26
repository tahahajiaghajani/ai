// Formula measures («فرمول»): arithmetic over a report's other measures — m0, m1 … —, numbers, + - * / (also × ÷) and parentheses.
// The same grammar and messages as the server's Formula.cs, which parses the text into a tree and never into SQL text; here it
// checks a formula as it is typed and renumbers the measures one reads when the measures change.
import { faDigits } from "@/lib/persian";
import type { MeasureSpec, QuerySpec } from "./api";

export type FormulaNode =
  /** a number as the server's decimal writes it (`decimalText`) */
  | { kind: "number"; text: string }
  | { kind: "ref"; index: number }
  | { kind: "neg"; operand: FormulaNode }
  | { kind: "binary"; op: "+" | "-" | "*" | "/"; left: FormulaNode; right: FormulaNode };

export const FORMULA = "formula";
export const MAX_LENGTH = 200;
const MAX_NODES = 60;
const MAX_DEPTH = 20;

/** How a formula's value reads (the server's Aggregations.FormulaFormats). */
export const FORMULA_FORMATS: { value: string; label: string }[] = [
  { value: "decimal", label: "عدد" },
  { value: "integer", label: "عدد صحیح" },
  { value: "percent", label: "درصد" },
  { value: "currency", label: "مبلغ" },
];

export class FormulaError extends Error {}

type Token = { kind: "number"; text: string; decimal: string } | { kind: "ref"; text: string; index: number } | { kind: "op"; text: string; op: "+" | "-" | "*" | "/" } | { kind: "open" | "close"; text: string };

const digit = (c: string): string => {
  const code = c.charCodeAt(0);
  if (code >= 0x06f0 && code <= 0x06f9) return String(code - 0x06f0);
  if (code >= 0x0660 && code <= 0x0669) return String(code - 0x0660);
  return c;
};
const isDigit = (c: string | undefined) => c !== undefined && /^[0-9]$/.test(digit(c));

/** The largest number a formula holds: the server parses its numbers as decimals and refuses one past decimal.MaxValue. */
const MAX_DECIMAL = "79228162514264337593543950335";

/** A number's digits ("0012.50", ".5", "7.") as the server's decimal writes them (Formula.Text, decimal.ToString): no leading
 * zeros, the fraction as it was typed (its own zeros too, a point without one none) — never an exponent, no digit lost; null past
 * the decimal's range. */
function decimalText(digits: string): string | null {
  const [whole, fraction = ""] = digits.split(".");
  const int = whole.replace(/^0+(?=\d)/, "") || "0";
  if (int.length > MAX_DECIMAL.length || (int.length === MAX_DECIMAL.length && int > MAX_DECIMAL)) return null;
  return fraction ? `${int}.${fraction}` : int;
}
const isLetter = (c: string | undefined) => c !== undefined && /\p{L}/u.test(c);

function tokens(s: string): Token[] {
  const out: Token[] = [];
  let i = 0;
  while (i < s.length) {
    const c = s[i];
    if (/\s/.test(c) || c === "‌" || c === "‏" || c === "‎") { i++; continue; }
    if (isDigit(c) || ((c === "." || c === "٫") && isDigit(s[i + 1]))) {
      const start = i;
      let text = "";
      let dot = false;
      while (i < s.length) {
        if (isDigit(s[i])) text += digit(s[i]);
        else if ((s[i] === "." || s[i] === "٫") && !dot) { dot = true; text += "."; }
        else if (s[i] !== "," && s[i] !== "٬") break;
        i++;
      }
      const decimal = /^(\d+\.?\d*|\.\d+)$/.test(text) ? decimalText(text) : null;
      if (decimal === null) throw new FormulaError(`عدد «${s.slice(start, i)}» در فرمول درست نیست.`);
      out.push({ kind: "number", text: s.slice(start, i), decimal });
      continue;
    }
    if (c === "m" || c === "M") {
      const start = i++;
      let n = "";
      while (i < s.length && isDigit(s[i])) n += digit(s[i++]);
      if (n.length === 0 || n.length > 2 || (i < s.length && isLetter(s[i])))
        throw new FormulaError(`«${s.slice(start, Math.min(s.length, i + 1))}» در فرمول شناخته نیست؛ سنجه‌ها را با m0، m1 … بنویسید.`);
      out.push({ kind: "ref", text: s.slice(start, i), index: Number(n) });
      continue;
    }
    const op = c === "+" ? "+" : c === "-" || c === "−" ? "-" : c === "*" || c === "×" ? "*" : c === "/" || c === "÷" ? "/" : null;
    if (op) { out.push({ kind: "op", text: c, op }); i++; continue; }
    if (c === "(" || c === ")") { out.push({ kind: c === "(" ? "open" : "close", text: c }); i++; continue; }
    throw new FormulaError(`«${c}» در فرمول شناخته نیست؛ فرمول سنجه‌ها (m0، m1 …)، عدد، + - * / و پرانتز دارد.`);
  }
  return out;
}

const count = (n: FormulaNode): number => (n.kind === "neg" ? 1 + count(n.operand) : n.kind === "binary" ? 1 + count(n.left) + count(n.right) : 1);

/** The formula's tree; a FormulaError (its Persian message) when the text is no formula. */
export function parseFormula(text: string | null | undefined): FormulaNode {
  const s = (text ?? "").trim();
  if (!s) throw new FormulaError("فرمول خالی است.");
  if (s.length > MAX_LENGTH) throw new FormulaError(`فرمول حداکثر ${faDigits(String(MAX_LENGTH))} نویسه دارد.`);
  const list = tokens(s);
  let at = 0;
  const peek = () => list[at];
  const expr = (depth: number): FormulaNode => {
    let left = term(depth);
    for (let t = peek(); t?.kind === "op" && (t.op === "+" || t.op === "-"); t = peek()) {
      at++;
      left = { kind: "binary", op: t.op, left, right: term(depth) };
    }
    return left;
  };
  const term = (depth: number): FormulaNode => {
    let left = unary(depth);
    for (let t = peek(); t?.kind === "op" && (t.op === "*" || t.op === "/"); t = peek()) {
      at++;
      left = { kind: "binary", op: t.op, left, right: unary(depth) };
    }
    return left;
  };
  const unary = (depth: number): FormulaNode => {
    if (depth > MAX_DEPTH) throw new FormulaError("پرانتزها یا علامت‌های فرمول بیش از حد تودرتو هستند.");
    const t = peek();
    if (t?.kind === "op" && (t.op === "-" || t.op === "+")) {
      at++;
      const x = unary(depth + 1);
      return t.op === "-" ? { kind: "neg", operand: x } : x;
    }
    return primary(depth);
  };
  const primary = (depth: number): FormulaNode => {
    const t = peek();
    if (!t) throw new FormulaError("فرمول ناتمام است.");
    at++;
    if (t.kind === "number") return { kind: "number", text: t.decimal };
    if (t.kind === "ref") return { kind: "ref", index: t.index };
    if (t.kind === "open") {
      const inner = expr(depth + 1);
      if (peek()?.kind !== "close") throw new FormulaError("پرانتز فرمول بسته نشده است.");
      at++;
      return inner;
    }
    throw new FormulaError(`«${t.text}» در فرمول جای درستی ندارد.`);
  };
  const node = expr(0);
  const extra = peek();
  if (extra) throw new FormulaError(`«${extra.text}» در فرمول جای درستی ندارد.`);
  if (count(node) > MAX_NODES) throw new FormulaError("فرمول بیش از حد طولانی است.");
  return node;
}

/** The tree, or null when the text is no formula. */
export function tryParse(text: string | null | undefined): FormulaNode | null {
  try {
    return parseFormula(text);
  } catch {
    return null;
  }
}

/** The measures a formula reads (their indexes, each once). */
export function formulaRefs(n: FormulaNode): number[] {
  const refs: number[] = [];
  const walk = (x: FormulaNode) => {
    if (x.kind === "ref") { if (!refs.includes(x.index)) refs.push(x.index); }
    else if (x.kind === "neg") walk(x.operand);
    else if (x.kind === "binary") { walk(x.left); walk(x.right); }
  };
  walk(n);
  return refs;
}

const rank = (x: FormulaNode) => (x.kind === "binary" ? (x.op === "+" || x.op === "-" ? 1 : 2) : x.kind === "neg" ? 3 : 4);

/** The formula written plainly («m1 / m0», «(m0 - m1) * 100») as the server's Formula.Text writes it. */
export function formulaText(n: FormulaNode): string {
  const wrap = (x: FormulaNode, paren: boolean) => (paren ? `(${go(x)})` : go(x));
  const go = (x: FormulaNode): string => {
    switch (x.kind) {
      case "number": return x.text;
      case "ref": return `m${x.index}`;
      case "neg": return "-" + wrap(x.operand, rank(x.operand) < 3);
      case "binary":
        return wrap(x.left, rank(x.left) < rank(x)) + ` ${x.op} ` + wrap(x.right, rank(x.right) < rank(x) || (rank(x.right) === rank(x) && (x.op === "-" || x.op === "/")));
    }
  };
  return go(n);
}

/** The formula with its measures renumbered (old index → new). */
export function renumber(n: FormulaNode, index: (i: number) => number): FormulaNode {
  switch (n.kind) {
    case "ref": return { kind: "ref", index: index(n.index) };
    case "neg": return { kind: "neg", operand: renumber(n.operand, index) };
    case "binary": return { ...n, left: renumber(n.left, index), right: renumber(n.right, index) };
    default: return n;
  }
}

export const isFormula = (m: MeasureSpec) => m.agg === FORMULA;

/** The formulas reading measure `i` of the spec (their indexes). */
export function readersOf(spec: QuerySpec, i: number): number[] {
  return spec.measures.flatMap((m, j) => {
    const node = isFormula(m) ? tryParse(m.formula) : null;
    return node && formulaRefs(node).includes(i) ? [j] : [];
  });
}

/** A measure key (m0 …) after the measures move: `index` maps old indexes to new, null for one gone. */
const movedKey = (key: string, index: (i: number) => number | null): string | null => {
  const m = /^m(\d+)$/.exec(key);
  if (!m) return key;
  const to = index(Number(m[1]));
  return to === null ? null : `m${to}`;
};

/** A condition on measures (the spec's `having`) with its measure keys moved; rules on a measure gone are dropped. */
function moveHaving(c: any, index: (i: number) => number | null): any {
  if (!c || typeof c !== "object") return c;
  for (const g of ["all", "any"] as const)
    if (Array.isArray(c[g])) {
      const items = c[g].map((x: any) => moveHaving(x, index)).filter((x: any) => x !== null);
      return items.length ? { [g]: items } : null;
    }
  if ("not" in c) {
    const inner = moveHaving(c.not, index);
    return inner === null ? null : { not: inner };
  }
  if (typeof c.field === "string") {
    const field = movedKey(c.field, index);
    return field === null ? null : { ...c, field };
  }
  return c;
}

/**
 * The spec without measure `i`: formulas read the measures after it by their new keys, the sort and the condition on measures
 * likewise (a rule or sort on the removed measure goes with it). A measure a formula reads is not removed: the formula would
 * have nothing to read (the builder asks to change or remove the formula first).
 */
export function removeMeasure(spec: QuerySpec, i: number): QuerySpec {
  if (readersOf(spec, i).some((j) => j !== i)) return spec;
  const index = (k: number) => (k === i ? null : k > i ? k - 1 : k);
  const measures = spec.measures.filter((_, j) => j !== i).map((m) => {
    if (!isFormula(m)) return m;
    const node = tryParse(m.formula);
    return node ? { ...m, formula: formulaText(renumber(node, (k) => index(k) ?? k)) } : m;
  });
  const sort = (spec.sort ?? []).flatMap((o) => {
    const by = movedKey(o.by, index);
    return by === null ? [] : [{ ...o, by }];
  });
  const having = moveHaving(spec.having ?? null, index);
  return { ...spec, measures, sort, having };
}
