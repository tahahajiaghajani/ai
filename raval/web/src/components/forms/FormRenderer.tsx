// Renders a FormSchema (owned by the forms module; process tasks and records use it as is).
// Controlled: `value` is the record data object, `onChange` gets the whole new object (calculated fields included).
// The logic half (exprScope, fieldMode, applyCalcs, validateForm) has a line-by-line twin on the server
// (Modules/Forms/Validation/FormValidator.cs): same rules, fallbacks and Persian messages — change both together.
import { createContext, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import {
  Alert, AutoComplete, Badge, Button, Card, Checkbox, Col, Collapse, Divider, Form, Image, Input, InputNumber, Radio, Rate, Row, Select,
  Slider, Space, Switch, Table, Tabs, Tag, Typography, Upload, message, theme,
} from "antd";
import { DeleteOutlined, EditOutlined, PaperClipOutlined, PlusOutlined, UploadOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { JalaliInput } from "./JalaliInput";
import { TimeInput } from "@/components/TimeInput";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { contextVars, tryEval, type ExprContext } from "@/lib/expr";
import { jalaliDate } from "@/lib/conditions";
import { parseInstant, tehranDay } from "@/lib/jalali";
import { enDigits, faNum, numberToWords } from "@/lib/persian";
import { cardBank, validCard, validLegalId, validMobile, validNationalCode, validPostalCode, validSheba } from "@/lib/validators";
import {
  ARRAY_TYPES, COMPUTED_TYPES, fieldEntries, filledBy, flattenFields, isContainer, isListField, missingValue, missingValueOf, NON_VALUE_TYPES,
  NUMERIC_TYPES, PRINCIPAL_TYPES, readsSource, takesDefaultExpr,
  type Component, type FieldComponent, type FieldStates, type FormSchema,
} from "./schema";
import { useFormContext } from "./context";

export type FormErrors = Record<string, string>;

// ============================================================================ logic (server twin: FormValidator)

/** The data with every field present: missing or null values read as "" (text-like), [] (lists) or null; and the context's
 *  variables ($me, $myUnit, $myRoles, $today: no person and Tehran's today without a context). */
export function exprScope(schema: FormSchema, data: Record<string, any>, context?: ExprContext | null): Record<string, any> {
  const scope: Record<string, any> = { ...data };
  for (const f of flattenFields(schema.components)) if (scope[f.key] === undefined || scope[f.key] === null) scope[f.key] = missingValueOf(f);
  return Object.assign(scope, contextVars(context));
}

function rowScope(grid: FieldComponent, row: unknown): Record<string, any> {
  const scope: Record<string, any> = row && typeof row === "object" && !Array.isArray(row) ? { ...(row as any) } : {};
  for (const c of grid.components ?? []) if (scope[c.key] === undefined || scope[c.key] === null) scope[c.key] = missingValueOf(c);
  return scope;
}

const blank = (s: string | undefined | null) => !s || !s.trim();
/** A calculation's result as stored: undefined and non-finite numbers become null (the server's JSON). */
const stored = (v: unknown) => (v === undefined || (typeof v === "number" && !isFinite(v)) ? null : v);
const same = (a: unknown, b: unknown) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);

/** Grid row calculations, then calc fields until values settle (at most three passes). */
export function applyCalcs(schema: FormSchema, data: Record<string, any>, context?: ExprContext | null): Record<string, any> {
  const fields = flattenFields(schema.components);
  let next = { ...data };
  for (const g of fields) {
    if (g.type !== "grid" || !(g.components ?? []).some((c) => !blank(c.calc)) || !Array.isArray(next[g.key])) continue;
    const scope = exprScope(schema, next, context);
    const rows = (next[g.key] as unknown[]).map((row) => {
      let r: Record<string, any> = row && typeof row === "object" && !Array.isArray(row) ? { ...(row as any) } : {};
      for (const c of g.components!.filter((c) => !blank(c.calc))) {
        const rs = rowScope(g, r);
        r = { ...r, [c.key]: stored(tryEval(c.calc, { ...scope, ...rs, row: rs }, null)) };
      }
      return r;
    });
    if (!same(rows, next[g.key])) next = { ...next, [g.key]: rows };
  }
  const calcs = fields.filter((f) => !blank(f.calc) && f.type !== "grid");
  if (calcs.length === 0) return next;
  for (let pass = 0; pass < 3; pass++) {
    let changed = false;
    for (const f of calcs) {
      const v = stored(tryEval(f.calc, exprScope(schema, next, context), null));
      if (!same(v, next[f.key])) {
        next = { ...next, [f.key]: v };
        changed = true;
      }
    }
    if (!changed) break;
  }
  return next;
}

/** Visibility, required and read-only of a field; `data` should be exprScope(schema, data). `filled`: a lookup fills the
 *  field (filledBy(schema)), which makes it derived, as a calculation is. */
export function fieldMode(f: FieldComponent, data: Record<string, any>, states?: FieldStates, readOnly?: boolean, parentVisible = true, filled = false): { visible: boolean; required: boolean; readOnly: boolean } {
  const s = states?.[f.key];
  const visible = !parentVisible ? false : s === "hidden" ? false : f.type === "hidden" ? false : !blank(f.visibleIf) ? !!tryEval(f.visibleIf, data, true) : true;
  const forcedEditable = s === "editable" || s === "required";
  const computed = COMPUTED_TYPES.includes(f.type) || filled;
  const ro = !!readOnly || computed || s === "readonly" || (!forcedEditable && (!blank(f.readOnlyIf) ? !!tryEval(f.readOnlyIf, data, false) : false));
  const required = !ro && visible && (s === "required" || !!f.required || (!blank(f.requiredIf) ? !!tryEval(f.requiredIf, data, false) : false));
  return { visible, required, readOnly: ro };
}

const empty = (v: unknown) => v === null || v === undefined || (typeof v === "string" && v.trim() === "") || (Array.isArray(v) && v.length === 0);
const requiredMessage = (f: FieldComponent) => `«${f.label}» لازم است.`;

/** Client-side validation; the server validates again with the same rules. `skip`: masked values left unchanged;
 *  `context`: the person's (useFormContext), as the conditions and rules read it. */
export function validateForm(schema: FormSchema, data: Record<string, any>, states?: FieldStates,
  opts?: { skip?: string[]; context?: ExprContext | null }): FormErrors {
  const errors: FormErrors = {};
  const scope = exprScope(schema, data, opts?.context);
  const filled = filledBy(schema);
  for (const { field: f, conditions } of fieldEntries(schema.components)) {
    const parentVisible = conditions.every((c) => !!tryEval(c, scope, true));
    const m = fieldMode(f, scope, states, false, parentVisible, filled.has(f.key));
    if (!m.visible || m.readOnly) continue;
    if (opts?.skip?.includes(f.key)) continue;
    const v = data[f.key];
    if (m.required && (f.type === "checkbox" ? v !== true : empty(v))) {
      errors[f.key] = requiredMessage(f);
      continue;
    }
    // an empty list still has to reach the designer's minimum (read as no items)
    if (empty(v) && !hasMinItems(f)) continue;
    const err = checkValue(f, empty(v) ? [] : v, scope);
    if (err) errors[f.key] = err;
  }
  return errors;
}

/**
 * The values a new record starts with (server: FormValidator.Defaults): a field's default expression, evaluated once for the
 * person who creates it (`context`) in the order of the form — each reads the defaults before it — when it gives a value of
 * the field's type, otherwise its fixed default. The server decides them again on create; this is the browser's preview.
 */
export function formDefaults(schema: FormSchema, context?: ExprContext | null): Record<string, any> {
  const o: Record<string, any> = {};
  for (const f of flattenFields(schema.components)) {
    if (COMPUTED_TYPES.includes(f.type)) continue;
    let computed: unknown = null;
    if (!blank(f.defaultExpr) && takesDefaultExpr(f.type)) {
      const v = defaultValue(f, tryEval(f.defaultExpr, exprScope(schema, o, context), null));
      if (!empty(v) && checkType(f, v) === null) computed = v;
    }
    if (computed !== null) o[f.key] = computed;
    else if (f.default !== undefined && f.default !== null) o[f.key] = f.default;
  }
  return o;
}

/** A default expression's value as its field takes it (server: FormValidator.DefaultValue and ValueNormalizer): a person,
 *  group or unit only from a value of its kind — currentUser() fills a person field, currentUnit() a unit field — or an id;
 *  a list of people keeps the people in it; numbers from text; a Jalali date or a time as the date field stores it. */
function defaultValue(f: FieldComponent, v: unknown): unknown {
  if (v === undefined || v === null || (typeof v === "string" && !v.trim())) return null;
  if (PRINCIPAL_TYPES.includes(f.type)) {
    const kind = f.type === "group" ? "group" : f.type === "orgUnit" ? "org_unit" : "user";
    const fits = (x: unknown) => (x !== null && typeof x === "object" ? !Array.isArray(x) && ((x as any).type ?? kind) === kind : typeof x === "string");
    const principal = (x: unknown) => {
      const id = x !== null && typeof x === "object" ? (x as any).id : x;
      return typeof id === "string" && GUID.test(id) ? { type: kind, id: id.toLowerCase(), name: x !== null && typeof x === "object" ? ((x as any).name ?? null) : null } : null;
    };
    if (f.type !== "users") return fits(v) ? principal(v) : null;
    return (Array.isArray(v) ? v : [v]).filter(fits).map(principal).filter((x) => x !== null);
  }
  if (NUMERIC_TYPES.includes(f.type) && typeof v === "string") {
    const n = Number(enDigits(v).replace(/[,٬\s]/g, "").replace("٫", "."));
    return isFinite(n) ? n : v;
  }
  if ((f.type === "date" || f.type === "datetime") && typeof v === "string") return dateDefault(f.type, v);
  return v;
}

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** A date or time text as a date or time field stores it (server: ValueNormalizer): a Jalali date or time is converted, a
 *  time is its Tehran day in a date field, a date its Tehran midnight in a time field; other text stays (and fails the type). */
function dateDefault(type: "date" | "datetime", v: string): string {
  const s = enDigits(v).trim();
  const j = jalaliDate(s);
  if (type === "date") {
    if (j) return tehranDay(j.start);
    if (isIsoDate(s)) return s;
    return isIsoDateTime(s) ? tehranDay(parseInstant(s)) : s;
  }
  if (j) return new Date(j.start).toISOString();
  const at = isIsoDate(s) || isIsoDateTime(s) ? parseInstant(s) : NaN;
  return Number.isNaN(at) ? s : new Date(at).toISOString();
}

/** A list-valued field (grid, multiselect, checkboxes, users, files, a lookup of several records) with a minimum number of
 *  rows or items: the minimum holds when the value is empty too, whether or not the field is required (server:
 *  FormValidator.HasMinItems). */
export function hasMinItems(f: FieldComponent): boolean {
  const positive = (x: unknown) => x !== undefined && x !== null && x !== "" && Number(x) > 0;
  return isListField(f) && ((f.type === "grid" && (wholeRows(f.minRows, Math.ceil) ?? 0) > 0) || positive(f.validation?.min));
}

/** String(v) of JavaScript. */
const jsString = (v: unknown): string => (v === null || v === undefined ? "" : Array.isArray(v) ? v.map(jsString).join(",") : typeof v === "object" ? "[object Object]" : String(v));

/** Number(enDigits(String(v)).replace(/[,٬]/g, "")) when finite. */
function jsNumber(v: unknown): number | null {
  if (typeof v === "number") return isFinite(v) ? v : null;
  if (v !== null && typeof v === "object") return null;
  const s = enDigits(jsString(v)).replace(/[,٬]/g, "").trim();
  if (s === "") return 0;
  const n = Number(s);
  return isFinite(n) ? n : null;
}

function isIsoDate(s: string): boolean {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(s)) return false;
  const [y, m, d] = s.split("-").map(Number);
  const dt = new Date(Date.UTC(2000, m - 1, d));
  dt.setUTCFullYear(y);
  return dt.getUTCFullYear() === y && dt.getUTCMonth() === m - 1 && dt.getUTCDate() === d;
}
/** As the server's FormValidator.IsIsoDateTime: "yyyy-mm-ddThh:mm…" that parseInstant reads (a real day and time). */
const isIsoDateTime = (s: string) => /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/.test(s) && !Number.isNaN(parseInstant(s));
/** Years a date may have: 1800–2299 (≈ Jalali 1179–1678); a mistyped Jalali date can overflow centuries away. */
const plausibleYear = (s: string) => { const y = Number(s.slice(0, 4)); return y >= 1800 && y <= 2299; };
const hasStaticOptions = (f: FieldComponent) => (f.options?.length ?? 0) > 0 && !f.optionsSource;
const inOptions = (f: FieldComponent, v: unknown) => f.options!.some((o) => o.value === jsString(v));
const CHOICE_ERROR = "گزینهٔ انتخاب‌شده معتبر نیست.";
const VALUE_ERROR = "مقدار درست نیست.";

