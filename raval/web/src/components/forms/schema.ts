// The form schema shared by the form designer, the renderer, process tasks, reports and the server
// (server: Modules/Forms/Model/FormSchema.cs, contract Core/Forms/FormContracts.cs). Owned by the forms module;
// other modules only read it.
import type { Condition } from "@/lib/conditions";
import type { Principal } from "@/components/PrincipalPicker";

export type FieldType =
  | "text" | "textarea" | "richtext" | "number" | "currency" | "percent" | "email" | "mobile" | "phone"
  | "nationalCode" | "legalId" | "sheba" | "card" | "postalCode"
  | "date" | "datetime" | "time"
  | "select" | "multiselect" | "radio" | "checkbox" | "checkboxes" | "switch" | "rating" | "slider"
  | "user" | "users" | "group" | "orgUnit"
  | "file" | "files" | "image" | "signature"
  | "lookup" | "grid" | "calc" | "html" | "divider" | "hidden" | "autonumber";

export type ContainerType = "section" | "columns" | "tabs";

export interface Option { value: string; label: string }

export interface OptionsSource {
  /** records of another form (cascading lookups) */
  type: "form";
  formKey: string;
  valueField: string;
  labelField: string;
  filter?: Condition;
  /** field of this form whose value filters the lookup (cascade), e.g. province → city */
  dependsOn?: { field: string; targetField: string };
}

export interface Validation {
  /** numbers: smallest/largest value; lists (multiselect, checkboxes, users, files, grid): fewest/most items */
  min?: number;
  max?: number;
  minLength?: number;
  maxLength?: number;
  pattern?: string;
  patternMessage?: string;
  /** expression over the form values, `value` is this field's value; falsy = invalid */
  expr?: string;
  exprMessage?: string;
}

export interface FieldComponent {
  type: FieldType;
  key: string;
  label: string;
  placeholder?: string;
  help?: string;
  required?: boolean;
  default?: unknown;
  /** an expression evaluated once, for the person who creates the record (currentUser(), currentUnit(), today() …): its
   *  value when it fits the field, otherwise `default`. The server decides it on create; the browser previews it. */
  defaultExpr?: string;
  validation?: Validation;
  /** expressions over the form values (helpers of lib/expr.ts) */
  visibleIf?: string;
  requiredIf?: string;
  readOnlyIf?: string;
  calc?: string;
  options?: Option[];
  optionsSource?: OptionsSource;
  /** lookup: several records — its value is a list of {value, label, recordId} */
  multiple?: boolean;
  /** lookup of one record: fields of this form the chosen record fills (target key → column of the source form), taken
   *  by the server as the person saving reads that record; the targets are read-only */
  fill?: Record<string, string>;
  /** grid: its columns */
  components?: FieldComponent[];
  minRows?: number;
  maxRows?: number;
  /** grid: keys of numeric columns summed in a total row */
  totals?: string[];
  /** currency: show the amount in Persian words */
  showWords?: boolean;
  /** number of decimals for number/percent */
  decimals?: number;
  /** sensitive fields are masked for people without "sensitive" permission and never sent to AI */
  sensitive?: boolean;
  mask?: "last4" | "all";
  access?: { hiddenFor?: Principal[]; readOnlyFor?: Principal[] };
  /** a unique value among the form's records */
  unique?: boolean;
  /** unique: the combination with these fields' values is unique (an empty one is a value of it too) */
  uniqueWith?: string[];
  /** unique: only among the records this condition holds for, and only when it holds for this one */
  uniqueWhere?: Condition;
  /** unique: the message of a repeated value (a default one names the fields) */
  uniqueMessage?: string;
  /** create a database index for fast filtering and reports */
  indexed?: boolean;
  /** user/users: the people in it are responsible for the record («مسئول») and watch it */
  responsible?: boolean;
  /** html: static content (sanitised on render) */
  content?: string;
  /** grid span out of 24 inside columns */
  width?: number;
  /** file types accepted (".pdf,.jpg") */
  accept?: string;
  maxSizeMb?: number;
}

