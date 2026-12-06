// RQL — Raval Query Language («زبان پرس‌وجوی روال», JQL-like): text ⇄ the shared condition language (lib/conditions.ts)
// plus a sort. The same parser, compiler and formatter as the server's Core/Conditions/Rql.cs: both pass every case of
// server/tests/Raval.Tests/Core/rql-cases.json (rql.test.ts). Keep the two files in step, messages included.
//
//   مبلغ > 500,000,000 و وضعیت در («ثبت‌شده», «در حال بررسی») مرتب بر اساس مبلغ نزولی
//   amount > 500000000 AND status IN ("ثبت‌شده", "در حال بررسی") ORDER BY amount DESC
//
// Persian digits, Arabic ی/ک and labels are accepted everywhere; dates are Jalali (1404/07/15) or ISO (2025-10-07),
// relative (-7d, -2w, -3m, +1d) or functions (today(), startOfMonth() …) in Tehran time (lib/jalali's embedded clock: +03:30,
// +04:30 in the summers of daylight saving before 1401). Guide: docs/RQL_FA.md.
import type { Condition } from "./conditions";
import { normalize } from "./persian";
import { fromTehran, tehranOffset, toGregorian, toJalaali } from "./jalali";

export interface RqlOption { value: string; label: string }

/** A field RQL may name: key, Persian label, form field type (or a system field such as $status), static options, and
 * whether the person may filter and sort on it (sensitive fields without permission, hidden fields). */
export interface RqlField { key: string; label: string; type: string; options?: RqlOption[] | null; filterable?: boolean }

/** A Persian message with its position in the text (UTF-16 offsets, end exclusive). */
export interface RqlError { message: string; start: number; end: number }
export interface RqlSort { field: string; dir: "asc" | "desc" }
/** A person, group or unit written by name (the server resolves it to an id). */
export interface RqlName { kind: string; text: string; start: number; end: number }

export interface RqlResult {
  /** null when the text is empty or has errors */
  condition: Condition | null;
  sort: RqlSort[];
  errors: RqlError[];
  names: RqlName[];
  /** the text used Persian keywords (و، یا، در …) */
  persian: boolean;
  ok: boolean;
}

export interface RqlOptions {
  /** "now" of relative dates and date functions (default: the current time) */
  now?: Date;
  /** (kind user|group|unit, text) → id, or an error message; without it names stay as written */
  resolveName?: (kind: string, text: string) => { id?: string | null; error?: string | null };
}

export interface RqlFormatOptions {
  persian?: boolean;
  useKeys?: boolean;
  nameOf?: (kind: string, id: string) => string | null | undefined;
}

export const MAX_LENGTH = 4000;
const MAX_DEPTH = 16;
const MAX_ERRORS = 20;
const ZWNJ = String.fromCharCode(0x200c);
const HAMZA_ABOVE = String.fromCharCode(0x0654);

// ================================================================== field families

/** text, number, date (date only), datetime (instants), bool, choice, multi, user, users, group, unit or none. */
export function family(type: string | null | undefined): string {
  switch (type) {
    case "number": case "currency": case "percent": case "rating": case "slider": return "number";
    case "date": return "date";
    case "datetime": return "datetime";
    case "checkbox": case "switch": return "bool";
    case "select": case "radio": return "choice";
    case "multiselect": case "checkboxes": return "multi";
    case "user": return "user";
    case "users": return "users";
    case "group": return "group";
    case "orgUnit": return "unit";
    case "grid": case "files": case "html": case "divider": return "none";
    default: return "text";
  }
}

export const sortable = (f: RqlField) => !["multi", "users", "none"].includes(family(f.type));
const filterable = (f: RqlField) => f.filterable !== false;

// ================================================================== characters and normalisation

function digitOf(c: string): number {
  const x = c.charCodeAt(0);
  if (x >= 48 && x <= 57) return x - 48;
  if (x >= 0x06f0 && x <= 0x06f9) return x - 0x06f0;
  if (x >= 0x0660 && x <= 0x0669) return x - 0x0660;
  return -1;
}

function isSpace(c: string): boolean {
  const x = c.charCodeAt(0);
  if ([0x20, 0x09, 0x0a, 0x0d, 0x0c, 0x0b, 0xa0, 0x2028, 0x2029, 0x202f, 0x205f, 0x3000, 0xfeff].includes(x)) return true;
  return (x >= 0x2000 && x <= 0x200f) || (x >= 0x202a && x <= 0x202e) || (x >= 0x2066 && x <= 0x2069);
}

const LETTER = /\p{L}/u;
const PART = /[\p{L}\p{Nd}\p{M}_.]/u;
const isIdentStart = (c: string) => LETTER.test(c) || c === "_" || c === "$";
const isIdentPart = (c: string) => PART.test(c) || c === ZWNJ;

/** The text without the spaces isSpace knows at either end (JavaScript's trim() and .NET's Trim disagree on U+FEFF and
 * U+0085; both parsers trim alike). */
function trimSpace(s: string): string {
  let start = 0;
  let end = s.length;
  while (start < end && isSpace(s[start])) start++;
  while (end > start && isSpace(s[end - 1])) end--;
  return s.slice(start, end);
}

/** Comparison form of names and keywords: normalize(), hamza above dropped, spaces collapsed. Letters are lower-cased one
 * by one, as .NET does (no final sigma), and İ (U+0130) is i, where toLowerCase gives i + U+0307. */
export function keyNorm(s: string | null | undefined): string {
  const lower = Array.from(s ?? "", (ch) => (ch === "İ" ? "i" : ch.toLowerCase())).join("");
  const n = normalize(lower).split(HAMZA_ABOVE).join("");
  let out = "";
  let space = false;
  for (const ch of n) {
    if (isSpace(ch)) { space = out.length > 0; continue; }
    if (space) { out += " "; space = false; }
    out += ch;
  }
  return out;
}

const latin = (s: string) => Array.from(s, (ch) => { const d = digitOf(ch); return d >= 0 ? String(d) : ch; }).join("");
const clip = (s: string) => (s.length > 40 ? s.slice(0, 40) + "…" : s);
const GUID = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;

// ================================================================== keywords

type Phrases = string[][];
const AND: Phrases = [["and"], ["و"]];
const OR: Phrases = [["or"], ["یا"]];
const NOT: Phrases = [["not"], ["نه"]];
const IN: Phrases = [["in"], ["در"]];
const NOT_IN: Phrases = [["not", "in"], ["نه", "در"]];
const IS_EMPTY: Phrases = [["is", "empty"], ["is", "null"], ["خالی", "است"]];
const IS_NOT_EMPTY: Phrases = [["is", "not", "empty"], ["is", "not", "null"], ["خالی", "نیست"]];
const BETWEEN: Phrases = [["between"], ["بین"]];
const ORDER_BY: Phrases = [["order", "by"], ["مرتب", "بر", "اساس"], ["مرتب", "سازی", "بر", "اساس"]];
const ASC: Phrases = [["asc"], ["صعودی"]];
const DESC: Phrases = [["desc"], ["نزولی"]];

/** Words that can never be a bare field name (quote such a field: «در»). */
const RESERVED = new Set(["and", "or", "not", "in", "is", "between", "و", "یا", "نه", "در", "بین"]);

/** Every keyword word: names equal to one are quoted by the formatter. */
const KEYWORD_WORDS = new Set([
  "and", "or", "not", "in", "is", "empty", "null", "between", "order", "by", "asc", "desc", "true", "false",
  "و", "یا", "نه", "در", "خالی", "است", "نیست", "بین", "مرتب", "سازی", "بر", "اساس", "صعودی", "نزولی", "بله", "خیر",
]);

const FUNCTIONS: Record<string, string> = {
  currentuser: "currentUser", mygroups: "myGroups", myunit: "myUnit", myunittree: "myUnitTree",
  today: "today", now: "now", startofweek: "startOfWeek", endofweek: "endOfWeek",
  startofmonth: "startOfMonth", endofmonth: "endOfMonth", startofyear: "startOfYear", endofyear: "endOfYear",
  "من": "currentUser", "امروز": "today", "اکنون": "now", "الان": "now",
};

const NO_ARG_FUNCTIONS = new Set(["currentUser", "myGroups", "myUnit", "myUnitTree", "now"]);

/** Functions that give a day (for date and date-time fields). */
const DAY_FUNCTIONS = new Set(["today", "startOfWeek", "endOfWeek", "startOfMonth", "endOfMonth", "startOfYear", "endOfYear"]);

const REFS = new Set([
  "user.id", "user.username", "user.title", "user.employeeNo", "user.managerId", "user.orgUnitId", "user.orgUnitPath", "user.groups",
  "user.roles", "env.now", "env.today", "env.hour", "env.weekday", "env.ip",
]);

const knownRef = (r: string) => REFS.has(r) || (r.startsWith("user.attributes.") && r.length > 16);

// ================================================================== messages (identical in Core/Conditions/Rql.cs)

const M = {
  tooLong: "عبارت جستجو بیش از حد طولانی است.",
  tooDeep: "پرانتزها بیش از حد تودرتو هستند.",
  unclosedString: "متن داخل گیومه بسته نشده است.",
  needCondition: "عبارت ناتمام است؛ اینجا شرطی لازم است.",
  extraClose: "پرانتز بسته اضافه است.",
  unclosedParen: "این پرانتز بسته نشده است.",
  isWhat: "پس از IS باید EMPTY یا NOT EMPTY بیاید.",
  notWhat: "پس از NOT باید IN بیاید.",
  emptyList: "فهرست مقادیر خالی است.",
  listUnclosed: "فهرست مقادیر بسته نشده است.",
  emptyText: "متن جستجو خالی است.",
  badChar: (c: string) => `نویسهٔ «${c}» اینجا معنا ندارد.`,
  badNumber: (t: string) => `عدد «${clip(t)}» درست نیست.`,
  listZero: (t: string) =>
    `عدد «${clip(t)}» با صفر آغاز می‌شود؛ در فهرست مقادیر «,» مقدارها را از هم جدا می‌کند و جداکنندهٔ هزارگان آنجا «٬» است.`,
  longNumber: (t: string) => `عدد «${clip(t)}» بیش از اندازه بزرگ یا پررقم است (حداکثر ۱۵ رقم معنادار).`,
  badDate: (t: string) => `تاریخ «${clip(t)}» درست نیست؛ مثل 1404/07/15 یا 2025-10-07 بنویسید.`,
  farDate: (t: string) => `تاریخ «${clip(t)}» بیش از حد دور است.`,
  needField: (t: string) => `اینجا نام فیلد لازم است، نه «${clip(t)}».`,
  unknownField: (t: string) => `فیلد «${clip(t)}» شناخته نیست.`,
  unknownFieldHint: (t: string, hint: string) => `فیلد «${clip(t)}» شناخته نیست؛ منظورتان «${hint}» است؟`,
  ambiguousField: (t: string) => `چند فیلد با برچسب «${clip(t)}» هست؛ کلید فیلد را بنویسید.`,
  notAllowed: (label: string) => `جستجو روی «${label}» برای شما مجاز نیست.`,
  notSearchable: (label: string) => `جستجو روی «${label}» ممکن نیست.`,
  notSortable: (label: string) => `مرتب‌سازی بر اساس «${label}» ممکن نیست.`,
  needOperator: (f: string) => `پس از «${clip(f)}» عملگر لازم است (مثل = یا > یا IN).`,
  needOperatorNot: (f: string, t: string) => `پس از «${clip(f)}» عملگر لازم است، نه «${clip(t)}».`,
  needValue: (op: string) => `پس از «${clip(op)}» مقدار لازم است.`,
  needValueNot: (op: string, t: string) => `پس از «${clip(op)}» مقدار لازم است، نه «${clip(t)}».`,
  unexpected: (t: string) => `«${clip(t)}» اینجا انتظار نمی‌رفت؛ شاید «AND» یا «OR» جا افتاده است.`,
  needList: (op: string) => `پس از «${clip(op)}» فهرست مقادیر داخل پرانتز لازم است.`,
  listSep: (t: string) => `در فهرست مقادیر «,» یا «)» لازم است، نه «${clip(t)}».`,
  needAnd: (op: string) => `پس از مقدار اول «${clip(op)}» واژهٔ AND لازم است.`,
  needSortField: (after: string) => `پس از «${clip(after)}» نام فیلد لازم است.`,
  unknownFunction: (n: string) => `تابع «${clip(n)}» شناخته نیست.`,
  functionArg: (n: string) => `ورودی تابع «${n}()» باید یک عدد صحیح باشد.`,
  functionNoArg: (n: string) => `تابع «${n}()» ورودی نمی‌گیرد.`,
  functionUnclosed: (n: string) => `پرانتز تابع «${clip(n)}» بسته نشده است.`,
  functionNotFor: (n: string, label: string) => `تابع «${n}()» برای «${label}» به کار نمی‌رود.`,
  unknownRef: (r: string) => `ویژگی «${clip(r)}» شناخته نیست.`,
  opNotFor: (op: string, label: string) => `عملگر «${clip(op)}» برای «${label}» به کار نمی‌رود.`,
  notNumber: (label: string, v: string) => `«${label}» عددی است و «${clip(v)}» عدد نیست.`,
  notDate: (label: string, v: string) => `«${label}» تاریخ است و «${clip(v)}» تاریخ نیست؛ مثل 1404/07/15 بنویسید.`,
  notBool: (label: string, v: string) => `«${label}» بله/خیر است؛ به جای «${clip(v)}» بنویسید true یا false.`,
  notOption: (v: string, label: string) => `«${clip(v)}» از گزینه‌های «${label}» نیست.`,
  quote: (v: string) => `مقدار «${clip(v)}» را داخل گیومه بنویسید.`,
  badValue: (label: string, v: string) => `مقدار «${clip(v)}» برای «${label}» درست نیست.`,
  nameNotFound: (kind: string, name: string) =>
    kind === "user" ? `کاربر «${clip(name)}» پیدا نشد.` : kind === "group" ? `گروه «${clip(name)}» پیدا نشد.` : `واحد «${clip(name)}» پیدا نشد.`,
};