/** Types whose value is one scalar: a list or an object is never theirs (String(["x"]) is "x"). */
const ONE_VALUE = new Set([
  "text", "textarea", "richtext", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode",
  "number", "currency", "percent", "rating", "slider", "date", "datetime", "time", "select", "radio", "checkbox", "switch",
]);

/** The message of a value that is not of the field's type. */
export function typeError(type: string): string {
  switch (type) {
    case "number": case "currency": case "percent": case "rating": case "slider": return "عدد درست نیست.";
    case "nationalCode": return "کد ملی درست نیست.";
    case "legalId": return "شناسهٔ ملی درست نیست.";
    case "sheba": return "شمارهٔ شبا درست نیست.";
    case "card": return "شمارهٔ کارت درست نیست.";
    case "mobile": return "شمارهٔ همراه درست نیست.";
    case "postalCode": return "کد پستی درست نیست.";
    case "email": return "ایمیل درست نیست.";
    case "phone": return "شمارهٔ تلفن درست نیست.";
    case "date": return "تاریخ درست نیست.";
    case "datetime": return "تاریخ و ساعت درست نیست.";
    case "time": return "ساعت درست نیست.";
    case "select": case "radio": case "multiselect": case "checkboxes": return CHOICE_ERROR;
    default: return VALUE_ERROR;
  }
}

function checkValue(f: FieldComponent, v: unknown, scope: Record<string, any>): string | null {
  return checkType(f, v) ?? (f.type === "grid" ? checkGrid(f, v as unknown[], scope) : checkRules(f, v, scope));
}