export interface SectionComponent { type: "section"; key: string; label?: string; collapsible?: boolean; visibleIf?: string; components: Component[] }
export interface ColumnsComponent { type: "columns"; key: string; visibleIf?: string; columns: { width: number; components: Component[] }[] }
export interface TabsComponent { type: "tabs"; key: string; visibleIf?: string; tabs: { key: string; label: string; components: Component[] }[] }

export type Component = FieldComponent | SectionComponent | ColumnsComponent | TabsComponent;

export interface FormSettings {
  /** record numbers: prefix + Jalali year (yearly reset) + zero-padded sequence, e.g. «LN-1405-00012» */
  numbering?: { enabled?: boolean; prefix?: string; yearly?: boolean; digits?: number };
  /** "{{fullName}} — {{amount}}" ({{$number}} = the record number) */
  titleTemplate?: string;
  submitLabel?: string;
  allowDraft?: boolean;
  /** SharePoint's item-level permissions of a list */
  itemLevel?: { read?: "all" | "own"; edit?: "all" | "own" | "none" };
  /** named checks over other records, run by the server when a record is saved or checked */
  checks?: RecordCheck[];
  /** external inquiries (Shahkar, civil registry … through the bank's ESB) made when people save or check a record */
  inquiries?: Inquiry[];
  /** records of older versions (server: FormSettingsDef): a draft moves to the current version when it is saved (drafts,
   *  default on), a full edit saves a record under the current version (edits; default on for lists, off for forms) */
  upgrade?: { drafts?: boolean; edits?: boolean };
}

/**
 * A named check (server: RecordCheckDef): the number of live records (not drafts) of `form` (this form when empty, the record
 * itself left out) that match `where` (RQL over that form's fields) and whose `match` fields hold this record's values must
 * stay within min..max (at most 0 when neither is given: «no open request for this customer»), or saving is refused with
 * `message` beside `field` (above the form without one).
 */
export interface RecordCheck {
  key: string;
  label?: string;
  form?: string;
  where?: string;
  /** field: of the counted records (or a system field such as $status); value: a field of this form */
  match?: { field: string; value: string }[];
  min?: number;
  max?: number;
  message: string;
  field?: string;
}

/**
 * An external inquiry (server: InquiryDef): `method` to `path` under the base URL of the connection `connection` (a connection
 * of the process module), with `body` (JSON) for a POST; {{field}} sends a field's value, {{secret.name}} a secret of the
 * connection. The answer must satisfy `okIf` (an expression over `response` {status, headers, body} and the fields), or saving
 * is refused with `message`; a service that fails or does not answer within `timeoutSeconds` refuses it too unless
 * `onError` is "allow". Every call is audited.
 */
export interface Inquiry {
  key: string;
  label?: string;
  connection: string;
  method?: "GET" | "POST";
  path?: string;
  body?: string;
  okIf: string;
  message: string;
  field?: string;
  timeoutSeconds?: number;
  onError?: "block" | "allow";
}

/** A form's workflow (server: Modules/Forms/Model/Workflow.cs, docs/spec/WORK.md §G): the options of a select/radio field are
 * its statuses; afterwards the field changes only along a transition (modules/forms/workflow). */
export type WorkflowCategory = "todo" | "doing" | "done";
export interface WorkflowStatusDef { value: string; category?: WorkflowCategory; color?: string }
export interface WorkflowTransitionDef {
  id: string;
  label: string;
  /** statuses it is taken from; ["*"] = any status */
  from: string[];
  to: string;
  /** who may take it (none: anyone who may edit the record) — with whoFields, either suffices */
  who?: Principal[];
  /** user/users/group/orgUnit fields of the record, "$owner", "$createdBy" */
  whoFields?: string[];
  condition?: Condition | null;
  /** RQL text, evaluated with condition on the record as stored */
  conditionText?: string | null;
  /** fields that must be filled (validators) */
  require?: string[];
  /** fields its screen shows when it is taken, to fill or change with it (the required ones left empty are asked too) */
  screen?: string[];
  /** automation actions after it (modules/automation RuleAction) */
  actions?: Record<string, unknown>[];
}
export interface WorkflowDef { field: string; initial?: string; statuses?: WorkflowStatusDef[]; transitions?: WorkflowTransitionDef[] }