// ================================================================== tokens

type TK = "ident" | "str" | "num" | "date" | "rel" | "op" | "lparen" | "rparen" | "comma" | "end" | "bad";

interface Day { y: number; m: number; d: number }

interface Tok {
  kind: TK;
  start: number;
  end: number;
  /** the source text of the token */
  raw: string;
  /** ident: as written; str: content; num: canonical number; op: canonical operator */
  value: string;
  /** ident: normalised words (keyword matching) */
  words: string[];
  day?: Day;
  amount?: number;
  unit?: string;
  message?: string;
  /** str: the first / last character is an escaped star (\*), no wildcard of ~ */
  literalLead?: boolean;
  literalTrail?: boolean;
}

function tok(kind: TK, s: string, start: number, end: number): Tok {
  return { kind, start, end, raw: s.slice(start, end), value: "", words: [] };
}

function bad(s: string, start: number, end: number, message: string): Tok {
  return { ...tok("bad", s, start, end), message };
}

function lex(s: string): Tok[] {
  const list: Tok[] = [];
  const n = s.length;
  let i = 0;
  // inside the parentheses of IN ( … ) (inList = their depth) ',' between digits groups thousands only when the list
  // separates its values with «, » or «،»; in «(100,200,300)» it separates the values
  let inList = 0;
  let listGroups = true;
  while (i < n) {
    const c = s[i];
    if (isSpace(c)) { i++; continue; }
    let t: Tok;
    if (c === "(") {
      t = tok("lparen", s, i, i + 1);
      const prev = list[list.length - 1];
      if (inList > 0) inList++;
      else if (prev?.kind === "ident" && ["in", "در"].includes(prev.words[prev.words.length - 1])) {
        inList = 1;
        listGroups = spacedList(s, i);
      }
    } else if (c === ")") {
      t = tok("rparen", s, i, i + 1);
      if (inList > 0) inList--;
    } else if (c === "," || c === "،") t = tok("comma", s, i, i + 1);
    else if (c === '"') t = quoted(s, i, '"');
    else if (c === "«") t = quoted(s, i, "»");
    else if ("=!<>~".includes(c)) t = operator(s, i);
    else if ((c === "-" || c === "+") && i + 1 < n && digitOf(s[i + 1]) >= 0) t = signed(s, i, inList === 0 || listGroups);
    else if (digitOf(c) >= 0) t = dateToken(s, i) ?? numberToken(s, i, i, false, inList === 0 || listGroups);
    else if (isIdentStart(c)) {
      let j = i + 1;
      while (j < n && isIdentPart(s[j])) j++;
      t = tok("ident", s, i, j);
      t.value = t.raw;
      t.words = keyNorm(t.raw).split(" ").filter(Boolean);
    } else t = bad(s, i, i + 1, M.badChar(c));
    list.push(t);
    if (t.kind === "bad") break;
    i = t.end;
  }
  list.push({ kind: "end", start: n, end: n, raw: "", value: "", words: [] });
  return list;
}

/** Whether the value list opening at `open` separates its values with «, » or «،» (outside quotes). */
function spacedList(s: string, open: number): boolean {
  let depth = 0;
  for (let j = open; j < s.length; j++) {
    const c = s[j];
    if (c === '"' || c === "«") {
      const close = c === '"' ? '"' : "»";
      for (j++; j < s.length && s[j] !== close; j++) if (close === '"' && s[j] === "\\") j++;
      continue;
    }
    if (c === "(") depth++;
    else if (c === ")" && --depth === 0) return false;
    else if (depth === 1 && (c === "،" || (c === "," && j + 1 < s.length && isSpace(s[j + 1])))) return true;
  }
  return false;
}

/** «…» as written; "…" with \" \\ and \* (a star that is no wildcard of ~) escaped. */
function quoted(s: string, start: number, close: string): Tok {
  let out = "";
  const escapedStars: number[] = [];
  let j = start + 1;
  while (j < s.length) {
    const ch = s[j];
    if (close === '"' && ch === "\\" && j + 1 < s.length && (s[j + 1] === '"' || s[j + 1] === "\\" || s[j + 1] === "*")) {
      if (s[j + 1] === "*") escapedStars.push(out.length);
      out += s[j + 1];
      j += 2;
      continue;
    }
    if (ch === close) {
      const t = tok("str", s, start, j + 1);
      t.value = out;
      t.literalLead = escapedStars.includes(0);
      t.literalTrail = out.length > 0 && escapedStars.includes(out.length - 1);
      return t;
    }
    out += ch;
    j++;
  }
  return bad(s, start, s.length, M.unclosedString);
}

function operator(s: string, i: number): Tok {
  const two = s.slice(i, i + 2);
  if (["!=", "!~", "<>", "<=", ">="].includes(two)) {
    const t = tok("op", s, i, i + 2);
    t.value = two === "<>" ? "!=" : two;
    return t;
  }
  if (s[i] === "!") return bad(s, i, i + 1, M.badChar("!"));
  const t = tok("op", s, i, i + 1);
  t.value = s[i];
  return t;
}

function signed(s: string, i: number, commaGroups: boolean): Tok {
  let j = i + 1;
  while (j < s.length && digitOf(s[j]) >= 0) j++;
  if (j < s.length && "dwmyDWMY".includes(s[j]) && (j + 1 >= s.length || !isIdentPart(s[j + 1]))) {
    const digits = latin(s.slice(i + 1, j));
    if (digits.length > 5) return bad(s, i, j + 1, M.badNumber(s.slice(i, j + 1)));
    const t = tok("rel", s, i, j + 1);
    t.amount = parseInt(digits, 10) * (s[i] === "-" ? -1 : 1);
    t.unit = s[j].toLowerCase();
    t.value = (s[i] === "-" ? "-" : "+") + String(Math.abs(t.amount)) + t.unit;
    return t;
  }
  return numberToken(s, i, i + 1, s[i] === "-", commaGroups);
}

/** A number; ',' groups thousands only outside value lists (commaGroups), '٬' everywhere. */
function numberToken(s: string, start: number, first: number, negative: boolean, commaGroups: boolean): Tok {
  const n = s.length;
  let k = first;
  let digits = "";
  while (k < n && digitOf(s[k]) >= 0) digits += String(digitOf(s[k++]));
  if (k - first <= 3)
    while (k + 3 < n && (s[k] === "٬" || (commaGroups && s[k] === ",")) && digitOf(s[k + 1]) >= 0 && digitOf(s[k + 2]) >= 0 && digitOf(s[k + 3]) >= 0
      && (k + 4 >= n || digitOf(s[k + 4]) < 0)) {
      for (let x = 1; x <= 3; x++) digits += String(digitOf(s[k + x]));
      k += 4;
    }
  let fraction = "";
  if (k + 1 < n && (s[k] === "." || s[k] === "٫") && digitOf(s[k + 1]) >= 0) {
    let f = "";
    k++;
    while (k < n && digitOf(s[k]) >= 0) f += String(digitOf(s[k++]));
    fraction = "." + f;
  }
  if (k < n && isIdentPart(s[k])) {
    while (k < n && isIdentPart(s[k])) k++;
    return bad(s, start, k, M.badNumber(s.slice(start, k)));
  }
  const t = tok("num", s, start, k);
  t.value = (negative ? "-" : "") + digits + fraction;
  return t;
}

/** yyyy/mm/dd or yyyy-mm-dd: Jalali when the year is 1200–1600, Gregorian when it is 1700–2999. */
function dateToken(s: string, i: number): Tok | null {
  const n = s.length;
  for (let x = 0; x < 4; x++) if (i + x >= n || digitOf(s[i + x]) < 0) return null;
  const k = i + 4;
  if (k >= n || (s[k] !== "/" && s[k] !== "-")) return null;
  const sep = s[k];
  const part = (p: number): [number, number] => {
    const start = p;
    let v = 0;
    while (p < n && p - start < 2 && digitOf(s[p]) >= 0) v = v * 10 + digitOf(s[p++]);
    return [p === start ? -1 : v, p];
  };
  const [month, p1] = part(k + 1);
  if (month < 0 || p1 >= n || s[p1] !== sep) return null;
  const [day, p2] = part(p1 + 1);
  if (day < 0) return null;
  let end = p2;
  if (end < n && (digitOf(s[end]) >= 0 || isIdentPart(s[end]) || s[end] === ":")) {
    while (end < n && (isIdentPart(s[end]) || s[end] === ":")) end++;
    return bad(s, i, end, M.badDate(s.slice(i, end)));
  }
  const year = digitOf(s[i]) * 1000 + digitOf(s[i + 1]) * 100 + digitOf(s[i + 2]) * 10 + digitOf(s[i + 3]);
  const d = validDate(year, month, day);
  if (!d) return bad(s, i, end, M.badDate(s.slice(i, end)));
  const t = tok("date", s, i, end);
  t.day = d;
  t.value = latin(t.raw);
  return t;
}

// ================================================================== calendar (Tehran time as lib/jalali.ts and the server's Jalali)