export function checkType(f: FieldComponent, v: unknown): string | null {
  const s = typeof v === "string" ? v : "";
  if (v !== null && typeof v === "object" && ONE_VALUE.has(f.type)) return typeError(f.type);
  switch (f.type) {
    case "text": case "textarea": case "richtext":
      if (typeof v === "boolean") return VALUE_ERROR;
      break;
    case "checkbox": case "switch":
      if (typeof v !== "boolean") return VALUE_ERROR;
      break;
    case "number": case "currency": case "percent": case "rating": case "slider":
      if (jsNumber(v) === null) return "عدد درست نیست.";
      break;
    case "nationalCode": if (!validNationalCode(jsString(v))) return "کد ملی درست نیست."; break;
    case "legalId": if (!validLegalId(jsString(v))) return "شناسهٔ ملی درست نیست."; break;
    case "sheba": if (!validSheba(jsString(v))) return "شمارهٔ شبا درست نیست."; break;
    case "card": if (!validCard(jsString(v))) return "شمارهٔ کارت درست نیست."; break;
    case "mobile": if (!validMobile(jsString(v))) return "شمارهٔ همراه درست نیست."; break;
    case "postalCode": if (!validPostalCode(jsString(v))) return "کد پستی درست نیست."; break;
    case "email": if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(s)) return "ایمیل درست نیست."; break;
    case "phone": if (!/^\+?\d{4,15}$/.test(enDigits(jsString(v)).replace(/ /g, "").replace(/-/g, ""))) return "شمارهٔ تلفن درست نیست."; break;
    case "date": if (!isIsoDate(s) || !plausibleYear(s)) return "تاریخ درست نیست."; break;
    case "datetime": if (!isIsoDateTime(s) || !plausibleYear(s)) return "تاریخ و ساعت درست نیست."; break;
    case "time": if (!/^([01]\d|2[0-3]):[0-5]\d(:[0-5]\d)?$/.test(s)) return "ساعت درست نیست."; break;
    case "select": case "radio":
      if (hasStaticOptions(f) && !inOptions(f, v)) return CHOICE_ERROR;
      break;
    case "multiselect": case "checkboxes":
      if (!Array.isArray(v) || v.some((x) => x !== null && typeof x === "object")) return CHOICE_ERROR;
      if (hasStaticOptions(f) && v.some((x) => !inOptions(f, x))) return CHOICE_ERROR;
      break;
    case "grid":
      if (!Array.isArray(v)) return "مقدار جدول درست نیست.";
      break;
    // a record is an object {value, label, recordId} (a value alone is read as one), several records a list of them: the
    // server reads the value so before its check (ValueNormalizer), so only a list where one record belongs fails
    case "lookup":
      if (f.multiple ? Array.isArray(v) && v.some((x) => Array.isArray(x)) : Array.isArray(v)) return VALUE_ERROR;
      break;
  }
  return null;
}

const patterns = new Map<string, RegExp | null>();
function pattern(p: string): RegExp | null {
  if (!patterns.has(p)) {
    try {
      patterns.set(p, new RegExp(p));
    } catch {
      patterns.set(p, null);
    }
  }
  return patterns.get(p)!;
}

function checkRules(f: FieldComponent, v: unknown, scope: Record<string, any>): string | null {
  const val = f.validation;
  if (!val) return null;
  const has = (x: unknown): x is number => x !== undefined && x !== null && (x as any) !== "";
  if (Array.isArray(v)) {
    if (has(val.min) && v.length < val.min) return `دست‌کم ${faNum(val.min)} مورد انتخاب کنید.`;
    if (has(val.max) && v.length > val.max) return `حداکثر ${faNum(val.max)} مورد مجاز است.`;
  } else {
    const n = jsNumber(v);
    if (has(val.min) && n !== null && n < val.min) return `حداقل ${faNum(val.min)} است.`;
    if (has(val.max) && n !== null && n > val.max) return `حداکثر ${faNum(val.max)} است.`;
    const s = typeof v === "string" ? v : "";
    if (has(val.minLength) && s.length < val.minLength) return `دست‌کم ${faNum(val.minLength)} نویسه لازم است.`;
    if (has(val.maxLength) && s.length > val.maxLength) return `حداکثر ${faNum(val.maxLength)} نویسه مجاز است.`;
    if (val.pattern && s.length > 0) {
      const re = pattern(val.pattern);
      if (re && !re.test(enDigits(s))) return val.patternMessage || "قالب مقدار درست نیست.";
    }
  }
  if (!blank(val.expr) && !tryEval(val.expr, { ...scope, value: v }, true)) return val.exprMessage || "مقدار پذیرفته نیست.";
  return null;
}

/** A row limit as whole rows, as the server reads it (J.Whole: a JSON number or a decimal string): a count is below 0.5
 *  when it is below 1, above 2.5 when it is above 2. */
function wholeRows(x: unknown, round: (n: number) => number): number | null {
  if (typeof x !== "number" && !(typeof x === "string" && /^\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?\s*$/.test(x))) return null;
  const n = Number(x);
  return Number.isNaN(n) || Math.abs(n) >= 2147483647 ? null : round(n) + 0;
}

function checkGrid(f: FieldComponent, rows: unknown[], scope: Record<string, any>): string | null {
  const minRows = wholeRows(f.minRows, Math.ceil);
  const maxRows = wholeRows(f.maxRows, Math.floor);
  if (minRows !== null && rows.length < minRows) return `دست‌کم ${faNum(minRows)} ردیف لازم است.`;
  if (maxRows !== null && rows.length > maxRows) return `حداکثر ${faNum(maxRows)} ردیف مجاز است.`;
  const cols = (f.components ?? []).filter((c) => !COMPUTED_TYPES.includes(c.type) && c.type !== "hidden");
  for (let i = 0; i < rows.length; i++) {
    const row = rows[i] && typeof rows[i] === "object" && !Array.isArray(rows[i]) ? (rows[i] as Record<string, any>) : null;
    const rs = rowScope(f, row);
    const sc = { ...scope, ...rs, row: rs };
    for (const c of cols) {
      const cv = row?.[c.key];
      const prefix = `ردیف ${faNum(i + 1)}: `;
      if (c.required && (c.type === "checkbox" ? cv !== true : empty(cv))) return prefix + requiredMessage(c);
      if (empty(cv) && !hasMinItems(c)) continue;
      const value = empty(cv) ? [] : cv;
      const err = checkType(c, value) ?? checkRules(c, value, sc);
      if (err) return prefix + err;
    }
  }
  return checkRules(f, rows, scope);
}

/** Fields whose options depend on `key` (cascades) are cleared when it changes. */
function clearDependents(schema: FormSchema, key: string, data: Record<string, any>): Record<string, any> {
  let next = data;
  for (const f of flattenFields(schema.components)) {
    if (f.optionsSource?.dependsOn?.field === key && !empty(next[f.key])) next = clearDependents(schema, f.key, { ...next, [f.key]: null });
  }
  return next;
}

/** The value a cascade compares: a lookup's value, a person's id, otherwise the text. */
export function keyValue(v: unknown): string | undefined {
  if (v === null || v === undefined || v === "") return undefined;
  if (typeof v === "object" && !Array.isArray(v)) return String((v as any).value ?? (v as any).id ?? "");
  return String(v);
}