export interface FormSchema {
  components: Component[];
  settings?: FormSettings;
  workflow?: WorkflowDef | null;
}

/** Per process step: a field's state overrides the schema (hidden / readonly / editable / required). */
export type FieldState = "hidden" | "readonly" | "editable" | "required";
export type FieldStates = Record<string, FieldState>;

export const CONTAINER_TYPES: ContainerType[] = ["section", "columns", "tabs"];
export const isContainer = (c: Component): c is SectionComponent | ColumnsComponent | TabsComponent => (CONTAINER_TYPES as string[]).includes(c.type);
export const NON_VALUE_TYPES: FieldType[] = ["html", "divider"];

/** Every field (not containers) in document order, grids included as one field. */
export function flattenFields(components: Component[]): FieldComponent[] {
  return fieldEntries(components).map((e) => e.field);
}

/** A field with the visibility conditions of the containers around it (server: FieldEntry). */
export interface FieldEntry { field: FieldComponent; conditions: string[] }

export function fieldEntries(components: Component[]): FieldEntry[] {
  const out: FieldEntry[] = [];
  const walk = (list: Component[] | undefined, conditions: string[]) => {
    for (const c of list ?? []) {
      if (isContainer(c)) {
        const inner = c.visibleIf && c.visibleIf.trim() ? [...conditions, c.visibleIf] : conditions;
        if (c.type === "section") walk(c.components, inner);
        else if (c.type === "columns") c.columns?.forEach((col) => walk(col.components, inner));
        else c.tabs?.forEach((t) => walk(t.components, inner));
      } else if (!NON_VALUE_TYPES.includes((c as FieldComponent).type) && (c as FieldComponent).key) out.push({ field: c as FieldComponent, conditions });
    }
  };
  walk(components, []);
  return out;
}

export const fieldByKey = (schema: FormSchema, key: string): FieldComponent | undefined => flattenFields(schema.components).find((f) => f.key === key);

// ---- families of types (server: FieldTypes)
export const NUMERIC_TYPES: FieldType[] = ["number", "currency", "percent", "rating", "slider"];
export const CHOICE_TYPES: FieldType[] = ["select", "radio", "multiselect", "checkboxes"];
export const ARRAY_TYPES: FieldType[] = ["multiselect", "checkboxes", "users", "files", "grid"];
export const PRINCIPAL_TYPES: FieldType[] = ["user", "users", "group", "orgUnit"];
export const FILE_TYPES: FieldType[] = ["file", "files", "image", "signature"];
export const COMPUTED_TYPES: FieldType[] = ["calc", "autonumber"];
/** missing text-like values read as "" in expressions, the same on the server */
export const TEXT_LIKE_TYPES: FieldType[] = [
  "text", "textarea", "richtext", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode",
  "date", "datetime", "time", "select", "radio", "autonumber",
];
/** one scalar value: can be unique, indexed, sorted and suggested */
export const SCALAR_TYPES: FieldType[] = [
  "text", "textarea", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode",
  "number", "currency", "percent", "rating", "slider", "date", "datetime", "time", "select", "radio", "checkbox", "switch",
  "calc", "hidden", "autonumber", "lookup", "user", "group", "orgUnit",
];

/** Types a default expression fills (server: FormValidator.TakesDefaultExpr): not computed, file, grid or lookup fields. */
export const takesDefaultExpr = (type: FieldType) => !COMPUTED_TYPES.includes(type) && !FILE_TYPES.includes(type) && type !== "grid" && type !== "lookup";

/** Value of a missing field in expressions (server: FormValidator.MissingValue). */
export function missingValue(type: FieldType): unknown {
  if (TEXT_LIKE_TYPES.includes(type)) return "";
  if (ARRAY_TYPES.includes(type)) return [];
  return null;
}

/** A field whose value is a list: the list types and a lookup of several records (server: FieldDef.IsList). */
export const isListField = (f: FieldComponent): boolean => ARRAY_TYPES.includes(f.type) || (f.type === "lookup" && !!f.multiple);

/** missingValue of a field: a lookup of several records is a list (server: FormValidator.MissingValue(FieldDef)). */
export const missingValueOf = (f: FieldComponent): unknown => (f.type === "lookup" && f.multiple ? [] : missingValue(f.type));