const pad = (n: number, w = 2) => String(n).padStart(w, "0");
const dayMs = (d: Day) => Date.UTC(d.y, d.m - 1, d.d);
const fromMs = (ms: number): Day => { const t = new Date(ms); return { y: t.getUTCFullYear(), m: t.getUTCMonth() + 1, d: t.getUTCDate() }; };
const addDays = (d: Day, days: number) => fromMs(dayMs(d) + days * 86400000);
const iso = (d: Day) => `${pad(d.y, 4)}-${pad(d.m)}-${pad(d.d)}`;
const instant = (ms: number) => new Date(ms).toISOString().slice(0, 19) + "Z";
/** A written instant within the years dates may name, in UTC (as the formatter writes it back), else null. */
const boundedInstant = (ms: number): string | null => {
  const y = new Date(ms).getUTCFullYear();
  return y >= 1700 && y <= 2999 ? instant(ms) : null;
};
/** Tehran midnight of a day as a UTC instant. */
const dayStart = (d: Day) => instant(fromTehran(dayMs(d)));
const daysSinceSaturday = (d: Day) => (new Date(dayMs(d)).getUTCDay() + 1) % 7;

function fromJalali(y: number, m: number, d: number): Day {
  const g = toGregorian(y, m, d);
  return { y: g.gy, m: g.gm, d: g.gd };
}

function toJalali(day: Day): { y: number; m: number; d: number } {
  const j = toJalaali(day.y, day.m, day.d);
  return { y: j.jy, m: j.jm, d: j.jd };
}

function jalaliLeap(y: number): boolean {
  const j = toJalali(fromJalali(y, 12, 30));
  return j.y === y && j.m === 12 && j.d === 30;
}

const jalaliMonthDays = (y: number, m: number) => (m <= 6 ? 31 : m <= 11 ? 30 : jalaliLeap(y) ? 30 : 29);

/** A computed day (relative dates, date functions) stays within the years written dates may name: Gregorian 1700–2999
 * (Jalali 1200–1600 lies inside them); null outside them. */
const bounded = (d: Day): Day | null => (d.y >= 1700 && d.y <= 2999 ? d : null);

/** A Jalali day, its day of month clamped to the month's length; null outside the years dates may name. */
const jalaliDay = (y: number, m: number, d: number): Day | null =>
  y < 1000 || y > 3000 ? null : bounded(fromJalali(y, m, Math.min(d, jalaliMonthDays(y, m))));

function addMonths(y: number, m: number, add: number): [number, number] {
  const total = y * 12 + (m - 1) + add;
  const ny = Math.floor(total / 12);
  return [ny, total - ny * 12 + 1];
}

/** A written date as a Gregorian day: Jalali years 1200–1600, Gregorian 1700–2999. */
function validDate(y: number, m: number, d: number): Day | null {
  if (m < 1 || m > 12 || d < 1) return null;
  if (y >= 1200 && y <= 1600) return d <= jalaliMonthDays(y, m) ? fromJalali(y, m, d) : null;
  if (y >= 1700 && y <= 2999) return d <= new Date(Date.UTC(y, m, 0)).getUTCDate() ? { y, m, d } : null;
  return null;
}

function todayOf(now: Date): Day {
  return fromMs(now.getTime() + tehranOffset(now.getTime()) * 60000);
}

const DAY_RX = /^([0-9]{4})[/-]([0-9]{1,2})[/-]([0-9]{1,2})$/;
const LOCAL_RX = /^([0-9]{4})[/-]([0-9]{1,2})[/-]([0-9]{1,2})[ T]([0-9]{1,2}):([0-9]{2})(?::([0-9]{2}))?$/;
const ZONED_RX = /^([0-9]{4})-([0-9]{2})-([0-9]{2})T([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.[0-9]+)?)?(Z|[+-][0-9]{2}:?[0-9]{2})$/;

/** Quoted dates: a day (Jalali or ISO), a Tehran wall-clock time (1404/07/15 10:30) or an ISO instant with a zone. */
function dateText(text: string): { day: Day | null; instant: string | null } {
  const s = trimSpace(latin(text));
  let m = DAY_RX.exec(s);
  if (m) return { day: validDate(+m[1], +m[2], +m[3]), instant: null };
  m = LOCAL_RX.exec(s);
  if (m) {
    const d = validDate(+m[1], +m[2], +m[3]);
    const hh = +m[4], mm = +m[5], ss = m[6] ? +m[6] : 0;
    if (!d || hh > 23 || mm > 59 || ss > 59) return { day: null, instant: null };
    return { day: null, instant: boundedInstant(fromTehran(dayMs(d) + ((hh * 60 + mm) * 60 + ss) * 1000)) };
  }
  m = ZONED_RX.exec(s);
  if (m) {
    const y = +m[1], mo = +m[2], d = +m[3], hh = +m[4], mm = +m[5], ss = m[6] ? +m[6] : 0;
    if (y < 1700 || y > 2999 || mo < 1 || mo > 12 || d < 1 || d > new Date(Date.UTC(y, mo, 0)).getUTCDate() || hh > 23 || mm > 59 || ss > 59)
      return { day: null, instant: null };
    const zone = m[7];
    let offset = 0;
    if (zone !== "Z") {
      const z = zone.replace(":", "");
      offset = (parseInt(z.slice(1, 3), 10) * 60 + parseInt(z.slice(3, 5), 10)) * (z[0] === "-" ? -1 : 1);
    }
    return { day: null, instant: boundedInstant(Date.UTC(y, mo - 1, d, hh, mm, ss) - offset * 60000) };
  }
  return { day: null, instant: null };
}

/** Numbers written as text: Persian digits, thousands separators, the Persian decimal separator. */
/** A written number whose whole part has more than one digit and starts with 0 (000, 050). */
function leadingZero(raw: string): boolean {
  const s = latin(raw).replace(/^[-+]+/, "");
  const point = s.search(/[.٫]/);
  const whole = point < 0 ? s : s.slice(0, point);
  return whole.length > 1 && whole[0] === "0";
}

function numberText(text: string): string | null {
  const s = trimSpace(latin(text)).split(",").join("").split("٬").join("").split("٫").join(".");
  return /^-?[0-9]+(\.[0-9]+)?$/.test(s) ? s : null;
}

/** The largest numbers both parsers read exactly: at most 15 significant digits (what a JavaScript number keeps) and at most
 * 28 digits before or after the point (what the server's decimal holds). */
const MAX_SIGNIFICANT_DIGITS = 15;
const MAX_NUMBER_DIGITS = 28;

/** A canonical number (-?digits(.digits)?) as a number; null when it has too many digits. */
function numberNode(canonical: string): number | null {
  const s = canonicalNumber(canonical);
  const [whole, fraction = ""] = s.replace(/^-/, "").split(".");
  const significant = (whole + fraction).replace(/^0+/, "").replace(/0+$/, "");
  if (whole.replace(/^0+/, "").length > MAX_NUMBER_DIGITS || fraction.length > MAX_NUMBER_DIGITS || significant.length > MAX_SIGNIFICANT_DIGITS) return null;
  return Number(s);
}

/** A canonical number without leading zeros, trailing zeros after the point or a negative zero (00120.50 → 120.5). */
function canonicalNumber(canonical: string): string {
  const negative = canonical.startsWith("-");
  const [w, f = ""] = (negative ? canonical.slice(1) : canonical).split(".");
  const whole = w.replace(/^0+/, "");
  const fraction = f.replace(/0+$/, "");
  const text = (whole.length === 0 ? "0" : whole) + (fraction.length > 0 ? "." + fraction : "");
  return negative && text !== "0" ? "-" + text : text;
}

/** A number in plain decimal notation (never 1e-7 or 1e+21, which the parser does not read). */
function numberString(n: number): string {
  const s = String(n);
  if (s === "-0") return "0";
  const m = /^(-?)(\d)(?:\.(\d+))?e([+-]\d+)$/.exec(s);
  if (!m) return s;
  const digits = m[2] + (m[3] ?? "");
  const point = parseInt(m[4], 10) + 1; // where the decimal point falls in the digits
  if (point <= 0) return m[1] + "0." + "0".repeat(-point) + digits;
  if (point >= digits.length) return m[1] + digits + "0".repeat(point - digits.length);
  return m[1] + digits.slice(0, point) + "." + digits.slice(point);
}

// ================================================================== condition nodes

type Node = Record<string, any>;

const leaf = (field: string, op: string, value: unknown): Node => ({ field, op, value });
const bare = (field: string, op: string): Node => ({ field, op });
const refLeaf = (field: string, op: string, ref: string): Node => ({ field, op, ref });
const notOf = (n: Node): Node => ({ not: n });

function group(kind: "all" | "any", items: Node[]): Node {
  const list: Node[] = [];
  for (const x of items) {
    if (x && Object.keys(x).length === 1 && Array.isArray(x[kind])) list.push(...x[kind]);
    else list.push(x);
  }
  return { [kind]: list };
}

const dayRange = (key: string, start: string, next: string): Node => ({ all: [leaf(key, "gte", start), leaf(key, "lt", next)] });

// ================================================================== parser

type VK = "str" | "num" | "date" | "rel" | "func" | "ref" | "bool" | "empty";

interface Val {
  kind: VK;
  start: number;
  end: number;
  raw: string;
  text: string;
  quoted?: boolean;
  day?: Day;
  amount?: number;
  unit?: string;
  name?: string;
  arg?: number | null;
  bool?: boolean;
  /** str: the first / last character is an escaped star (no wildcard of ~) */
  literalLead?: boolean;
  literalTrail?: boolean;
}

class Parser {
  private t: Tok[];
  private errors: RqlError[] = [];
  private names: RqlName[] = [];
  private today: Day;
  private p = 0;
  private fatal = false;
  private persian = false;
  private depth = 0;

  constructor(private text: string, private fields: RqlField[], private opt: RqlOptions) {
    this.t = text.length > MAX_LENGTH ? [] : lex(text);
    this.today = todayOf(opt.now ?? new Date());
  }

  private peek(k = 0): Tok { return this.t[Math.min(this.p + k, this.t.length - 1)]; }

  run(): RqlResult {
    if (this.text.length > MAX_LENGTH)
      return { condition: null, sort: [], errors: [{ message: M.tooLong, start: 0, end: this.text.length }], names: [], persian: false, ok: false };
    let cond: Node | null = null;
    let sort: RqlSort[] = [];
    if (this.peek().kind !== "end" && this.match(ORDER_BY) === 0) cond = this.parseOr();
    const ob = this.fatal ? 0 : this.match(ORDER_BY);
    if (!this.fatal && ob > 0) {
      const shown = this.shown(ob);
      this.p += ob;
      sort = this.parseSort(shown);
    }
    if (!this.fatal && this.peek().kind !== "end") {
      const t = this.peek();
      this.failAt(t, t.kind === "rparen" ? M.extraClose : M.unexpected(t.raw));
    }
    if (this.errors.length > 0) return { condition: null, sort: [], errors: this.errors, names: this.names, persian: this.persian, ok: false };
    return { condition: cond as Condition | null, sort, errors: [], names: this.names, persian: this.persian, ok: true };
  }

  // ---------------------------------------------------------------- errors

  /** Records an error; after MAX_ERRORS the text is read no further (a long text of misspelt names stays cheap). */
  private error(message: string, start: number, end: number) {
    if (this.errors.length >= MAX_ERRORS) { this.fatal = true; return; }
    this.errors.push({ message, start, end });
    if (this.errors.length >= MAX_ERRORS) this.fatal = true;
  }