// ============================================================================ renderer

interface Props {
  schema: FormSchema;
  value: Record<string, any>;
  onChange?: (v: Record<string, any>) => void;
  fieldStates?: FieldStates;
  readOnly?: boolean;
  errors?: FormErrors;
  /** the form: lookups load options from the server and text fields suggest earlier values */
  formId?: string;
  /** version of the rendered schema ("draft" in the designer's preview) */
  version?: number | "draft";
  /** keys whose values are masked (sensitive fields the person may not see) */
  masked?: string[];
  /** the data is a new record's: default expressions are evaluated for the person (the server decides them again on create) */
  newRecord?: boolean;
}

interface Ctx {
  schema: FormSchema;
  data: Record<string, any>;
  scope: Record<string, any>;
  set: (key: string, v: unknown) => void;
  /** several fields at once (a lookup and the fields it fills), dependents of each cleared */
  setMany: (values: Record<string, unknown>) => void;
  /** a change computed from the latest data when an answer arrives (/pick); null changes nothing */
  update: (change: (latest: Record<string, any>) => Record<string, unknown> | null) => void;
  states?: FieldStates;
  readOnly?: boolean;
  errors?: FormErrors;
  formId?: string;
  version?: number | "draft";
  masked?: string[];
}

const RenderCtx = createContext<Ctx | null>(null);
const DEFAULT_CTX: Ctx = { schema: { components: [] }, data: {}, scope: {}, set: () => {}, setMany: () => {}, update: () => {} };
/** FieldInput also works on its own (e.g. a designer's default value): then there is no form around it. */
const useCtx = () => useContext(RenderCtx) ?? DEFAULT_CTX;