/** Types a lookup may fill: a value of its own, not computed, not files, grids or lookups (server: FieldTypes.Fillable). */
export function fillable(type: string): boolean {
  return type in FIELD_TYPE_LABELS && !COMPUTED_TYPES.includes(type as FieldType) && !NON_VALUE_TYPES.includes(type as FieldType)
    && !FILE_TYPES.includes(type as FieldType) && type !== "grid" && type !== "lookup";
}

/** Whether a source column's value fits a target field (server: FieldTypes.FillsInto): the same type, a number into a
 *  number, anything but files and grids into text (as its text). */
export function fillsInto(source: FieldType, target: FieldType): boolean {
  if (FILE_TYPES.includes(source) || source === "grid" || NON_VALUE_TYPES.includes(source)) return false;
  return source === target || (NUMERIC_TYPES.includes(source) && NUMERIC_TYPES.includes(target)) || target === "text" || target === "textarea";
}

const filledCache = new WeakMap<object, Map<string, string>>();

/** The fields lookups fill: target key → lookup key, the first lookup naming a target (server: ParsedSchema.Parse sets
 *  FieldDef.FilledBy). Such a field is read-only, as a calculation is. */
export function filledBy(schema: FormSchema): Map<string, string> {
  const hit = filledCache.get(schema);
  if (hit) return hit;
  const fields = flattenFields(schema.components ?? []);
  const byKey = new Map(fields.map((f) => [f.key, f]));
  const out = new Map<string, string>();
  for (const lookup of fields) {
    if (lookup.type !== "lookup" || lookup.multiple || !lookup.fill) continue;
    for (const target of Object.keys(lookup.fill)) {
      const t = byKey.get(target);
      if (t && t !== lookup && !out.has(target) && fillable(t.type)) out.set(target, lookup.key);
    }
  }
  filledCache.set(schema, out);
  return out;
}

/** lookupValue(field, 'column') with a literal column (server: ParsedSchema.LookupValueRe). */
const LOOKUP_VALUE_RE = /\blookupValue\s*\(\s*([A-Za-z_$][\w$]*)\s*,\s*(?:'([^'\\]*)'|"([^"\\]*)")\s*\)/g;
/** Whether every lookupValue call of an expression names its field and column as written text (the server takes the
 *  columns with the lookup's value, so it reads them from the text: server FormLinter.Expression). */