  private fail(message: string, start: number, end: number) {
    this.error(message, start, end);
    this.fatal = true;
  }

  private failAt(t: Tok, message: string) {
    if (t.kind === "bad") this.fail(t.message!, t.start, t.end);
    else this.fail(message, t.start, t.end);
  }

  private err(message: string, start: number, end: number): Node {
    this.error(message, start, end);
    return {};
  }

  // ---------------------------------------------------------------- keywords

  match(alternatives: Phrases): number {
    for (const phrase of alternatives) {
      let t = this.p;
      let w = 0;
      let ok = true;
      for (const word of phrase) {
        const tk = this.t[Math.min(t, this.t.length - 1)];
        if (tk.kind !== "ident" || w >= tk.words.length || tk.words[w] !== word) { ok = false; break; }
        if (++w === tk.words.length) { t++; w = 0; }
      }
      if (ok && w === 0) {
        if (phrase[0].charCodeAt(0) > 127) this.persian = true;
        return t - this.p;
      }
    }
    return 0;
  }

  private shown(tokens: number): string { return this.text.slice(this.peek().start, this.peek(tokens - 1).end); }

  private static reserved(t: Tok): boolean { return t.kind === "ident" && t.words.length === 1 && RESERVED.has(t.words[0]); }

  // ---------------------------------------------------------------- expressions

  private parseOr(): Node | null {
    const first = this.parseAnd();
    if (this.fatal) return null;
    const items: Node[] = [first!];
    for (let n = this.match(OR); n > 0; n = this.match(OR)) {
      this.p += n;
      const next = this.parseAnd();
      if (this.fatal) return null;
      items.push(next!);
    }
    return items.length === 1 ? first : group("any", items);
  }

  private parseAnd(): Node | null {
    const first = this.parseUnary();
    if (this.fatal) return null;
    const items: Node[] = [first!];
    for (let n = this.match(AND); n > 0; n = this.match(AND)) {
      this.p += n;
      const next = this.parseUnary();
      if (this.fatal) return null;
      items.push(next!);
    }
    return items.length === 1 ? first : group("all", items);
  }

  private parseUnary(): Node | null {
    const t = this.peek();
    const n = this.match(NOT);
    if (n > 0) {
      if (++this.depth > MAX_DEPTH) { this.fail(M.tooDeep, t.start, t.end); return null; }
      this.p += n;
      const inner = this.parseUnary();
      this.depth--;
      return this.fatal ? null : notOf(inner!);
    }
    if (t.kind === "lparen") {
      if (++this.depth > MAX_DEPTH) { this.fail(M.tooDeep, t.start, t.end); return null; }
      this.p++;
      const e = this.parseOr();
      if (this.fatal) return null;
      const close = this.peek();
      if (close.kind !== "rparen") {
        if (close.kind === "end") this.fail(M.unclosedParen, t.start, t.end);
        else this.failAt(close, M.unexpected(close.raw));
        return null;
      }
      this.p++;
      this.depth--;
      return e;
    }
    return this.parseClause();
  }

  private parseClause(): Node | null {
    const first = this.peek();
    if (first.kind === "end") { this.fail(M.needCondition, this.text.length, this.text.length); return null; }
    if ((first.kind !== "ident" && first.kind !== "str") || Parser.reserved(first)) { this.failAt(first, M.needField(first.raw)); return null; }
    this.p++;
    const [ft, field] = this.fieldAt(first);
    const fieldName = ft.kind === "str" ? ft.value : ft.raw;
    const ot = this.peek();
    if (ot.kind === "op") {
      this.p++;
      const v = this.parseValue(ot.raw);
      if (this.fatal) return null;
      return field ? this.compare(field, ft, ot.value, ot.raw, ot, v!) : {};
    }
    const notIn = this.match(NOT_IN);
    const inCount = notIn > 0 ? 0 : this.match(IN);
    if (notIn > 0 || inCount > 0) {
      const negate = notIn > 0;
      const count = negate ? notIn : inCount;
      const shown = this.shown(count);
      const opStart = ot.start;
      const opEnd = this.peek(count - 1).end;
      this.p += count;
      const items = this.parseList(shown);
      if (this.fatal) return null;
      return field ? this.inList(field, ft, shown, opStart, opEnd, items!, negate) : {};
    }
    const ne = this.match(IS_NOT_EMPTY);
    if (ne > 0) {
      this.p += ne;
      return !field || !this.usable(field, ft) ? {} : bare(field.key, "notEmpty");
    }
    const ie = this.match(IS_EMPTY);
    if (ie > 0) {
      this.p += ie;
      return !field || !this.usable(field, ft) ? {} : bare(field.key, "empty");
    }
    const bw = this.match(BETWEEN);
    if (bw > 0) {
      const shown = this.shown(bw);
      const opStart = ot.start;
      const opEnd = this.peek(bw - 1).end;
      this.p += bw;
      const a = this.parseValue(shown);
      if (this.fatal) return null;
      const andCount = this.match(AND);
      if (andCount === 0) {
        const x = this.peek();
        if (x.kind === "end") this.fail(M.needAnd(shown), this.text.length, this.text.length);
        else this.failAt(x, M.needAnd(shown));
        return null;
      }
      this.p += andCount;
      const b = this.parseValue("AND");
      if (this.fatal) return null;
      return field ? this.range(field, ft, shown, opStart, opEnd, a!, b!) : {};
    }
    if (ot.kind === "ident" && ot.words.length === 1 && ot.words[0] === "is") { this.fail(M.isWhat, ot.start, ot.end); return null; }
    if (ot.kind === "ident" && ot.words.length === 1 && (ot.words[0] === "not" || ot.words[0] === "نه")) { this.fail(M.notWhat, ot.start, ot.end); return null; }
    if (ot.kind === "end") this.fail(M.needOperator(fieldName), this.text.length, this.text.length);
    else this.failAt(ot, M.needOperatorNot(fieldName, ot.raw));
    return null;
  }

  private parseValue(after: string): Val | null {
    const t = this.peek();
    switch (t.kind) {
      case "str":
        this.p++;
        return { kind: "str", start: t.start, end: t.end, raw: t.raw, text: t.value, quoted: true, literalLead: t.literalLead, literalTrail: t.literalTrail };
      case "num":
        this.p++;
        return { kind: "num", start: t.start, end: t.end, raw: t.raw, text: t.value };
      case "date":
        this.p++;
        return { kind: "date", start: t.start, end: t.end, raw: t.raw, text: t.value, day: t.day };
      case "rel":
        this.p++;
        return { kind: "rel", start: t.start, end: t.end, raw: t.raw, text: t.value, amount: t.amount, unit: t.unit };
      case "ident":
        if (!Parser.reserved(t) && this.match(ORDER_BY) === 0) {
          if (this.peek(1).kind === "lparen") return this.parseFunction();
          this.p++;
          const word = t.words.length === 1 ? t.words[0] : "";
          const v: Val = { kind: "str", start: t.start, end: t.end, raw: t.raw, text: t.raw };
          if (["true", "بله", "false", "خیر"].includes(word)) return { ...v, kind: "bool", bool: word === "true" || word === "بله" };
          if (["empty", "null", "خالی"].includes(word)) return { ...v, kind: "empty" };
          if (t.raw.startsWith("user.") || t.raw.startsWith("env.")) {
            if (!knownRef(t.raw)) this.error(M.unknownRef(t.raw), t.start, t.end);
            return { ...v, kind: "ref" };
          }
          return v;
        }
        this.failAt(t, M.needValueNot(after, t.raw));
        return null;
      case "end":
        this.fail(M.needValue(after), this.text.length, this.text.length);
        return null;
      default:
        this.failAt(t, M.needValueNot(after, t.raw));
        return null;
    }
  }

  private parseFunction(): Val | null {
    const nameTok = this.peek();
    const open = this.peek(1);
    this.p += 2;
    let arg: number | null = null;
    const a = this.peek();
    if (a.kind === "num") {
      if (a.value.includes(".") || a.value.replace(/^-/, "").length > 5) { this.fail(M.functionArg(nameTok.raw), a.start, a.end); return null; }
      arg = parseInt(a.value, 10);
      this.p++;
    }
    const close = this.peek();
    if (close.kind !== "rparen") {
      if (close.kind === "end") this.fail(M.functionUnclosed(nameTok.raw), nameTok.start, open.end);
      else this.failAt(close, M.functionArg(nameTok.raw));
      return null;
    }
    this.p++;
    const v: Val = { kind: "func", start: nameTok.start, end: close.end, raw: this.text.slice(nameTok.start, close.end), text: "", arg };
    const key = nameTok.words.length === 1 ? nameTok.words[0] : keyNorm(nameTok.raw);
    const canonical = Object.prototype.hasOwnProperty.call(FUNCTIONS, key) ? FUNCTIONS[key] : undefined;
    if (!canonical) {
      this.error(M.unknownFunction(nameTok.raw), nameTok.start, nameTok.end);
      v.name = "";
      return v;
    }
    v.name = canonical;
    if (arg !== null && NO_ARG_FUNCTIONS.has(canonical)) this.error(M.functionNoArg(canonical), a.start, a.end);
    return v;
  }

  private parseList(after: string): Val[] | null {
    const t = this.peek();
    if (t.kind === "ident" && this.peek(1).kind === "lparen") {
      const f = this.parseFunction();
      return this.fatal ? null : [f!];
    }
    if (t.kind !== "lparen") {
      if (t.kind === "end") this.fail(M.needList(after), this.text.length, this.text.length);
      else this.failAt(t, M.needList(after));
      return null;
    }
    this.p++;
    if (this.peek().kind === "rparen") { this.fail(M.emptyList, t.start, this.peek().end); return null; }
    const items: Val[] = [];
    let shown = t.raw;
    for (;;) {
      const v = this.parseValue(shown);
      if (this.fatal) return null;
      items.push(v!);
      const s = this.peek();
      if (s.kind === "comma") { this.p++; shown = s.raw; continue; }
      if (s.kind === "rparen") { this.p++; break; }
      if (s.kind === "end") this.fail(M.listUnclosed, t.start, t.end);
      else this.failAt(s, M.listSep(s.raw));
      return null;
    }
    return items;
  }

  private parseSort(after: string): RqlSort[] {
    const list: RqlSort[] = [];
    for (;;) {
      const t = this.peek();
      if (t.kind === "end") { this.fail(M.needSortField(after), this.text.length, this.text.length); return list; }
      if ((t.kind !== "ident" && t.kind !== "str") || Parser.reserved(t)) { this.failAt(t, M.needField(t.raw)); return list; }
      this.p++;
      const at = this.fieldAt(t);
      const ft = at[0];
      let f = at[1];
      if (f && !filterable(f)) { this.error(M.notAllowed(f.label), ft.start, ft.end); f = null; }
      else if (f && !sortable(f)) { this.error(M.notSortable(f.label), ft.start, ft.end); f = null; }
      let dir: "asc" | "desc" = "asc";
      const a = this.match(ASC);
      if (a > 0) this.p += a;
      else {
        const d = this.match(DESC);
        if (d > 0) { this.p += d; dir = "desc"; }
      }
      if (f) list.push({ field: f.key, dir });
      const c = this.peek();
      if (c.kind !== "comma") return list;
      this.p++;
      after = c.raw;
    }
  }

  // ---------------------------------------------------------------- fields

  private resolve(name: string, at: Tok): RqlField | null {
    const r = resolveField(this.fields, name);
    if (r.field) return r.field;
    if (r.ambiguous) { this.error(M.ambiguousField(name), at.start, at.end); return null; }
    const hint = this.hint(keyNorm(name));
    this.error(hint ? M.unknownFieldHint(name, hint) : M.unknownField(name), at.start, at.end);
    return null;
  }

