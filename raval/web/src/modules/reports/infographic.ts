// An infographic's number widgets and the fixed page it may be laid out on — the same rules as the server's Infographic
// (Modules/Reports/Infographic.cs), both checked against server/tests/Raval.Tests/Reports/infographic-cases.json.
//
// Four widgets show numbers of a saved report: «عدد با نماد» (stat: a big number with an icon), «نمادنگار» (pictogram: N
// icons, a group's share of them coloured), «مقایسهٔ دوتایی» (compare: two groups, or this period and the compared one) and
// «متن با عدد» (callout: a sentence whose numbers are placeholders). Each reads its report's result as the viewer gets it
// (the dashboard's run: their scope and masks) and never shows a number typed by hand: a callout's text holds no digits
// outside its placeholders (`textProblem`), which are filled from the result (`fill`; a group the result has not: «—»), and
// every other text typed on an infographic holds none but a year (`typedProblem`, `pageTypedProblem`).
import { enDigits, faDigits, faNum, normalize } from "@/lib/persian";
import type { QueryResult, ResultColumn, Row } from "./api";

export const FIGURE_TYPES = ["stat", "pictogram", "compare", "callout"] as const;
export type FigureType = (typeof FIGURE_TYPES)[number];
export const isFigure = (type: string | null | undefined): type is FigureType => (FIGURE_TYPES as readonly string[]).includes(type ?? "");

/** The icons a stat or a pictogram may take (Infographic.tsx draws each with a bundled icon). */
export const ICONS = [
  "user", "team", "man", "woman", "file", "done", "home", "bank", "shop", "car", "truck", "medicine", "heart",
  "money", "wallet", "card", "check", "close", "clock", "calendar", "bolt", "trophy", "star", "flag", "location",
  "phone", "mail", "tool", "shield", "book", "rocket", "smile", "alert", "gift",
] as const;
export type IconName = (typeof ICONS)[number];
export const defaultIcon = (type: string): IconName => (type === "pictogram" ? "user" : "file");
export const iconOf = (type: string, icon: string | null | undefined): IconName =>
  (ICONS as readonly string[]).includes(icon ?? "") ? (icon as IconName) : defaultIcon(type);

/** How many icons a pictogram draws. */
export const ICON_COUNTS = [10, 20, 50, 100];
export const MAX_TEXT = 1000;

/** A callout's placeholders, and whether each takes a group (`{value:تهران}`). */
export const PLACEHOLDERS: [string, boolean][] = [
  ["value", true], ["total", false], ["share", true], ["prev", true], ["change", true], ["period", false],
  ["prevPeriod", false], ["count", false], ["top", false], ["top.value", false], ["bottom", false], ["bottom.value", false],
];

/** The pages an infographic may be laid out on, in millimetres (none: as wide as the screen). */
export const CANVASES = [
  { name: "a4-portrait", label: "A4 ایستاده", width: 210, height: 297 },
  { name: "a4-landscape", label: "A4 خوابیده", width: 297, height: 210 },
  { name: "wide", label: "۱۶:۹ (ارائه)", width: 338.67, height: 190.5 },
];
export type Canvas = (typeof CANVASES)[number];
export const canvasOf = (name: string | null | undefined): Canvas | null => CANVASES.find((c) => c.name === name) ?? null;
/** A length on the page in CSS pixels (96 a inch), as the screen and the print draw it. */
export const px = (mm: number) => Math.round((mm * 96) / 25.4);

export const MISSING = "—";

// ------------------------------------------------------------------------------------------------ numbers
// As the server's Fmt writes them (its narratives and emails): rounded away from zero, Persian digits and separators,
// a fraction's trailing zeros dropped, money in its scale.
const roundAway = (v: number, d: number) => (Math.sign(v) * Math.round(Math.abs(v) * 10 ** d)) / 10 ** d;

export const number = (v: number, decimals: number) => faNum(roundAway(v, decimals));

export const percent = (ratio: number) => number(ratio * 100, Math.abs(ratio) < 1 ? 1 : 0) + "٪";

export const changeText = (ratio: number) => (ratio >= 0 ? `${percent(ratio)} افزایش` : `${percent(-ratio)} کاهش`);