export function FormRenderer({ schema, value, onChange, fieldStates, readOnly, errors, formId, version, masked, newRecord }: Props) {
  const data = value ?? {};
  // the person and the day the expressions read (fetched only when they read the person)
  const { context, ready } = useFormContext(schema);
  // the data an answer that arrives later builds on: this render's, or what a change made since
  const latest = useRef(data);
  latest.current = data;
  const commit = (next: Record<string, any>) => {
    latest.current = next;
    onChange?.(next);
  };
  const set = (key: string, v: unknown) => commit(applyCalcs(schema, clearDependents(schema, key, { ...data, [key]: v }), context));
  const setMany = (values: Record<string, unknown>) =>
    commit(applyCalcs(schema, Object.keys(values).reduce((d, k) => clearDependents(schema, k, d), { ...data, ...values }), context));
  const update = (change: (now: Record<string, any>) => Record<string, unknown> | null) => {
    const values = change(latest.current);
    if (values) commit(applyCalcs(schema, { ...latest.current, ...values }, context));
  };
  useEffect(() => {
    // defaults and calculations on first render — a new record's default expressions once the person's context is known
    if (readOnly || !ready) return;
    const withDefaults = { ...data };
    let changed = false;
    const defaults: Record<string, any> = newRecord ? formDefaults(schema, context) : {};
    if (!newRecord)
      for (const f of flattenFields(schema.components))
        if (f.default !== undefined && f.default !== null && !COMPUTED_TYPES.includes(f.type)) defaults[f.key] = f.default;
    for (const [k, v] of Object.entries(defaults)) {
      if (withDefaults[k] === undefined) {
        withDefaults[k] = v;
        changed = true;
      }
    }
    const calc = applyCalcs(schema, withDefaults, context);
    if (changed || JSON.stringify(calc) !== JSON.stringify(data)) commit(calc);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [schema, ready]);
  const scope = useMemo(() => exprScope(schema, data, context), [schema, data, context]);
  const ctx: Ctx = { schema, data, scope, set, setMany, update, states: fieldStates, readOnly, errors, formId, version, masked };
  return (
    <RenderCtx.Provider value={ctx}>
      <Form layout="vertical" component="div">
        {/* a form-level error of the server (a named check or an inquiry without a field of its own) */}
        {errors?._ && <Alert type="error" showIcon title={errors._} style={{ marginBottom: 12 }} />}
        <Nodes list={schema.components} />
      </Form>
    </RenderCtx.Provider>
  );
}

/** Keys of value fields inside a list of components (errors shown on tabs that hide them). */
const keysIn = (list: Component[]) => new Set(flattenFields(list).map((f) => f.key));

/** Whether something inside a list of components is shown (`shown` tells a field's), containers by their condition too: a
 *  section or a tab whose fields all wait for a later step or a condition is left out, title and all, as in the server's
 *  print (`RecordPdf.Fields`). `scope` should be exprScope(schema, data). */
export function showsAny(list: Component[] | undefined, scope: Record<string, any>, shown: (f: FieldComponent) => boolean): boolean {
  return (list ?? []).some((c) => {
    if (!isContainer(c)) return shown(c as FieldComponent);
    if (!blank(c.visibleIf) && !tryEval(c.visibleIf, scope, true)) return false;
    const inner = c.type === "section" ? [c.components] : c.type === "columns" ? (c.columns ?? []).map((x) => x.components) : (c.tabs ?? []).map((x) => x.components);
    return inner.some((l) => showsAny(l, scope, shown));
  });
}

function Nodes({ list }: { list: Component[] }) {
  const { schema, scope, states, readOnly, errors } = useCtx();
  const shows = (inside: Component[] | undefined) => showsAny(inside, scope, (f) =>
    f.type === "html" || (f.type !== "divider" && fieldMode(f, scope, states, readOnly, true, filledBy(schema).has(f.key)).visible));
  return (
    <Row gutter={12}>
      {list.map((c) => {
        if (isContainer(c)) {
          if (!shows([c])) return null;
          let body: ReactNode;
          if (c.type === "section") {
            const inner = <Nodes list={c.components ?? []} />;
            body = c.collapsible ? (
              <Collapse style={{ marginBottom: 12 }} defaultActiveKey={[c.key]} items={[{ key: c.key, label: c.label, children: inner }]} />
            ) : (
              <Card size="small" title={c.label} style={{ marginBottom: 12 }}>{inner}</Card>
            );
          } else if (c.type === "columns") {
            body = (
              <Row gutter={12}>
                {(c.columns ?? []).map((col, i) => (
                  <Col key={i} xs={24} md={col.width || Math.floor(24 / Math.max(1, c.columns.length))}>
                    <Nodes list={col.components ?? []} />
                  </Col>
                ))}
              </Row>
            );
          } else {
            body = (
              <Tabs
                style={{ marginBottom: 12 }}
                items={(c.tabs ?? []).filter((t) => shows(t.components)).map((t) => {
                  const hasError = !!errors && Object.keys(errors).some((k) => keysIn(t.components ?? []).has(k));
                  return { key: t.key, label: hasError ? <Badge dot>{t.label}</Badge> : t.label, children: <Nodes list={t.components ?? []} />, forceRender: true };
                })}
              />
            );
          }
          return <Col key={c.key} span={24}>{body}</Col>;
        }
        const f = c as FieldComponent;
        if (f.type === "hidden") return null;
        return (
          <Col key={f.key} xs={24} md={f.width && f.width >= 1 && f.width <= 24 ? f.width : 24}>
            <Field f={f} />
          </Col>
        );
      })}
    </Row>
  );
}

function Field({ f }: { f: FieldComponent }) {
  const { schema, scope, data, set, states, readOnly, errors, masked } = useCtx();
  if (f.type === "divider") return <Divider>{f.label}</Divider>;
  if (f.type === "html") return <Html content={f.content ?? f.label} />;
  const mode = fieldMode(f, scope, states, readOnly, true, filledBy(schema).has(f.key));
  if (!mode.visible) return null;
  const v = data[f.key];
  const err = errors?.[f.key];
  const isMasked = !!masked?.includes(f.key) && typeof v === "string" && v.startsWith("••");
  return (
    <Form.Item label={f.label} required={mode.required} help={err ?? f.help} validateStatus={err ? "error" : undefined}>
      {isMasked ? (
        <Space>
          <Input className="ltr" value={v} disabled style={{ width: 200 }} />
          {!mode.readOnly && <Button size="small" icon={<EditOutlined />} onClick={() => set(f.key, null)}>مقدار تازه</Button>}
        </Space>
      ) : (
        <FieldInput f={f} v={v} onChange={(x) => set(f.key, x)} disabled={mode.readOnly} path={f.key} />
      )}
    </Form.Item>
  );
}

const ltr = { direction: "ltr" as const, textAlign: "left" as const };

/** One input for any field type (also grid cells: `path` "grid.column", `row` the cell's row). */
export function FieldInput({ f, v, onChange, disabled, path, row }: { f: FieldComponent; v: any; onChange: (v: unknown) => void; disabled: boolean; path: string; row?: Record<string, any> }) {
  const options = useMemo(() => f.options ?? [], [f.options]);
  switch (f.type) {
    case "text":
      return <TextInput f={f} v={v} onChange={onChange} disabled={disabled} />;
    case "textarea": return <Input.TextArea rows={4} value={v ?? ""} onChange={(e) => onChange(e.target.value)} disabled={disabled} placeholder={f.placeholder} />;
    case "richtext": return <Input.TextArea rows={8} value={v ?? ""} onChange={(e) => onChange(e.target.value)} disabled={disabled} placeholder={f.placeholder} />;
    case "number": case "percent":
      return <InputNumber style={{ width: "100%" }} value={v} onChange={onChange} disabled={disabled} precision={f.decimals} suffix={f.type === "percent" ? "٪" : undefined}
        min={f.validation?.min} max={f.validation?.max} placeholder={f.placeholder} />;
    case "currency":
      return (
        <>
          <InputNumber style={{ width: "100%" }} value={v} onChange={onChange} disabled={disabled} suffix="ریال" placeholder={f.placeholder}
            formatter={(x) => (x === undefined || x === null || x === "" ? "" : String(x).replace(/\B(?=(\d{3})+(?!\d))/g, ","))}
            parser={(x) => Number(enDigits(x ?? "").replace(/[,٬]/g, "")) as any} />
          {f.showWords !== false && typeof v === "number" && v !== 0 ? <Typography.Text type="secondary" style={{ fontSize: 12 }}>{numberToWords(v)} ریال</Typography.Text> : null}
        </>
      );
    case "email":
      return <Input style={ltr} value={v ?? ""} onChange={(e) => onChange(e.target.value.trim())} disabled={disabled} placeholder={f.placeholder ?? "name@example.com"} />;
    case "mobile": case "phone": case "nationalCode": case "legalId": case "postalCode":
      return <Input style={ltr} inputMode="numeric" value={v ?? ""} onChange={(e) => onChange(enDigits(e.target.value))} disabled={disabled} placeholder={f.placeholder}
        maxLength={f.type === "nationalCode" ? 10 : f.type === "legalId" ? 11 : f.type === "postalCode" ? 10 : undefined} />;
    case "sheba": {
      const bank = validSheba(v) ? shebaBank(v) : undefined;
      return (
        <>
          <Input style={ltr} prefix="IR" value={String(v ?? "").replace(/^IR/i, "")} disabled={disabled} maxLength={24} inputMode="numeric"
            onChange={(e) => { const d = enDigits(e.target.value).replace(/\D/g, ""); onChange(d ? "IR" + d : null); }} />
          {bank && <Typography.Text type="secondary" style={{ fontSize: 12 }}>بانک {bank}</Typography.Text>}
        </>
      );
    }
    case "card":
      return (
        <>
          <Input style={ltr} value={v ?? ""} onChange={(e) => onChange(enDigits(e.target.value).replace(/\D/g, ""))} disabled={disabled} maxLength={16} inputMode="numeric" />
          {validCard(v) && cardBank(v) && <Typography.Text type="secondary" style={{ fontSize: 12 }}>بانک {cardBank(v)}</Typography.Text>}
        </>
      );
    case "date": return <JalaliInput value={v} onChange={onChange} disabled={disabled} placeholder={f.placeholder} />;
    case "datetime": return <JalaliInput value={v} onChange={onChange} disabled={disabled} withTime placeholder={f.placeholder} />;
    case "time": return <TimeInput value={v} onChange={onChange} disabled={disabled} placeholder={f.placeholder} />;
    case "select": case "radio": case "multiselect": case "checkboxes":
      if (f.optionsSource) return <RemoteChoice f={f} v={v} onChange={onChange} disabled={disabled} path={path} row={row} />;
      if (f.type === "select") return <Select value={v ?? undefined} onChange={(x) => onChange(x ?? null)} disabled={disabled} options={options} allowClear showSearch optionFilterProp="label" placeholder={f.placeholder} style={{ width: "100%" }} />;
      if (f.type === "multiselect") return <Select mode="multiple" value={v ?? []} onChange={onChange} disabled={disabled} options={options} optionFilterProp="label" placeholder={f.placeholder} style={{ width: "100%" }} />;
      if (f.type === "radio") return <Radio.Group value={v} onChange={(e) => onChange(e.target.value)} disabled={disabled} options={options} />;
      return <Checkbox.Group value={v ?? []} onChange={onChange} disabled={disabled} options={options} />;
    case "checkbox": return <Checkbox checked={v === true} onChange={(e) => onChange(e.target.checked)} disabled={disabled}>{f.placeholder}</Checkbox>;
    case "switch": return <Switch checked={!!v} onChange={onChange} disabled={disabled} />;
    case "rating": return <Rate value={v ?? 0} onChange={onChange} disabled={disabled} count={f.validation?.max && f.validation.max <= 10 ? f.validation.max : 5} />;
    case "slider": return <Slider value={v ?? f.validation?.min ?? 0} onChange={onChange} disabled={disabled} min={f.validation?.min ?? 0} max={f.validation?.max ?? 100} />;
    case "user": case "users": case "group": case "orgUnit": {
      const types = f.type === "group" ? (["group"] as const) : f.type === "orgUnit" ? (["org_unit"] as const) : (["user"] as const);
      if (disabled) {
        const list: Principal[] = Array.isArray(v) ? v : v ? [v] : [];
        return list.length ? <Space wrap>{list.map((p, i) => <Tag key={p.id ?? i}>{p.name}</Tag>)}</Space> : <Typography.Text type="secondary">—</Typography.Text>;
      }
      return <PrincipalPicker types={[...types]} multiple={f.type === "users"} value={v ?? (f.type === "users" ? [] : null)} onChange={onChange} placeholder={f.placeholder} style={{ width: "100%" }} />;
    }
    case "file": case "files": case "image":
      return <FilesInput f={f} value={v} onChange={onChange} disabled={disabled} />;
    case "signature":
      return <SignatureInput value={v} onChange={onChange} disabled={disabled} />;
    case "lookup":
      return <LookupInput f={f} v={v} onChange={onChange} disabled={disabled} path={path} row={row} />;
    case "grid":
      return <Grid f={f} v={Array.isArray(v) ? v : []} onChange={onChange} disabled={disabled} />;
    case "calc": case "autonumber":
      return <Input value={v === null || v === undefined ? "" : typeof v === "number" ? faNum(v) : typeof v === "object" ? JSON.stringify(v) : String(v)} disabled style={typeof v === "number" ? ltr : undefined} />;
    default:
      return <Input value={v ?? ""} onChange={(e) => onChange(e.target.value)} disabled={disabled} placeholder={f.placeholder} />;
  }
}

/** Short text with the person's earlier values of this field as suggestions (no model involved). */
function TextInput({ f, v, onChange, disabled }: { f: FieldComponent; v: any; onChange: (v: unknown) => void; disabled: boolean }) {
  const { formId, version } = useCtx();
  const [open, setOpen] = useState(false);
  const enabled = !!formId && version !== "draft" && !f.sensitive && !disabled && open;
  const q = typeof v === "string" ? v : "";
  const suggest = useQuery({
    queryKey: ["form-suggest", formId, f.key, q],
    queryFn: () => api.get<{ value: string }[]>(`/forms/${formId}/suggest`, { field: f.key, q, scope: "mine", limit: 6 }),
    enabled,
    staleTime: 60_000,
  });
  if (!formId || f.sensitive) return <Input value={v ?? ""} onChange={(e) => onChange(e.target.value)} disabled={disabled} placeholder={f.placeholder} />;
  return (
    <AutoComplete
      value={v ?? ""}
      onChange={(x) => onChange(x)}
      disabled={disabled}
      placeholder={f.placeholder}
      onFocus={() => setOpen(true)}
      options={(suggest.data ?? []).filter((s) => s.value !== v).map((s) => ({ value: s.value, label: s.value }))}
      style={{ width: "100%" }}
    />
  );
}

interface RemoteOption { value: string; label: string; recordId?: string }

/** Options of a field from another form's records (security-trimmed by the server), cascading on `dependsOn`. */
function useRemoteOptions(f: FieldComponent, path: string, q: string, row?: Record<string, any>) {
  const { formId, version, scope } = useCtx();
  const dep = f.optionsSource?.dependsOn?.field;
  const depends = dep ? keyValue(row?.[dep] ?? scope[dep]) : undefined;
  const query = useQuery({
    queryKey: ["form-options", formId, version, path, depends ?? "", q],
    queryFn: () => api.get<RemoteOption[]>(`/forms/${formId}/options/${path}`, { q, depends, version: version === undefined ? undefined : String(version) }),
    enabled: !!formId && !!f.optionsSource?.formKey && !!f.optionsSource?.valueField && (!dep || !!depends),
    staleTime: 60_000,
  });
  return { ...query, waiting: !!dep && !depends };
}

function RemoteChoice({ f, v, onChange, disabled, path, row }: { f: FieldComponent; v: any; onChange: (v: unknown) => void; disabled: boolean; path: string; row?: Record<string, any> }) {
  const [q, setQ] = useState("");
  const { data, isFetching, waiting } = useRemoteOptions(f, path, q, row);
  const options = (data ?? []).map((o) => ({ value: o.value, label: o.label }));
  const multiple = f.type === "multiselect" || f.type === "checkboxes";
  if (!multiple && f.type === "radio" && options.length <= 8 && !q) return <Radio.Group value={v} onChange={(e) => onChange(e.target.value)} disabled={disabled} options={options} />;
  return (
    <Select
      mode={multiple ? "multiple" : undefined}
      value={v ?? (multiple ? [] : undefined)}
      onChange={(x) => onChange(x ?? null)}
      disabled={disabled || waiting}
      placeholder={waiting ? "ابتدا فیلد وابسته را پر کنید" : f.placeholder}
      showSearch
      filterOption={false}
      onSearch={setQ}
      loading={isFetching}
      allowClear
      options={options}
      style={{ width: "100%" }}
    />
  );
}

/** What choosing a record gives the form (GET /forms/{id}/pick/{field}, server: RecordStore.Pick): the record as the person
 *  may read it — the columns expressions read, the values it fills (a value they read masked is withheld: left empty). */
export interface LookupPick {
  value: string;
  label: string;
  recordId: string;
  fields: Record<string, unknown>;
  fill: Record<string, unknown>;
  withheld: string[];
}

/** A lookup's value as the save stores it (server: LookupPick.Ref). */
export const pickRef = (p: LookupPick): Record<string, unknown> =>
  ({ value: p.value, label: p.label, recordId: p.recordId, ...(p.fields && Object.keys(p.fields).length > 0 ? { fields: p.fields } : {}) });

const lookupRef = (x: unknown): RemoteOption | null =>
  x && typeof x === "object" && !Array.isArray(x) ? (x as RemoteOption) : x !== null && x !== undefined && x !== "" ? { value: String(x), label: String(x) } : null;

/** A record of another form: value {value, label, recordId}, a lookup of several records a list of them; labels come from
 *  the server. A lookup that fills fields or whose columns expressions read (readsSource) asks /pick for the chosen record:
 *  the form shows what the save will take, which the server takes again as the person saving may read that record. */
function LookupInput({ f, v, onChange, disabled, path, row }: { f: FieldComponent; v: any; onChange: (v: unknown) => void; disabled: boolean; path: string; row?: Record<string, any> }) {
  const { schema, formId, version, scope, setMany, update } = useCtx();
  const [q, setQ] = useState("");
  const [picking, setPicking] = useState(0);
  const { data, isFetching, waiting } = useRemoteOptions(f, path, q, row);
  const multiple = !!f.multiple;
  const current = (multiple ? (Array.isArray(v) ? v : v ? [v] : []) : [v]).map(lookupRef).filter((x): x is RemoteOption => !!x);
  const options = [...current.filter((c) => !(data ?? []).some((o) => o.value === c.value)), ...(data ?? [])];
  // the form's own lookups only (not a value edited on its own, as a designer's default)
  const reads = !!formId && path === f.key && readsSource(schema, f);
  const dep = f.optionsSource?.dependsOn?.field;
  const depends = dep ? keyValue(row?.[dep] ?? scope[dep]) : undefined;
  if (disabled) {
    if (!multiple) return <Input value={current[0]?.label ?? current[0]?.value ?? ""} disabled />;
    return current.length > 0
      ? <Space wrap>{current.map((c) => <Tag key={c.value}>{c.label || c.value}</Tag>)}</Space>
      : <Typography.Text type="secondary">—</Typography.Text>;
  }
  const pick = (value: string) => {
    setPicking((n) => n + 1);
    return api.get<LookupPick>(`/forms/${formId}/pick/${f.key}`, { value, depends, version: version === undefined ? undefined : String(version) })
      .catch((e) => { message.error(errorMessage(e)); return null; })
      .finally(() => setPicking((n) => n - 1));
  };
  const chooseOne = (val: string | undefined) => {
    const o = val === undefined ? undefined : options.find((x) => x.value === val);
    const ref = o ? { value: o.value, label: o.label, recordId: o.recordId ?? null } : null;
    if (!reads) { onChange(ref); return; }
    // the fields it fills are empty until the record's answer (and stay so for a value this person reads masked)
    const targets = [...filledBy(schema)].filter(([, by]) => by === f.key).map(([t]) => [t, null]);
    setMany({ [f.key]: ref, ...Object.fromEntries(targets) });
    if (!o) return;
    void pick(o.value).then((p) => p && update((now) => (keyValue(now[f.key]) === p.value ? { [f.key]: pickRef(p), ...p.fill } : null)));
  };
  const chooseMany = (vals: string[]) => {
    const kept = new Map(current.map((c) => [c.value, c]));
    onChange(vals.map((val) => {
      const o = kept.get(val) ?? options.find((x) => x.value === val);
      return kept.has(val) ? o : { value: val, label: o?.label ?? val, recordId: o?.recordId ?? null };
    }));
    const added = vals.filter((val) => !kept.has(val));
    if (!reads || added.length === 0) return;
    void Promise.all(added.map(pick)).then((picks) => {
      const got = new Map(picks.filter((p): p is LookupPick => !!p).map((p) => [p.value, p]));
      update((now) => {
        const items = now[f.key];
        if (!Array.isArray(items) || !items.some((x) => got.has(keyValue(x) ?? ""))) return null;
        return { [f.key]: items.map((x) => { const p = got.get(keyValue(x) ?? ""); return p ? pickRef(p) : x; }) };
      });
    });
  };
  return (
    <Select
      mode={multiple ? "multiple" : undefined}
      showSearch
      filterOption={false}
      onSearch={setQ}
      loading={isFetching || picking > 0}
      allowClear
      disabled={waiting}
      placeholder={waiting ? "ابتدا فیلد وابسته را پر کنید" : f.placeholder ?? "جستجو…"}
      value={multiple ? current.map((c) => c.value) : current[0]?.value}
      options={options.map((o) => ({ value: o.value, label: o.label }))}
      onChange={(val: string | string[] | undefined) => (multiple ? chooseMany(Array.isArray(val) ? val : []) : chooseOne(typeof val === "string" ? val : undefined))}
      style={{ width: "100%" }}
    />
  );
}

interface FileRef { id: string; name: string; size?: number; contentType?: string }

function FilesInput({ f, value, onChange, disabled }: { f: FieldComponent; value: any; onChange: (v: unknown) => void; disabled: boolean }) {
  const multiple = f.type === "files";
  const image = f.type === "image";
  const list: FileRef[] = Array.isArray(value) ? value : value ? [value] : [];
  const accept = f.accept ?? (image ? "image/*" : undefined);
  return (
    <Upload
      accept={accept}
      multiple={multiple}
      disabled={disabled}
      listType={image ? "picture-card" : "text"}
      fileList={list.map((x) => ({ uid: x.id, name: x.name, status: "done" as const, url: api.fileUrl(x.id), thumbUrl: image ? api.fileUrl(x.id) : undefined }))}
      beforeUpload={(file) => {
        if (f.maxSizeMb && file.size > f.maxSizeMb * 1024 * 1024) {
          message.error(`حجم «${file.name}» بیش از ${faNum(f.maxSizeMb)} مگابایت است.`);
          return Upload.LIST_IGNORE;
        }
        return true;
      }}
      customRequest={async ({ file, onSuccess, onError }) => {
        try {
          const [up] = await api.upload([file as File]);
          const item: FileRef = { id: up.id, name: up.name, size: up.size, contentType: up.contentType };
          onChange(multiple ? [...list, item] : item);
          onSuccess?.(up);
        } catch (e: any) {
          message.error(errorMessage(e));
          onError?.(e);
        }
      }}
      onRemove={(file) => {
        const rest = list.filter((x) => x.id !== file.uid);
        onChange(multiple ? rest : null);
      }}
    >
      {!disabled && (multiple || list.length === 0) && (image
        ? <div><PlusOutlined /><div style={{ marginTop: 4 }}>تصویر</div></div>
        : <Button icon={<UploadOutlined />}>انتخاب فایل</Button>)}
    </Upload>
  );
}

/** Handwritten signature on a canvas, stored as a PNG upload (or an uploaded image). */
/** The ink a signature is drawn in: part of the signature's picture, whatever the screen's theme. */
const SIGNATURE_INK = "#1a2b4c";

function SignatureInput({ value, onChange, disabled }: { value: any; onChange: (v: unknown) => void; disabled: boolean }) {
  const { token } = theme.useToken();
  const canvas = useRef<HTMLCanvasElement>(null);
  const drawing = useRef(false);
  const [dirty, setDirty] = useState(false);
  const [saving, setSaving] = useState(false);
  const current = value && typeof value === "object" ? (value as FileRef) : null;
  if (current || disabled)
    return current ? (
      <Space orientation="vertical">
        <Image src={api.fileUrl(current.id)} alt="امضا" width={240} style={{ background: token.colorBgContainer, border: `1px solid ${token.colorBorderSecondary}` }} />
        {!disabled && <Button size="small" onClick={() => onChange(null)}>امضای دوباره</Button>}
      </Space>
    ) : <Typography.Text type="secondary">—</Typography.Text>;
  const point = (e: React.PointerEvent<HTMLCanvasElement>) => {
    const r = e.currentTarget.getBoundingClientRect();
    return { x: ((e.clientX - r.left) * e.currentTarget.width) / r.width, y: ((e.clientY - r.top) * e.currentTarget.height) / r.height };
  };
  const save = async () => {
    const c = canvas.current;
    if (!c) return;
    setSaving(true);
    try {
      const blob = await new Promise<Blob | null>((resolve) => c.toBlob(resolve, "image/png"));
      if (!blob) return;
      const [up] = await api.upload([new File([blob], "signature.png", { type: "image/png" })]);
      onChange({ id: up.id, name: up.name, size: up.size, contentType: up.contentType });
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <Space orientation="vertical" style={{ width: "100%" }}>
      <canvas
        ref={canvas}
        width={480}
        height={160}
        style={{ width: "100%", maxWidth: 480, height: 160, background: token.colorBgContainer, border: `1px dashed ${token.colorBorder}`, borderRadius: token.borderRadiusSM, touchAction: "none", cursor: "crosshair" }}
        onPointerDown={(e) => {
          drawing.current = true;
          e.currentTarget.setPointerCapture(e.pointerId);
          const ctx = e.currentTarget.getContext("2d")!;
          const p = point(e);
          ctx.lineWidth = 2.2;
          ctx.lineCap = "round";
          ctx.strokeStyle = SIGNATURE_INK;
          ctx.beginPath();
          ctx.moveTo(p.x, p.y);
        }}
        onPointerMove={(e) => {
          if (!drawing.current) return;
          const ctx = e.currentTarget.getContext("2d")!;
          const p = point(e);
          ctx.lineTo(p.x, p.y);
          ctx.stroke();
          setDirty(true);
        }}
        onPointerUp={() => { drawing.current = false; }}
      />
      <Space>
        <Button size="small" onClick={() => { const c = canvas.current; c?.getContext("2d")?.clearRect(0, 0, c.width, c.height); setDirty(false); }}>پاک کردن</Button>
        <Button size="small" type="primary" disabled={!dirty} loading={saving} onClick={save}>ثبت امضا</Button>
        <Upload accept="image/*" showUploadList={false} customRequest={async ({ file }) => {
          try {
            const [up] = await api.upload([file as File]);
            onChange({ id: up.id, name: up.name, size: up.size, contentType: up.contentType });
          } catch (e) {
            message.error(errorMessage(e));
          }
        }}>
          <Button size="small" icon={<PaperClipOutlined />}>تصویر امضا</Button>
        </Upload>
      </Space>
    </Space>
  );
}

function Grid({ f, v, onChange, disabled }: { f: FieldComponent; v: any[]; onChange: (v: unknown) => void; disabled: boolean }) {
  const cols = (f.components ?? []).filter((c) => !NON_VALUE_TYPES.includes(c.type) && c.type !== "hidden");
  const setCell = (i: number, key: string, x: unknown) => onChange(v.map((r, j) => (j === i ? { ...(r ?? {}), [key]: x } : r)));
  const totals = f.totals ?? [];
  return (
    <>
      <Table
        size="small"
        pagination={false}
        rowKey="__row"
        dataSource={v.map((r, i) => ({ ...(r ?? {}), __row: i }))}
        scroll={{ x: true }}
        locale={{ emptyText: "ردیفی نیست" }}
        columns={[
          { title: "#", key: "_n", width: 40, render: (_: any, __: any, i: number) => faNum(i + 1) },
          ...cols.map((c) => ({
            title: c.label + (c.required ? " *" : ""),
            key: c.key,
            render: (_: any, row: any, i: number) => (
              <div style={{ minWidth: c.type === "textarea" ? 220 : 140 }}>
                <FieldInput f={c} v={row?.[c.key]} row={row ?? {}} path={`${f.key}.${c.key}`} onChange={(x) => setCell(i, c.key, x)}
                  disabled={disabled || COMPUTED_TYPES.includes(c.type)} />
              </div>
            ),
          })),
          ...(disabled ? [] : [{
            title: "", key: "_x", width: 40,
            render: (_: any, __: any, i: number) => <Button type="text" danger icon={<DeleteOutlined />} onClick={() => onChange(v.filter((_, j) => j !== i))} />,
          }]),
        ]}
        summary={() => totals.length > 0 && v.length > 0 ? (
          <Table.Summary.Row>
            <Table.Summary.Cell index={0}>جمع</Table.Summary.Cell>
            {cols.map((c, i) => (
              <Table.Summary.Cell key={c.key} index={i + 1}>
                {totals.includes(c.key) ? <b>{faNum(v.reduce((s, r) => s + (Number(enDigits(String(r?.[c.key] ?? "")).replace(/[,٬]/g, "")) || 0), 0))}</b> : null}
              </Table.Summary.Cell>
            ))}
          </Table.Summary.Row>
        ) : null}
      />
      {!disabled && (!f.maxRows || v.length < f.maxRows) && (
        <Button size="small" icon={<PlusOutlined />} style={{ marginTop: 8 }} onClick={() => onChange([...v, {}])}>افزودن ردیف</Button>
      )}
    </>
  );
}

// ---- static content

// The same lists as the server's StaticHtml (Modules/Forms/Model/StaticHtml.cs), which cleans the content when a schema is
// saved and published; the browser cleans it again before showing it.
const ALLOWED_TAGS = new Set(["B", "STRONG", "I", "EM", "U", "BR", "P", "UL", "OL", "LI", "H1", "H2", "H3", "H4", "SPAN", "DIV", "A", "SMALL", "BLOCKQUOTE", "HR", "TABLE", "THEAD", "TBODY", "TR", "TD", "TH"]);
/** Dropped with everything in them; any other tag that is not allowed is unwrapped (its cleaned content takes its place). */
const DROPPED_TAGS = new Set(["SCRIPT", "STYLE", "IFRAME", "FRAME", "FRAMESET", "OBJECT", "EMBED", "APPLET", "TEMPLATE", "SVG", "MATH",
  "NOSCRIPT", "NOEMBED", "NOFRAMES", "TEXTAREA", "TITLE", "XMP", "PLAINTEXT"]);
const SAFE_HREF = /^(https?:|mailto:|\/)/i;

/**
 * Keeps a small set of formatting tags and safe links; scripts, styles, events and every other attribute are dropped.
 * The result is built afresh from the parsed content (never by editing it in place), so a tag that is not allowed is
 * unwrapped with its content cleaned however deeply it is nested.
 */
export function sanitizeHtml(html: string): string {
  if (typeof DOMParser === "undefined") return html.replace(/[<>&]/g, (c) => ({ "<": "&lt;", ">": "&gt;", "&": "&amp;" })[c]!);
  // an inert document: nothing in it runs or loads
  const source = new DOMParser().parseFromString(html, "text/html");
  const out = document.implementation.createHTMLDocument("");
  const root = out.createElement("div");
  const copy = (from: Node, to: Node, depth: number) => {
    for (const child of Array.from(from.childNodes)) {
      if (child.nodeType === Node.TEXT_NODE) { to.appendChild(out.createTextNode(child.nodeValue ?? "")); continue; }
      if (child.nodeType !== Node.ELEMENT_NODE) continue; // comments, processing instructions
      const tag = (child as Element).tagName.toUpperCase();
      if (DROPPED_TAGS.has(tag) || depth > 200) continue;
      if (!ALLOWED_TAGS.has(tag)) { copy(child, to, depth + 1); continue; }
      const el = out.createElement(tag.toLowerCase());
      if (tag === "A") {
        const href = (child as Element).getAttribute("href")?.trim();
        if (href && SAFE_HREF.test(href)) el.setAttribute("href", href);
        el.setAttribute("target", "_blank");
        el.setAttribute("rel", "noopener noreferrer");
      }
      to.appendChild(el);
      copy(child, el, depth + 1);
    }
  };
  copy(source.body, root, 0);
  return root.innerHTML;
}

function Html({ content }: { content: string }) {
  const html = useMemo(() => sanitizeHtml(content ?? ""), [content]);
  return <div className="form-html" style={{ marginBottom: 12, lineHeight: 1.9 }} dangerouslySetInnerHTML={{ __html: html }} />;
}

/** Bank of a Sheba number (the three digits after the check digits). */
const SHEBA_BANKS: Record<string, string> = {
  "010": "مرکزی", "011": "صنعت و معدن", "012": "ملت", "013": "رفاه", "014": "مسکن", "015": "سپه", "016": "کشاورزی", "017": "ملی",
  "018": "تجارت", "019": "صادرات", "020": "توسعه صادرات", "021": "پست بانک", "022": "توسعه تعاون", "053": "کارآفرین", "054": "پارسیان",
  "055": "اقتصاد نوین", "056": "سامان", "057": "پاسارگاد", "058": "سرمایه", "059": "سینا", "060": "مهر ایران", "061": "شهر", "062": "آینده",
  "064": "گردشگری", "066": "دی", "069": "ایران زمین", "070": "رسالت", "078": "خاورمیانه",
};
export const shebaBank = (v: unknown): string | undefined => SHEBA_BANKS[enDigits(String(v ?? "")).toUpperCase().replace(/^IR/, "").slice(2, 5)];