  /** The field at a field position (its first token already taken): a key or a label — also a label of several words
   * written without quotes (تاریخ ثبت): the words that follow are joined while they begin a label, and the longest label
   * they form wins (a one-word field is never followed by another plain word). */
  private fieldAt(first: Tok): [Tok, RqlField | null] {
    const name = first.kind === "str" ? first.value : first.raw;
    if (first.kind === "ident" && beginsLabel(this.fields, keyNorm(name))) {
      let best = -1;
      let found: { field: RqlField | null; ambiguous: boolean } = { field: null, ambiguous: false };
      for (let k = 0; k < 4; k++) {
        const next = this.peek(k);
        if (next.kind !== "ident") break;
        const joined = this.text.slice(first.start, next.end);
        const look = resolveField(this.fields, joined);
        if (look.field || look.ambiguous) { best = k; found = look; }
        if (!beginsLabel(this.fields, keyNorm(joined))) break;
      }
      if (best >= 0) {
        const end = this.peek(best).end;
        this.p += best + 1;
        const raw = this.text.slice(first.start, end);
        const tk: Tok = { kind: "ident", start: first.start, end, raw, value: raw, words: keyNorm(raw).split(" ") };
        if (found.ambiguous) this.error(M.ambiguousField(raw), tk.start, tk.end);
        return [tk, found.field];
      }
    }
    return [first, this.resolve(name, first)];
  }

  /** The field a misspelt name is closest to — among the fields the person may search on, so that a hidden or sensitive
   * field is never named. */
  private hint(nk: string): string | null {
    const { labels, keys } = namesOf(this.fields);
    const max = nk.length <= 4 ? 1 : 2;
    let best: RqlField | null = null;
    let bestDistance = Number.MAX_SAFE_INTEGER;
    for (let i = 0; i < this.fields.length; i++) {
      if (!filterable(this.fields[i])) continue;
      for (const candidate of [labels[i], keys[i]]) {
        if (Math.abs(candidate.length - nk.length) > max) continue; // further than max whatever the letters
        const d = distance(nk, candidate);
        if (d < bestDistance) { bestDistance = d; best = this.fields[i]; }
      }
    }
    return best && bestDistance <= max ? best.label : null;
  }

  private usable(f: RqlField, at: Tok): boolean {
    if (!filterable(f)) { this.error(M.notAllowed(f.label), at.start, at.end); return false; }
    if (family(f.type) === "none") { this.error(M.notSearchable(f.label), at.start, at.end); return false; }
    return true;
  }

  // ---------------------------------------------------------------- compilation

  private compare(f: RqlField, ft: Tok, op: string, opShown: string, ot: { start: number; end: number }, v: Val): Node {
    if (!this.usable(f, ft)) return {};
    const fam = family(f.type);
    const label = f.label;
    const ordering = [">", ">=", "<", "<="].includes(op);
    const like = op === "~" || op === "!~";
    const opError = () => this.err(M.opNotFor(opShown, label), ot.start, ot.end);
    const allowed = fam === "text" ? true
      : fam === "number" || fam === "date" || fam === "datetime" ? !like
      : fam === "multi" || fam === "users" ? !ordering
      : op === "=" || op === "!=";
    if (!allowed) return opError();
    const jop = fam === "multi" || fam === "users" ? (op === "=" || op === "~" ? "contains" : "ncontains") : opName(op);

    if (v.kind === "empty") {
      if (op === "=") return bare(f.key, "empty");
      if (op === "!=") return bare(f.key, "notEmpty");
      return opError();
    }
    // a quoted text of spaces only is no value: = « » is IS EMPTY for fields of text, options, people, groups and units
    // (never an option or a name to look up)
    if (v.kind === "str" && v.quoted && (op === "=" || op === "!=") && !["number", "date", "datetime", "bool"].includes(fam) && trimSpace(v.text).length === 0)
      return bare(f.key, op === "=" ? "empty" : "notEmpty");
    if (v.kind === "ref") return refLeaf(f.key, jop, v.text);
    if (v.kind === "func" && v.name === "") return {};
    if (v.kind === "func" && !["date", "datetime", "user", "users", "group", "unit"].includes(fam))
      return this.err(M.functionNotFor(v.name!, label), v.start, v.end);

    switch (fam) {
      case "text": {
        if (v.kind === "str" && !v.quoted) return this.err(M.quote(v.raw), v.start, v.end);
        const s = v.kind === "str" || v.kind === "num" || v.kind === "date" ? v.text : null;
        if (s === null) return this.err(M.badValue(label, v.raw), v.start, v.end);
        if (like) {
          // a star at the start or the end is a wildcard (starts / ends with), unless written \* in "…"
          const lead = s.startsWith("*") && !v.literalLead;
          let core = lead ? s.slice(1) : s;
          const trail = core.endsWith("*") && !v.literalTrail;
          if (trail) core = core.slice(0, -1);
          if (trimSpace(core).length === 0) return this.err(M.emptyText, v.start, v.end);
          const kind = lead && !trail ? "endsWith" : !lead && trail ? "startsWith" : "contains";
          if (kind === "contains") return leaf(f.key, jop, core);
          const l = leaf(f.key, kind, core);
          return op === "~" ? l : notOf(l);
        }
        // a text of spaces only is no value: = « » is IS EMPTY (the way SQL reads a blank value), never a literal
        if (trimSpace(s).length === 0) {
          if (op === "=") return bare(f.key, "empty");
          if (op === "!=") return bare(f.key, "notEmpty");
          return this.err(M.emptyText, v.start, v.end);
        }
        return leaf(f.key, jop, s);
      }
      case "number": {
        const canonical = v.kind === "num" ? v.text : v.kind === "str" ? numberText(v.text) : null;
        if (canonical === null) return this.err(M.notNumber(label, v.kind === "str" ? v.text : v.raw), v.start, v.end);
        const number = numberNode(canonical);
        return number !== null ? leaf(f.key, jop, number) : this.err(M.longNumber(v.kind === "str" ? v.text : v.raw), v.start, v.end);
      }
      case "choice":
      case "multi": {
        if (v.kind !== "str" && v.kind !== "num") return this.err(M.notOption(v.raw, label), v.start, v.end);
        const value = this.option(f, v);
        return value === null ? {} : leaf(f.key, jop, value);
      }
      case "bool": {
        let b: boolean | null = v.kind === "bool" ? v.bool! : null;
        if (v.kind === "str" && v.quoted) {
          const k = keyNorm(v.text);
          b = k === "true" || k === "بله" ? true : k === "false" || k === "خیر" ? false : null;
        }
        if (b === null) return this.err(M.notBool(label, v.kind === "str" ? v.text : v.raw), v.start, v.end);
        return leaf(f.key, jop, b);
      }
      case "date":
      case "datetime":
        return this.temporal(f, fam, op, jop, v);
      case "user":
      case "users":
      case "group":
      case "unit": {
        if (v.kind === "func") {
          const negate = op === "!=" || op === "!~";
          const pair = `${fam}:${v.name}`;
          const l: Node | null =
            pair === "user:currentUser" ? bare(f.key, "isMe")
            : pair === "users:currentUser" ? refLeaf(f.key, jop, "user.id")
            : pair === "group:myGroups" ? bare(f.key, "inMyGroups")
            : pair === "unit:myUnit" ? bare(f.key, "inMyUnit")
            : pair === "unit:myUnitTree" ? bare(f.key, "inMyUnitTree")
            : null;
          if (!l) return this.err(M.functionNotFor(v.name!, label), v.start, v.end);
          return fam === "users" || !negate ? l : notOf(l);
        }
        if (v.kind !== "str" && v.kind !== "num") return this.err(M.badValue(label, v.raw), v.start, v.end);
        return leaf(f.key, jop, this.principal(fam === "user" || fam === "users" ? "user" : fam, v));
      }
    }
    return this.err(M.notSearchable(label), ft.start, ft.end);
  }

  private option(f: RqlField, v: Val): string | null {
    const text = v.text;
    const options = f.options ?? [];
    if (options.length === 0) {
      if (v.kind === "str" && !v.quoted) { this.error(M.quote(v.raw), v.start, v.end); return null; }
      return text;
    }
    for (const o of options) if (o.value === text) return o.value;
    const nk = keyNorm(text);
    for (const o of options) if (keyNorm(o.label) === nk) return o.value;
    for (const o of options) if (keyNorm(o.value) === nk) return o.value;
    this.error(M.notOption(text, f.label), v.start, v.end);
    return null;
  }

  private principal(kind: string, v: Val): string {
    const text = trimSpace(v.text);
    if (GUID.test(text)) return text.toLowerCase();
    this.names.push({ kind, text, start: v.start, end: v.end });
    if (!this.opt.resolveName) return text;
    const r = this.opt.resolveName(kind, text);
    if (r.id) return r.id;
    this.error(r.error ?? M.nameNotFound(kind, text), v.start, v.end);
    return text;
  }

  // ---------------------------------------------------------------- dates

  private nowInstant(): string {
    const ms = (this.opt.now ?? new Date()).getTime();
    return instant(Math.floor(ms / 1000) * 1000);
  }

  /** A relative date (-7d, -3m …): null when it falls outside the years dates may name. */
  private relDay(v: Val): Day | null {
    if (v.unit === "d") return bounded(addDays(this.today, v.amount!));
    if (v.unit === "w") return bounded(addDays(this.today, v.amount! * 7));
    const j = toJalali(this.today);
    const [ny, nm] = addMonths(j.y, j.m, v.unit === "m" ? v.amount! : v.amount! * 12);
    return jalaliDay(ny, nm, j.d);
  }

  /** The day of a date function: null when it falls outside the years dates may name. */
  private functionDay(v: Val): Day | null {
    const n = v.arg ?? 0;
    const j = toJalali(this.today);
    switch (v.name) {
      case "today": return bounded(addDays(this.today, n));
      case "startOfWeek": return bounded(addDays(this.today, -daysSinceSaturday(this.today) + 7 * n));
      case "endOfWeek": return bounded(addDays(this.today, -daysSinceSaturday(this.today) + 7 * n + 6));
      case "startOfMonth": { const [ny, nm] = addMonths(j.y, j.m, n); return jalaliDay(ny, nm, 1); }
      case "endOfMonth": { const [ny, nm] = addMonths(j.y, j.m, n); return jalaliDay(ny, nm, 31); }
      case "startOfYear": return jalaliDay(j.y + n, 1, 1);
      default: return jalaliDay(j.y + n, 12, 30); // endOfYear
    }
  }

  /** A date value as a day or an instant (ok false = not a date; the error is reported). */
  private dateValue(f: RqlField, v: Val): { day: Day | null; instant: string | null; ok: boolean } {
    switch (v.kind) {
      case "date": return { day: v.day!, instant: null, ok: true };
      case "rel": {
        const rd = this.relDay(v);
        if (rd) return { day: rd, instant: null, ok: true };
        this.error(M.farDate(v.raw), v.start, v.end);
        return { day: null, instant: null, ok: false };
      }
      case "func": {
        if (v.name === "now") return { day: null, instant: this.nowInstant(), ok: true };
        if (!DAY_FUNCTIONS.has(v.name!)) {
          this.error(M.functionNotFor(v.name!, f.label), v.start, v.end);
          return { day: null, instant: null, ok: false };
        }
        const fd = this.functionDay(v);
        if (fd) return { day: fd, instant: null, ok: true };
        this.error(M.farDate(v.raw), v.start, v.end);
        return { day: null, instant: null, ok: false };
      }
      case "str":
        if (v.quoted) {
          const { day, instant: at } = dateText(v.text);
          if (day || at) return { day, instant: at, ok: true };
          this.error(M.notDate(f.label, v.text), v.start, v.end);
          return { day: null, instant: null, ok: false };
        }
        break;
    }
    this.error(M.notDate(f.label, v.kind === "str" ? v.text : v.raw), v.start, v.end);
    return { day: null, instant: null, ok: false };
  }