/** A measure's value as people read it: «۱۲٫۵ میلیارد ریال», «۳٫۲ روز», «۸۵٪». */
export function figureText(v: number, format?: string | null, unit?: string | null): string {
  const u = unit ? " " + unit : "";
  switch (format) {
    case "percent":
      return percent(v);
    case "currency": {
      const a = Math.abs(v);
      if (a >= 1e12) return number(v / 1e12, 1) + " هزار میلیارد ریال";
      if (a >= 1e9) return number(v / 1e9, 1) + " میلیارد ریال";
      if (a >= 1e6) return number(v / 1e6, 1) + " میلیون ریال";
      return number(v, 0) + " ریال";
    }
    case "hours":
      return Math.abs(v) >= 48 ? number(v / 24, 1) + " روز" : number(v, 1) + " ساعت";
    case "days":
      return number(v, 1) + " روز";
    case "seconds":
      return number(v, 1) + " ثانیه";
    case "mb":
      return number(v, 1) + " مگابایت";
    case "integer":
      return number(v, 0) + u;
    default:
      return number(v, Math.abs(v) >= 100 ? 0 : 2) + u;
  }
}

// ------------------------------------------------------------------------------------------------ the result
/** What of its report a number widget reads. */
export interface FigureSpec {
  measure?: string | null;
  row?: string | null;
  other?: string | null;
  icons?: number | null;
  title?: string | null;
}

const num = (v: unknown): number | null => {
  if (v === null || v === undefined || v === "" || typeof v === "boolean") return null;
  const n = typeof v === "number" ? v : Number(v);
  return Number.isFinite(n) ? n : null;
};
const dimsOf = (r: QueryResult) => r.columns.filter((c) => c.role === "dimension");
const groups = (r: QueryResult) => r.rows.filter((x) => !x.isOther);
const additive = (m: ResultColumn) => m.agg === "count" || m.agg === "sum";
const text = (m: ResultColumn | null, v: number | null) =>
  !m || v === null || m.format === "date" || m.type === "date" ? MISSING : figureText(v, m.format, m.unit);

/** The measure a widget reads: its key, else the report's first; null when the report no longer has it. */
export function measureOf(r: QueryResult, key?: string | null): ResultColumn | null {
  const ms = r.columns.filter((c) => c.role === "measure");
  return (key ? ms.find((m) => m.key === key) : ms[0]) ?? null;
}

/** A group as it is compared: normalised (Arabic yeh and kaf, half-spaces, digits) and without spaces. */
export const groupKey = (s: unknown) => normalize(s).replace(/\s+/g, "");

/** A group's label as the result writes it (its value in Persian digits when it has no label), as the table shows it. */
export function labelOf(row: Row, dim: string): string {
  const label = row[dim + "Label"];
  if (label !== null && label !== undefined) return String(label);
  const value = row[dim];
  return value === null || value === undefined ? "(خالی)" : faDigits(String(value));
}

/** The row of a group (by its label however it is typed) in a result of one grouping; for none, the totals. */
export function rowOf(r: QueryResult, group?: string | null): Row | null {
  const dims = dimsOf(r);
  if (!group) return r.totals ?? (dims.length === 0 ? r.rows[0] ?? null : null);
  if (dims.length !== 1) return null;
  const key = groupKey(group);
  return r.rows.find((x) => groupKey(labelOf(x, dims[0].key)) === key) ?? null;
}

const labelIn = (r: QueryResult, group: string) => {
  const dims = dimsOf(r);
  const row = dims.length === 1 ? rowOf(r, group) : null;
  return row ? labelOf(row, dims[0].key) : group;
};

/** A group's share of the total: of a count or a sum, with a total above zero. */
function share(r: QueryResult, m: ResultColumn | null, group?: string | null): number | null {
  if (!m || !group || !additive(m)) return null;
  const v = num(rowOf(r, group)?.[m.key]);
  const total = num(rowOf(r, null)?.[m.key]);
  return v !== null && total !== null && total > 0 ? v / total : null;
}

// ------------------------------------------------------------------------------------------------ a callout's text
const TOKEN = /\{([^{}:]*)(?::([^{}]*))?\}/g;
const DIGITS = /[0-9٠-٩۰-۹]+/;

const groupOfToken = (g: string | undefined) => (g !== undefined && g.trim() ? g.trim() : null);