export const lookupValueLiteral = (src: string): boolean =>
  (src.match(/\blookupValue\s*\(/g)?.length ?? 0) <= [...src.matchAll(LOOKUP_VALUE_RE)].length;

/** The properties of a component that hold expressions (server: ParsedSchema.IsExpressionKey). */
const isExpressionKey = (k: string) => k === "calc" || k === "expr" || k === "default" || k.endsWith("If") || k.endsWith("Expr");

/** Every lookupValue(field, 'column') of these components' expressions: field → columns (server: ParsedSchema.LookupValueCalls). */
export function lookupValueCalls(components: unknown): Map<string, Set<string>> {
  const out = new Map<string, Set<string>>();
  const walk = (n: unknown, depth: number) => {
    if (depth > 40 || !n || typeof n !== "object") return;
    if (Array.isArray(n)) { n.forEach((x) => walk(x, depth + 1)); return; }
    for (const [k, v] of Object.entries(n)) {
      if (isExpressionKey(k) && typeof v === "string") {
        for (const m of v.matchAll(LOOKUP_VALUE_RE)) {
          const column = m[2] ?? m[3] ?? "";
          if (!column) continue;
          if (!out.has(m[1])) out.set(m[1], new Set());
          out.get(m[1])!.add(column);
        }
      } else walk(v, depth + 1);
    }
  };
  walk(components, 0);
  return out;
}

const callsCache = new WeakMap<object, Map<string, Set<string>>>();

/** Whether choosing a record in this lookup reads that record (server: ParsedSchema.ReadsSource): it fills fields, or
 *  expressions read its columns with lookupValue. The browser then asks /pick for what the save will take. */
export function readsSource(schema: FormSchema, f: FieldComponent): boolean {
  if (f.type !== "lookup" || !f.optionsSource?.formKey) return false;
  if (!f.multiple && f.fill && Object.keys(f.fill).length > 0) return true;
  let calls = callsCache.get(schema);
  if (!calls) callsCache.set(schema, (calls = lookupValueCalls(schema.components)));
  return calls.has(f.key);
}

/** Field keys: camelCase Latin letters and digits (expression variables and JSON keys). */
export const KEY_PATTERN = /^[a-z][A-Za-z0-9]{0,59}$/;

/** Names a field key may not use (expression helpers and variables, JavaScript words) — same list as the server. */
export const RESERVED_KEYS = new Set([
  "sum", "avg", "min", "max", "count", "sumOf", "avgOf", "minOf", "maxOf", "round", "abs", "toNumber", "toText", "len", "upper", "lower", "trim", "contains", "startsWith",
  "isEmpty", "coalesce", "iif", "today", "now", "addDays", "diffDays", "jalali", "faDigits", "enDigits", "validNationalCode",
  "validLegalId", "validSheba", "validCard", "validMobile", "validPostalCode", "lookupValue", "value", "row", "data", "undefined", "null", "true",
  "false", "this", "new", "var", "let", "const", "function", "return", "if", "else", "for", "while", "do", "switch", "case", "break",
  "continue", "default", "delete", "typeof", "instanceof", "in", "of", "void", "with", "yield", "await", "async", "class", "extends",
  "super", "import", "export", "try", "catch", "finally", "throw", "debugger", "enum", "static", "implements", "interface", "package",
  "private", "protected", "public", "arguments", "eval", "constructor", "prototype",
]);

/** Columns every record has besides its data (filters, views, row filters of permissions). */
export const SYSTEM_FIELDS: { key: string; label: string; type: string }[] = [
  { key: "$number", label: "شماره", type: "text" },
  { key: "$title", label: "عنوان", type: "text" },
  { key: "$status", label: "وضعیت", type: "select" },
  { key: "$createdAt", label: "تاریخ ثبت", type: "datetime" },
  { key: "$updatedAt", label: "آخرین تغییر", type: "datetime" },
  { key: "$createdBy", label: "ثبت‌کننده", type: "user" },
  { key: "$owner", label: "مالک", type: "user" },
  { key: "$orgUnit", label: "واحد ثبت‌کننده", type: "orgUnit" },
  { key: "$updatedBy", label: "آخرین ویرایشگر", type: "user" },
  { key: "$resolvedAt", label: "تاریخ انجام", type: "datetime" },
];

export const STATUS_LABELS: Record<string, string> = { draft: "پیش‌نویس", submitted: "ثبت‌شده", archived: "بایگانی" };

export const FIELD_TYPE_LABELS: Record<FieldType, string> = {
  text: "متن کوتاه", textarea: "متن بلند", richtext: "متن قالب‌دار", number: "عدد", currency: "مبلغ (ریال)", percent: "درصد",
  email: "ایمیل", mobile: "تلفن همراه", phone: "تلفن", nationalCode: "کد ملی", legalId: "شناسهٔ ملی", sheba: "شبا", card: "شمارهٔ کارت",
  postalCode: "کد پستی", date: "تاریخ", datetime: "تاریخ و ساعت", time: "ساعت", select: "فهرست کشویی", multiselect: "چندانتخابی",
  radio: "گزینه‌ای", checkbox: "تیک", checkboxes: "چند تیک", switch: "روشن/خاموش", rating: "امتیاز", slider: "اسلایدر",
  user: "کاربر", users: "چند کاربر", group: "گروه", orgUnit: "واحد سازمانی", file: "فایل", files: "چند فایل", image: "تصویر",
  signature: "امضا", lookup: "ارجاع به فرم دیگر", grid: "جدول تکرارشونده", calc: "محاسباتی", html: "متن ثابت", divider: "جداکننده",
  hidden: "پنهان", autonumber: "شمارهٔ خودکار",
};

export const CONTAINER_LABELS: Record<ContainerType, string> = { section: "بخش", columns: "ستون‌بندی", tabs: "زبانه‌ها" };