  private temporal(f: RqlField, fam: string, op: string, jop: string, v: Val): Node {
    const ordering = [">", ">=", "<", "<="].includes(op);
    const after = op === ">" || op === ">=";
    // rolling windows stay relative: withinLastDays / olderThanDays (now() and -Nd / -Nw on instants)
    if (ordering && v.kind === "func" && v.name === "now") return leaf(f.key, after ? "withinLastDays" : "olderThanDays", 0);
    if (ordering && fam === "datetime" && v.kind === "rel" && (v.unit === "d" || v.unit === "w"))
      return leaf(f.key, after ? "withinLastDays" : "olderThanDays", -v.amount! * (v.unit === "w" ? 7 : 1) || 0);
    const { day, instant: at, ok } = this.dateValue(f, v);
    if (!ok) return {};
    if (at !== null) return leaf(f.key, jop, at);
    const d = day!;
    if (fam === "date") return leaf(f.key, jop, iso(d));
    // a day against instants: the Tehran day from its midnight to the next
    const start = dayStart(d);
    const next = dayStart(addDays(d, 1));
    switch (op) {
      case "=": return dayRange(f.key, start, next);
      case "!=": return notOf(dayRange(f.key, start, next));
      case ">": return leaf(f.key, "gte", next);
      case ">=": return leaf(f.key, "gte", start);
      case "<": return leaf(f.key, "lt", start);
      default: return leaf(f.key, "lt", next);
    }
  }

  private inList(f: RqlField, ft: Tok, shown: string, opStart: number, opEnd: number, items: Val[], negate: boolean): Node {
    if (!this.usable(f, ft)) return {};
    const fam = family(f.type);
    const opTok = { start: opStart, end: opEnd };
    const mergeable = ["text", "number", "choice", "user", "group", "unit"].includes(fam);
    const values: unknown[] = [];
    const others: Node[] = [];
    for (const v of items) {
      // «IN (1,500,000)» reads as 1, 500 and 000: a number item with a leading zero is no amount anybody writes
      if (fam === "number" && v.kind === "num" && leadingZero(v.raw)) { this.error(M.listZero(v.raw), v.start, v.end); continue; }
      const l = this.compare(f, ft, "=", shown, opTok, v);
      if (mergeable && Object.keys(l).length === 3 && l.op === "eq" && "value" in l) values.push(l.value);
      else others.push(l);
    }
    const nodes: Node[] = [];
    if (values.length > 0) nodes.push(leaf(f.key, "in", values));
    nodes.push(...others);
    const result = nodes.length === 1 ? nodes[0] : group("any", nodes);
    return negate ? negateNode(result) : result;
  }

  private range(f: RqlField, ft: Tok, shown: string, opStart: number, opEnd: number, a: Val, b: Val): Node {
    if (!this.usable(f, ft)) return {};
    const fam = family(f.type);
    if (!["number", "text", "date", "datetime"].includes(fam)) return this.err(M.opNotFor(shown, f.label), opStart, opEnd);
    for (const v of [a, b]) if (v.kind === "ref" || v.kind === "empty") return this.err(M.badValue(f.label, v.raw), v.start, v.end);
    if (fam === "number" || fam === "text") {
      const x = fam === "number" ? this.rangeNumber(f, a) : this.rangeText(f, a);
      const y = fam === "number" ? this.rangeNumber(f, b) : this.rangeText(f, b);
      if (x === null || y === null) return {};
      return leaf(f.key, "between", [x, y]);
    }
    const r1 = this.dateValue(f, a);
    const r2 = this.dateValue(f, b);
    if (!r1.ok || !r2.ok) return {};
    if (fam === "date") return leaf(f.key, "between", [r1.instant ?? iso(r1.day!), r2.instant ?? iso(r2.day!)]);
    if (r1.instant !== null && r2.instant !== null) return leaf(f.key, "between", [r1.instant, r2.instant]);
    const lower = leaf(f.key, "gte", r1.instant ?? dayStart(r1.day!));
    const upper = r2.instant !== null ? leaf(f.key, "lte", r2.instant) : leaf(f.key, "lt", dayStart(addDays(r2.day!, 1)));
    return { all: [lower, upper] };
  }

  private rangeNumber(f: RqlField, v: Val): number | null {
    if (v.kind === "func") { this.error(M.functionNotFor(v.name!, f.label), v.start, v.end); return null; }
    const canonical = v.kind === "num" ? v.text : v.kind === "str" ? numberText(v.text) : null;
    if (canonical === null) { this.error(M.notNumber(f.label, v.kind === "str" ? v.text : v.raw), v.start, v.end); return null; }
    const number = numberNode(canonical);
    if (number !== null) return number;
    this.error(M.longNumber(v.kind === "str" ? v.text : v.raw), v.start, v.end);
    return null;
  }

  private rangeText(f: RqlField, v: Val): string | null {
    if (v.kind === "func") { this.error(M.functionNotFor(v.name!, f.label), v.start, v.end); return null; }
    if (v.kind === "str" && !v.quoted) { this.error(M.quote(v.raw), v.start, v.end); return null; }
    if (v.kind === "str" || v.kind === "num" || v.kind === "date") return v.text;
    this.error(M.badValue(f.label, v.raw), v.start, v.end);
    return null;
  }
}

function opName(op: string): string {
  switch (op) {
    case "=": return "eq";
    case "!=": return "ne";
    case ">": return "gt";
    case ">=": return "gte";
    case "<": return "lt";
    case "<=": return "lte";
    case "~": return "contains";
    default: return "ncontains";
  }
}

function negateNode(n: Node): Node {
  if ("field" in n) {
    if (n.op === "in" || n.op === "contains") return { ...n, op: n.op === "in" ? "nin" : "ncontains" };
    return notOf(n);
  }
  if (Array.isArray(n.any) && n.any.every((x: Node) => x && x.op === "contains"))
    return { all: n.any.map((x: Node) => ({ ...x, op: "ncontains" })) };
  return notOf(n);
}

function distance(a: string, b: string): number {
  let prev = Array.from({ length: b.length + 1 }, (_, j) => j);
  let cur = new Array<number>(b.length + 1).fill(0);
  for (let i = 1; i <= a.length; i++) {
    cur[0] = i;
    for (let j = 1; j <= b.length; j++) cur[j] = Math.min(cur[j - 1] + 1, prev[j] + 1, prev[j - 1] + (a[i - 1] === b[j - 1] ? 0 : 1));
    [prev, cur] = [cur, prev];
  }
  return prev[b.length];
}

/** The compared forms (keyNorm) of the labels and keys of a field list, once per list: the editor parses, scans and
 * suggests on every key press, and a long text names many fields. */
interface FieldNames { labels: string[]; keys: string[] }

const NAMES = new WeakMap<RqlField[], FieldNames>();

function namesOf(fields: RqlField[]): FieldNames {
  let names = NAMES.get(fields);
  if (!names || names.labels.length !== fields.length) {
    names = { labels: fields.map((f) => keyNorm(f.label)), keys: fields.map((f) => keyNorm(f.key)) };
    NAMES.set(fields, names);
  }
  return names;
}

const beginsLabel = (fields: RqlField[], nk: string) => namesOf(fields).labels.some((l) => l.startsWith(nk + " "));

/** A field by key, else by label (own fields before system $fields), else by key ignoring case. */
export function resolveField(fields: RqlField[], name: string): { field: RqlField | null; ambiguous: boolean } {
  for (const f of fields) if (f.key === name) return { field: f, ambiguous: false };
  const nk = keyNorm(name);
  const { labels, keys } = namesOf(fields);
  const byLabel = fields.filter((_, i) => labels[i] === nk);
  const own = byLabel.filter((f) => !f.key.startsWith("$"));
  if (own.length > 1) return { field: null, ambiguous: true };
  if (own.length === 1) return { field: own[0], ambiguous: false };
  if (byLabel.length > 0) return { field: byLabel[0], ambiguous: false };
  const i = keys.indexOf(nk);
  return { field: i >= 0 ? fields[i] : null, ambiguous: false };
}

export function parse(text: string | null | undefined, fields: RqlField[], options: RqlOptions = {}): RqlResult {
  return new Parser(text ?? "", fields, options).run();
}

// ================================================================== formatter

const str = (v: unknown): string =>
  v === null || v === undefined ? "" : typeof v === "string" ? v : typeof v === "object" ? JSON.stringify(v) : String(v);

const isBlank = (v: unknown) =>
  v === null || v === undefined || (typeof v === "string" && trimSpace(v) === "") || (Array.isArray(v) && v.length === 0)
  || (typeof v === "object" && !Array.isArray(v) && Object.keys(v as object).length === 0);

function num(v: unknown): number | null {
  if (typeof v === "number") return v;
  if (typeof v === "string") {
    const t = numberText(v);
    return t === null ? null : Number(t);
  }
  return null;
}

export function quote(s: string): string {
  return s.includes("«") || s.includes("»") ? '"' + s.split("\\").join("\\\\").split('"').join('\\"') + '"' : "«" + s + "»";
}

/** The text of ~ (contains, or starts / ends with when wildLead / wildTrail): a star at the value's own start or end is
 * written \* in "…", so it reads back as a star, not as a wildcard. */
function like(value: string, wildLead: boolean, wildTrail: boolean): string {
  if (!value.startsWith("*") && !value.endsWith("*")) return quote((wildLead ? "*" : "") + value + (wildTrail ? "*" : ""));
  let out = '"' + (wildLead ? "*" : "");
  for (let i = 0; i < value.length; i++) {
    const ch = value[i];
    if (ch === "\\" || ch === '"' || (ch === "*" && (i === 0 || i === value.length - 1))) out += "\\";
    out += ch;
  }
  return out + (wildTrail ? "*" : "") + '"';
}

function bareSafe(s: string): boolean {
  if (s.length === 0 || !isIdentStart(s[0]) || Array.from(s.slice(1)).some((c) => !isIdentPart(c)) || s.endsWith(ZWNJ)) return false;
  if (s.startsWith("user.") || s.startsWith("env.")) return false;
  const k = keyNorm(s);
  return !k.split(" ").some((w) => KEYWORD_WORDS.has(w)) && !Object.prototype.hasOwnProperty.call(FUNCTIONS, k);
}

/** A field name as RQL writes it: bare when it reads back as one name, else «quoted». */
export const writeName = (s: string) => (bareSafe(s) ? s : quote(s));

/** A date-only value (ISO or Jalali) written as a day (writtenDay). */
function dayText(s: string): string | null {
  const m = DAY_RX.exec(trimSpace(latin(s)));
  if (!m) return null;
  const day = validDate(+m[1], +m[2], +m[3]);
  return day ? writtenDay(day) : null;
}

/** A day as RQL reads it back: Jalali in the years 1200–1600, else ISO (Gregorian 1700–2999). */
function writtenDay(day: Day): string {
  const j = toJalali(day);
  return j.y >= 1200 && j.y <= 1600 ? `${pad(j.y, 4)}/${pad(j.m)}/${pad(j.d)}` : iso(day);
}