/** What is wrong with a callout's text, null when nothing (the server refuses the same, with the same words). */
export function textProblem(input: string | null | undefined): string | null {
  const t = (input ?? "").trim();
  if (!t) return "متن را بنویسید؛ عددهای آن با جای‌نگهدار از نتیجهٔ گزارش می‌آیند، مانند {value}.";
  if (t.length > MAX_TEXT) return `متن حداکثر ${number(MAX_TEXT, 0)} نویسه است.`;
  let outside = "";
  let at = 0;
  for (const match of t.matchAll(TOKEN)) {
    outside += t.slice(at, match.index) + " ";
    at = match.index! + match[0].length;
    const name = match[1].trim();
    const known = PLACEHOLDERS.find(([n]) => n === name);
    if (!known) return `جای‌نگهدار «{${name}}» شناخته نیست؛ این‌ها هستند: ${PLACEHOLDERS.map(([n]) => `{${n}}`).join("، ")}.`;
    if (!known[1] && groupOfToken(match[2]) !== null)
      return `«{${name}}» گروه نمی‌گیرد؛ گروه را به {value}، {share}، {prev} یا {change} بدهید، مانند {value:تهران}.`;
  }
  outside += t.slice(at);
  const typed = DIGITS.exec(outside);
  return typed ? `عددها از نتیجهٔ گزارش می‌آیند، نه تایپ‌شده: به‌جای «${typed[0]}» جای‌نگهداری مانند {value} بگذارید.` : null;
}

// ------------------------------------------------------------------------------------------------ what is typed on it
/** A number as it is typed: digits, with what joins them (a fraction, a grouping, a date, a time) and a percent sign. */
const TYPED_NUMBER = /[0-9٠-٩۰-۹]+(?:[.,٫٬/:][0-9٠-٩۰-۹]+)*[%٪]?/g;
const YEAR = /^(1[34][0-9]{2}|19[0-9]{2}|20[0-9]{2})$/;

/** What is wrong with a text typed on an infographic (a widget's title, a stat's label, a text widget, the page's own title,
 * subtitle and description), null when nothing: it types no number — but a year (۱۴۰۵, 2026: four digits from 1300 to 1499
 * or 1900 to 2099, standing alone). `where` names the field (the server refuses the same, with the same words). */
export function typedProblem(text: string | null | undefined, where: string): string | null {
  for (const n of (text ?? "").matchAll(TYPED_NUMBER))
    if (!YEAR.test(enDigits(n[0])))
      return `عددها از نتیجهٔ گزارش می‌آیند، نه تایپ‌شده: «${n[0]}» را از ${where} بردارید (سالی مانند ۱۴۰۵ می‌ماند)؛ عدد گزارش را با «متن با عدد» بیاورید.`;
  return null;
}

/** Where a widget's title is typed: a stat's is its label. */
export const titleField = (type: string) => (type === "stat" ? "برچسب" : "عنوان");

/** The first number a page types (the server's Infographic.CheckTyped, in its order): a number widget's title on any page; on
 * an infographic also every widget's title, a text widget and the page's own title, subtitle and description. */
export function pageTypedProblem(page: {
  kind: string; title: string; description?: string | null; settings?: { subtitle?: string | null } | null;
  layout: { type: string; title?: string | null; text?: string | null }[];
}): string | null {
  const infographic = page.kind === "infographic";
  if (infographic) {
    const head = typedProblem(page.title, "عنوان اینفوگرافیک") ?? typedProblem(page.settings?.subtitle, "زیرعنوان") ?? typedProblem(page.description, "توضیح");
    if (head) return head;
  }
  for (const w of page.layout) {
    if (!infographic && !isFigure(w.type)) continue;
    const problem = typedProblem(w.title, titleField(w.type)) ?? (w.type === "text" ? typedProblem(w.text, "متن") : null);
    if (problem) return problem;
  }
  return null;
}

function placeholder(r: QueryResult, m: ResultColumn | null, row: string | null | undefined, name: string, group: string | null): string | null {
  const at = (g: string | null | undefined, suffix = "") => (m ? num(rowOf(r, g)?.[m.key + suffix]) : null);
  switch (name) {
    case "value": return text(m, at(group ?? row));
    case "total": return text(m, at(null));
    case "share": {
      const s = share(r, m, group ?? row);
      return s === null ? MISSING : percent(s);
    }
    case "prev": return text(m, at(group ?? row, "Prev"));
    case "change": {
      const c = at(group ?? row, "Change");
      return c === null ? MISSING : changeText(c);
    }
    case "period": return r.period?.label ?? MISSING;
    case "prevPeriod": return r.comparePeriod?.label ?? MISSING;
    case "count": return dimsOf(r).length === 1 ? number(groups(r).length, 0) : MISSING;
    case "top": case "top.value": case "bottom": case "bottom.value": {
      const dims = dimsOf(r);
      const top = name.startsWith("top");
      let found: Row | null = null;
      let best = 0;
      if (m && dims.length === 1)
        for (const x of groups(r)) {
          const v = num(x[m.key]);
          if (v !== null && (found === null || (top ? v > best : v < best))) [found, best] = [x, v];
        }
      if (!found) return MISSING;
      return name.endsWith(".value") ? text(m, best) : labelOf(found, dims[0].key);
    }
    default: return null;
  }
}