/** An instant that starts a Tehran day (its midnight, or 01:00 on a day whose midnight the clocks skipped), as that day. */
function midnightDay(s: string): string | null {
  // the parser's own instants as they are (the start of 1700-01-01 in Tehran is in 1699), others through dateText
  const at = /^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$/.test(s) ? s : dateText(s).instant;
  if (at === null) return null;
  const ms = Date.parse(at);
  const day = fromMs(ms + tehranOffset(ms) * 60000);
  return dayStart(day) === at ? writtenDay(day) : null;
}

class Formatter {
  constructor(private fields: RqlField[], private opt: RqlFormatOptions) {}

  private kw(en: string, fa: string) { return this.opt.persian ? fa : en; }
  private get sep() { return this.opt.persian ? "، " : ", "; }

  node(n: unknown): string {
    if (!n || typeof n !== "object" || Array.isArray(n)) return "";
    const o = n as Node;
    if (Array.isArray(o.all))
      return o.all.map((x: Node) => (isGroup(x, "any") ? "(" + this.node(x) + ")" : this.node(x))).filter((s: string) => s.length > 0).join(this.kw(" AND ", " و "));
    if (Array.isArray(o.any))
      return o.any.map((x: Node) => (isGroup(x, "all") ? "(" + this.node(x) + ")" : this.node(x))).filter((s: string) => s.length > 0).join(this.kw(" OR ", " یا "));
    if ("not" in o) {
      const inner = this.node(o.not);
      if (inner.length === 0) return "";
      return this.kw("NOT ", "نه ") + (isGroup(o.not, "all") || isGroup(o.not, "any") ? "(" + inner + ")" : inner);
    }
    return this.leaf(o);
  }

  sort(sort: RqlSort[]): string {
    return this.kw("ORDER BY ", "مرتب بر اساس ") + sort.map((s) => this.fieldName(s.field) + " " + (s.dir === "desc" ? this.kw("DESC", "نزولی") : this.kw("ASC", "صعودی"))).join(this.sep);
  }

  private fieldOf(key: string) { return this.fields.find((f) => f.key === key) ?? null; }

  /** The label when it reads back as the same field (keys win over labels, own fields over system ones), else the key. */
  private fieldName(key: string): string {
    const f = this.fieldOf(key);
    if (f && !this.opt.useKeys && resolveField(this.fields, f.label).field?.key === key) return writeName(f.label);
    return writeName(key);
  }

  private leaf(o: Node): string {
    const key = typeof o.field === "string" ? o.field : "";
    const op = typeof o.op === "string" ? o.op : "eq";
    const f = this.fieldOf(key);
    const fam = f ? family(f.type) : "";
    const name = this.fieldName(key);
    if (typeof o.ref === "string") {
      // «~ currentUser()» only where the parser reads it back as user.id: a field of several users
      const refText = o.ref === "user.id" && (op === "contains" || op === "ncontains") && fam === "users" ? "currentUser()" : o.ref;
      return `${name} ${symbol(op)} ${refText}`;
    }
    const value = o.value;
    switch (op) {
      case "empty": return name + this.kw(" IS EMPTY", " خالی است");
      case "notEmpty": return name + this.kw(" IS NOT EMPTY", " خالی نیست");
      case "isMe": return name + " = currentUser()";
      case "inMyGroups": return name + this.kw(" IN ", " در ") + "myGroups()";
      case "inMyUnit": return name + " = myUnit()";
      case "inMyUnitTree": return name + this.kw(" IN ", " در ") + "myUnitTree()";
      case "withinLastDays": return `${name} >= ${relative(value)}`;
      case "olderThanDays": return `${name} < ${relative(value)}`;
      case "in":
      case "nin": {
        const items = Array.isArray(value) ? value : [value];
        return name + (op === "in" ? this.kw(" IN ", " در ") : this.kw(" NOT IN ", " نه در ")) + "(" + items.map((x) => this.value(f, fam, x, "eq")).join(this.sep) + ")";
      }
      case "between": {
        const items = Array.isArray(value) ? value : [];
        return `${name} ${this.kw("BETWEEN", "بین")} ${this.value(f, fam, items[0] ?? null, "between")} ${this.kw("AND", "و")} ${this.value(f, fam, items[1] ?? null, "between")}`;
      }
      case "startsWith": return `${name} ~ ${like(str(value), false, true)}`;
      case "endsWith": return `${name} ~ ${like(str(value), true, false)}`;
    }
    if ((op === "eq" || op === "ne") && isBlank(value)) return name + (op === "eq" ? this.kw(" IS EMPTY", " خالی است") : this.kw(" IS NOT EMPTY", " خالی نیست"));
    if (["contains", "ncontains", "eq", "ne", "gt", "gte", "lt", "lte"].includes(op)) return `${name} ${symbol(op)} ${this.value(f, fam, value, op)}`;
    return `${name} ${op} ${this.value(f, fam, value, op)}`;
  }

  private value(f: RqlField | null, fam: string, v: unknown, op: string): string {
    if (v === null || v === undefined) return "EMPTY";
    const s = str(v);
    switch (fam) {
      case "number": {
        if (typeof v === "number") return numberString(v);
        const t = numberText(s);
        return t !== null ? canonicalNumber(t) : quote(s);
      }
      case "bool":
        return s === "true" || s === "false" ? s : quote(s);
      case "choice":
      case "multi":
        return quote(optionLabel(f!, s) ?? s);
      case "date":
        return dayText(s) ?? quote(s);
      case "datetime": {
        const midnight = op === "gte" || op === "lt" ? midnightDay(s) : null;
        if (midnight) return midnight;
        const plain = dayText(s);
        if (plain && !s.includes("T")) return plain;
        return quote(s);
      }
      case "user":
      case "users":
      case "group":
      case "unit":
        return quote(this.opt.nameOf?.(fam === "users" ? "user" : fam, s) ?? s);
      case "text":
        return op === "contains" || op === "ncontains" ? like(s, false, false) : quote(s);
      default:
        if (typeof v === "boolean") return s;
        if (typeof v === "number") return numberString(v);
        return quote(s);
    }
  }
}

function isGroup(n: unknown, kind: "all" | "any"): boolean {
  return !!n && typeof n === "object" && Array.isArray((n as Node)[kind]) && (n as Node)[kind].length > 1;
}

function symbol(op: string): string {
  switch (op) {
    case "eq": return "=";
    case "ne": return "!=";
    case "gt": return ">";
    case "gte": return ">=";
    case "lt": return "<";
    case "lte": return "<=";
    case "contains": return "~";
    case "ncontains": return "!~";
    default: return op;
  }
}

/** A rolling window of days as a relative date (-7d; weeks when the days need more than five digits). */
function relative(value: unknown): string {
  const n = num(value) ?? 0;
  if (n === 0) return "now()";
  const days = Math.abs(n);
  const text = days > 99999 && days % 7 === 0 ? numberString(days / 7) + "w" : numberString(days) + "d";
  return (n > 0 ? "-" : "+") + text;
}

function optionLabel(f: RqlField, value: string): string | null {
  const options = f.options ?? [];
  if (options.length === 0) return null;
  const option = options.find((o) => o.value === value);
  if (!option) return null;
  if (options.some((o) => o.value === option.label && o.value !== value)) return null;
  const nk = keyNorm(option.label);
  return options.find((o) => o.value === option.value || keyNorm(o.label) === nk) === option ? option.label : null;
}

/** Condition (+ sort) → RQL text; the ConditionBuilder and the text stay interchangeable. */
export function format(condition: Condition | null | undefined, sort: RqlSort[] | null | undefined, fields: RqlField[], options: RqlFormatOptions = {}): string {
  const f = new Formatter(fields, options);
  let text = !condition || isBlank(condition) || isEmptyGroup(condition) ? "" : f.node(condition);
  if (sort && sort.length > 0) text = (text.length > 0 ? text + " " : "") + f.sort(sort);
  return text;
}

function isEmptyGroup(c: unknown): boolean {
  const o = c as Node;
  return Object.keys(o).length === 1 && ((Array.isArray(o.all) && o.all.length === 0) || (Array.isArray(o.any) && o.any.length === 0));
}


// ================================================================== editor support (RqlInput)

export type RqlTokenKind = "field" | "keyword" | "operator" | "string" | "number" | "date" | "function" | "ref" | "value" | "paren" | "comma" | "error";
export interface RqlToken { kind: RqlTokenKind; start: number; end: number }

/** What may come next: a field, an operator, a value, AND/OR/ORDER BY, a sort field, a sort direction or "," after it. */
export type RqlExpect = "field" | "operator" | "value" | "connector" | "sort" | "direction" | "sortEnd";

export interface RqlState {
  expect: RqlExpect;
  /** the field of the clause being written (operator and value suggestions) */
  field: RqlField | null;
  /** where that field's name starts in the text */
  fieldStart: number | null;
  /** the text uses Persian keywords */
  persian: boolean;
  /** where a keyword of several words still being typed at the end of the text starts (IS NOT …, خالی …, ORDER …) */
  partialStart: number | null;
  tokens: RqlToken[];
}

/**
 * Colours and the expected next element, from a forgiving walk over the tokens (the editor's view; parse() decides
 * validity). Unknown fields still count as fields so the walk keeps its place.
 */