/** A callout's text in parts: as written, and each placeholder filled from the result (`value`: a number or label it reads). */
export function fillParts(t: string, r: QueryResult, spec: FigureSpec = {}): { text: string; value: boolean }[] {
  const m = measureOf(r, spec.measure);
  const parts: { text: string; value: boolean }[] = [];
  let at = 0;
  for (const match of t.matchAll(TOKEN)) {
    if (match.index! > at) parts.push({ text: t.slice(at, match.index), value: false });
    const filled = placeholder(r, m, spec.row, match[1].trim(), groupOfToken(match[2]));
    parts.push(filled === null ? { text: match[0], value: false } : { text: filled, value: true });
    at = match.index! + match[0].length;
  }
  if (at < t.length) parts.push({ text: t.slice(at), value: false });
  return parts;
}

/** A callout's text with its placeholders filled from the result (a name it does not know stays as written). */
export const fill = (t: string, r: QueryResult, spec: FigureSpec = {}) => fillParts(t, r, spec).map((p) => p.text).join("");

// ------------------------------------------------------------------------------------------------ the widgets
export interface StatFigure { label: string; text: string; change: string | null }
export interface PictogramFigure { filled: number; of: number; share: string; caption: string }
export interface CompareFigure { a: { label: string; text: string }; b: { label: string; text: string }; sentence: string | null }

/** A stat: its number (of its group, else the total) and label (its title, else the measure's and the group's). */
export function statOf(r: QueryResult, spec: FigureSpec): StatFigure | null {
  const m = measureOf(r, spec.measure);
  if (!m) return null;
  const at = rowOf(r, spec.row);
  const label = spec.title?.trim() ? spec.title : spec.row ? `${m.label} · ${labelIn(r, spec.row)}` : m.label;
  const change = num(at?.[m.key + "Change"]);
  return { label, text: text(m, num(at?.[m.key])), change: change === null ? null : changeText(change) };
}

/** A pictogram: a group's share of the total (of a count or a sum), or a percentage's own; null when it has neither. */
export function pictogramOf(r: QueryResult, spec: FigureSpec): PictogramFigure | null {
  const m = measureOf(r, spec.measure);
  if (!m) return null;
  const of = ICON_COUNTS.includes(spec.icons ?? 0) ? spec.icons! : 10;
  let s: number | null;
  if (spec.row && additive(m)) s = share(r, m, spec.row);
  else if (m.format === "percent") s = num(rowOf(r, spec.row)?.[m.key]);
  else return null;
  if (s === null) return { filled: 0, of, share: MISSING, caption: MISSING };
  s = Math.min(1, Math.max(0, s));
  const filled = roundAway(s * of, 0);
  return { filled, of, share: percent(s), caption: `${number(filled, 0)} از هر ${number(of, 0)}` };
}

/** A pair: the widget's group (else the total) against its second group, else this period against the compared one. */
export function compareOf(r: QueryResult, spec: FigureSpec): CompareFigure | null {
  const m = measureOf(r, spec.measure);
  if (!m) return null;
  let a: number | null;
  let b: number | null;
  let aLabel: string;
  let bLabel: string;
  if (spec.other) {
    a = num(rowOf(r, spec.row)?.[m.key]);
    b = num(rowOf(r, spec.other)?.[m.key]);
    aLabel = spec.row ? labelIn(r, spec.row) : m.label;
    bLabel = labelIn(r, spec.other);
  } else {
    if (!r.comparePeriod) return null;
    const at = rowOf(r, spec.row);
    a = num(at?.[m.key]);
    b = num(at?.[m.key + "Prev"]);
    aLabel = r.period?.label ?? m.label;
    bLabel = r.comparePeriod.label;
  }
  let sentence: string | null = null;
  if (a !== null && b !== null) {
    if (a === b) sentence = `${aLabel} و ${bLabel} برابرند`;
    else if (b !== 0) {
      const ratio = (a - b) / Math.abs(b);
      sentence = `${aLabel} ${percent(Math.abs(ratio))} ${ratio > 0 ? "بیشتر" : "کمتر"} از ${bLabel}`;
    }
  }
  return { a: { label: aLabel, text: text(m, a) }, b: { label: bLabel, text: text(m, b) }, sentence };
}

/** The groups of a result a widget may read (a single grouping's, «سایر» aside), as the result writes them. */
export function groupLabels(r: QueryResult): string[] {
  const dims = dimsOf(r);
  return dims.length === 1 ? groups(r).map((x) => labelOf(x, dims[0].key)) : [];
}