export function scan(text: string, fields: RqlField[]): RqlState {
  const toks = lex(text);
  const tokens: RqlToken[] = [];
  let expect: RqlExpect = "field";
  let field: RqlField | null = null;
  let fieldStart: number | null = null;
  let persian = false;
  let list = 0; // 1: after IN, 2: inside IN ( … )
  let between = 0; // 1: the first value of BETWEEN, 2: waiting for its AND
  let partial: number | null = null; // start of the first word of an unfinished keyword of several words
  let p = 0;
  // the words up to the end of the text begin one of the phrases without finishing it (ORDER, مرتب بر …): their token count
  const unfinished = (alternatives: Phrases): number => {
    const words: string[] = [];
    let k = p;
    for (; toks[k].kind === "ident"; k++) words.push(...toks[k].words);
    if (k === p || toks[k].kind !== "end") return 0;
    return alternatives.some((phrase) => phrase.length > words.length && words.every((w, i) => phrase[i] === w)) ? k - p : 0;
  };
  const at = (alternatives: Phrases): number => {
    for (const phrase of alternatives) {
      let t = p;
      let w = 0;
      let ok = true;
      for (const word of phrase) {
        const tk = toks[t];
        if (!tk || tk.kind !== "ident" || w >= tk.words.length || tk.words[w] !== word) { ok = false; break; }
        if (++w === tk.words.length) { t++; w = 0; }
      }
      if (ok && w === 0) {
        if (phrase[0].charCodeAt(0) > 127) persian = true;
        return t - p;
      }
    }
    return 0;
  };
  const mark = (kind: RqlTokenKind, count = 1, unfinishedKeyword = false) => {
    partial = unfinishedKeyword ? partial ?? toks[p].start : null;
    for (let i = 0; i < count; i++) tokens.push({ kind, start: toks[p + i].start, end: toks[p + i].end });
    p += count;
  };
  const valueDone = () => {
    if (list === 2) return;
    list = 0;
    if (between === 1) between = 2;
    expect = "connector";
  };
  while (p < toks.length && toks[p].kind !== "end") {
    const t = toks[p];
    if (t.kind === "bad") { mark("error"); break; }
    let n = 0;
    if (expect === "field" || expect === "sort") {
      if (expect === "field" && (n = at(NOT)) > 0) { mark("keyword", n); continue; }
      if ((n = at(ORDER_BY)) > 0) { mark("keyword", n); expect = "sort"; continue; }
      if (expect === "field" && tokens.length === 0 && (n = unfinished(ORDER_BY)) > 0) { mark("keyword", n, true); continue; }
      if (expect === "field" && t.kind === "lparen") { mark("paren"); continue; }
      if (t.kind === "ident" || t.kind === "str") {
        const name = t.kind === "str" ? t.value : t.raw;
        field = resolveField(fields, name).field;
        fieldStart = t.start;
        let count = 1;
        // a label of several words written without quotes: the longest label the words form (as the parser joins them)
        if (t.kind === "ident" && beginsLabel(fields, keyNorm(name)))
          for (let k = 1; k <= 4 && toks[p + k]?.kind === "ident"; k++) {
            const joined = text.slice(t.start, toks[p + k].end);
            const r = resolveField(fields, joined);
            if (r.field || r.ambiguous) { field = r.field; count = k + 1; }
            if (!beginsLabel(fields, keyNorm(joined))) break;
          }
        mark("field", count);
        expect = expect === "sort" ? "direction" : "operator";
        continue;
      }
      mark("error");
    } else if (expect === "operator") {
      if (t.kind === "op") { mark("operator"); expect = "value"; continue; }
      if ((n = at(NOT_IN)) > 0 || (n = at(IN)) > 0) { mark("keyword", n); expect = "value"; list = 1; continue; }
      if ((n = at(IS_NOT_EMPTY)) > 0 || (n = at(IS_EMPTY)) > 0) { mark("keyword", n); expect = "connector"; continue; }
      if ((n = at(BETWEEN)) > 0) { mark("keyword", n); expect = "value"; between = 1; continue; }
      // the first word of a longer operator being typed: IS, NOT, خالی
      if (t.kind === "ident" && ["is", "not", "نه", "خالی"].includes(t.words[0])) { mark("keyword", 1, true); continue; }
      mark("error");
    } else if (expect === "value") {
      if (list === 1 && t.kind === "lparen") { mark("paren"); list = 2; continue; }
      if (list === 2 && t.kind === "comma") { mark("comma"); continue; }
      if (list === 2 && t.kind === "rparen") { mark("paren"); list = 0; expect = "connector"; continue; }
      if (t.kind === "ident" && toks[p + 1]?.kind === "lparen") {
        let j = p + 1;
        while (j < toks.length - 1 && toks[j].kind !== "rparen") j++;
        const closed = toks[j].kind === "rparen";
        tokens.push({ kind: "function", start: t.start, end: closed ? toks[j].end : toks[j - 1].end });
        p = closed ? j + 1 : j;
        valueDone();
        continue;
      }
      const kind: RqlTokenKind = t.kind === "str" ? "string" : t.kind === "num" ? "number" : t.kind === "date" || t.kind === "rel" ? "date"
        : t.kind === "ident" ? (t.raw.startsWith("user.") || t.raw.startsWith("env.") ? "ref" : "value") : "error";
      mark(kind);
      if (kind !== "error") valueDone();
    } else if (expect === "connector") {
      if (between === 2 && (n = at(AND)) > 0) { mark("keyword", n); between = 0; expect = "value"; continue; }
      if ((n = at(AND)) > 0 || (n = at(OR)) > 0) { mark("keyword", n); expect = "field"; continue; }
      if ((n = at(ORDER_BY)) > 0) { mark("keyword", n); expect = "sort"; continue; }
      if ((n = unfinished(ORDER_BY)) > 0) { mark("keyword", n, true); continue; }
      if (t.kind === "rparen") { mark("paren"); continue; }
      mark("error");
    } else {
      if (expect === "direction" && ((n = at(ASC)) > 0 || (n = at(DESC)) > 0)) { mark("keyword", n); expect = "sortEnd"; continue; }
      if (t.kind === "comma") { mark("comma"); expect = "sort"; continue; }
      mark("error");
    }
  }
  return { expect, field, fieldStart, persian, partialStart: partial, tokens };
}

export interface RqlSuggestion {
  /** shown in the list */
  label: string;
  /** replaces the word at the cursor */
  insert: string;
  kind: "field" | "operator" | "keyword" | "value" | "function";
  detail?: string;
}

const OPS_BY_FAMILY: Record<string, string[]> = {
  text: ["=", "!=", "~", "!~", "IN", "NOT IN", "IS EMPTY", "IS NOT EMPTY"],
  number: ["=", "!=", ">", ">=", "<", "<=", "BETWEEN", "IN", "IS EMPTY"],
  date: [">=", "<=", "=", ">", "<", "BETWEEN", "IS EMPTY"],
  datetime: [">=", "<=", "=", ">", "<", "BETWEEN", "IS EMPTY"],
  bool: ["=", "!="],
  choice: ["=", "!=", "IN", "NOT IN", "IS EMPTY"],
  multi: ["~", "!~", "IN", "NOT IN", "IS EMPTY"],
  user: ["=", "!=", "IN", "IS EMPTY"],
  users: ["~", "!~", "IS EMPTY"],
  group: ["=", "!=", "IN", "IS EMPTY"],
  unit: ["=", "!=", "IN", "IS EMPTY"],
};

const FA_KEYWORDS: Record<string, string> = {
  IN: "در", "NOT IN": "نه در", "IS EMPTY": "خالی است", "IS NOT EMPTY": "خالی نیست", BETWEEN: "بین",
  AND: "و", OR: "یا", "ORDER BY": "مرتب بر اساس", ASC: "صعودی", DESC: "نزولی", NOT: "نه",
};

const DATE_VALUES: [string, string][] = [
  ["today()", "امروز"], ["startOfWeek()", "آغاز هفته (شنبه)"], ["startOfMonth()", "آغاز ماه جاری"], ["endOfMonth()", "پایان ماه جاری"],
  ["startOfYear()", "آغاز سال جاری"], ["now()", "همین لحظه"], ["-7d", "۷ روز پیش"], ["-1m", "یک ماه پیش"],
];

/**
 * Suggestions for the word at the cursor: fields, operators that fit the field, option values, functions and keywords.
 * People come from the directory: the component searches them itself when state.field is a person field.
 */
export function suggest(text: string, cursor: number, fields: RqlField[]): { from: number; to: number; typed: string; items: RqlSuggestion[]; state: RqlState } {
  const before = text.slice(0, cursor);
  let from = cursor;
  const guillemet = before.lastIndexOf("«");
  if (guillemet >= 0 && before.indexOf("»", guillemet) < 0) from = guillemet;
  else if ((before.match(/"/g) ?? []).length % 2 === 1) from = before.lastIndexOf('"');
  else {
    while (from > 0 && (isIdentPart(text[from - 1]) || text[from - 1] === "$")) from--;
    // a sign before digits belongs to the number or relative date (-7d), as the lexer reads it
    if (from > 0 && from < cursor && (text[from - 1] === "-" || text[from - 1] === "+") && digitOf(text[from]) >= 0) from--;
  }
  let state = scan(text.slice(0, from), fields);
  // a keyword of several words being typed (IS NOT EM…, خالی ن…, ORDER B…): its suggestions replace the whole phrase
  if (state.partialStart !== null) {
    from = state.partialStart;
    state = scan(text.slice(0, from), fields);
  }
  const typed = keyNorm(text.slice(from, cursor).replace(/^[«"]/, ""));
  const fits = (s: string) => typed.length === 0 || keyNorm(s).includes(typed);
  // keywords: English or Persian, as the text so far (or the word being typed) is written
  const kwFits = (en: string) => fits(en) || (FA_KEYWORDS[en] !== undefined && fits(FA_KEYWORDS[en]));
  const kw = (en: string) => {
    const fa = FA_KEYWORDS[en];
    return fa !== undefined && (state.persian || (typed.length > 0 && !fits(en) && fits(fa))) ? fa : en;
  };
  const items: RqlSuggestion[] = [];
  const names = namesOf(fields);
  // a label being typed in several words (تاریخ ث…): complete the whole label from where it started
  if ((state.expect === "operator" || state.expect === "direction") && !state.field && state.fieldStart !== null) {
    const typedLabel = keyNorm(text.slice(state.fieldStart, cursor));
    fields.forEach((f, i) => {
      if (filterable(f) && family(f.type) !== "none" && names.labels[i].startsWith(typedLabel))
        items.push({ label: f.label, insert: writeName(f.label), kind: "field", detail: f.key });
    });
    if (items.length > 0) return { from: state.fieldStart, to: cursor, typed: typedLabel, items, state };
  }
  switch (state.expect) {
    case "field":
    case "sort":
      fields.forEach((f, i) => {
        if (!filterable(f) || family(f.type) === "none" || (state.expect === "sort" && !sortable(f))) return;
        if (typed.length === 0 || names.labels[i].includes(typed) || names.keys[i].includes(typed))
          items.push({ label: f.label, insert: writeName(f.label), kind: "field", detail: f.key });
      });
      if (state.expect === "field" && typed.length > 0 && kwFits("NOT")) items.push({ label: kw("NOT"), insert: kw("NOT"), kind: "keyword" });
      if (state.expect === "field" && state.tokens.length === 0 && typed.length > 0 && kwFits("ORDER BY"))
        items.push({ label: kw("ORDER BY"), insert: kw("ORDER BY"), kind: "keyword" });
      break;
    case "operator":
      for (const op of OPS_BY_FAMILY[family(state.field?.type)] ?? OPS_BY_FAMILY.text) {
        const word = /^[A-Z]/.test(op) ? kw(op) : op;
        if (/^[A-Z]/.test(op) ? kwFits(op) : fits(op)) items.push({ label: word, insert: word, kind: "operator" });
      }
      break;
    case "value": {
      const f = state.field;
      const fam = family(f?.type);
      if ((fam === "choice" || fam === "multi") && f?.options)
        for (const o of f.options) if (fits(o.label) || fits(o.value)) items.push({ label: o.label, insert: quote(o.label), kind: "value", detail: o.value });
      if (fam === "bool")
        for (const [value, label] of [["true", "بله"], ["false", "خیر"]]) if (fits(value) || fits(label)) items.push({ label, insert: value, kind: "value" });
      if (fam === "date" || fam === "datetime")
        for (const [value, label] of DATE_VALUES) if (fits(value) || fits(label)) items.push({ label: value, insert: value, kind: "function", detail: label });
      if ((fam === "user" || fam === "users") && fits("currentUser")) items.push({ label: "currentUser()", insert: "currentUser()", kind: "function", detail: "خودم" });
      if (fam === "group" && fits("myGroups")) items.push({ label: "myGroups()", insert: "myGroups()", kind: "function", detail: "گروه‌های من" });
      if (fam === "unit") {
        if (fits("myUnit")) items.push({ label: "myUnit()", insert: "myUnit()", kind: "function", detail: "واحد من" });
        if (fits("myUnitTree")) items.push({ label: "myUnitTree()", insert: "myUnitTree()", kind: "function", detail: "واحد من و زیرمجموعه‌ها" });
      }
      break;
    }
    case "connector":
      for (const k of ["AND", "OR", "ORDER BY"]) if (kwFits(k)) items.push({ label: kw(k), insert: kw(k), kind: "keyword" });
      break;
    case "direction":
      for (const k of ["DESC", "ASC"]) if (kwFits(k)) items.push({ label: kw(k), insert: kw(k), kind: "keyword" });
      break;
  }
  // what is typed already in full (IS EMPTY, DESC, -7d) is no suggestion
  return { from, to: cursor, typed, items: items.filter((s) => keyNorm(s.insert) !== typed), state };
}
