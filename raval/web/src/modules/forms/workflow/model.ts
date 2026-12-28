// A form's workflow (pure; server: Modules/Forms/Model/Workflow.cs, Services/RecordWorkflow.cs, Validation/WorkflowLinter.cs;
// docs/spec/WORK.md §G): the options of a select/radio field are the statuses, each with a category and a colour; a new
// record starts in the initial status and afterwards the field moves only along a transition. The designer edits it
// here; the record page and the board get from the server the transitions a person may take now (server decides).
import {
  COMPUTED_TYPES, flattenFields, PRINCIPAL_TYPES, SYSTEM_FIELDS,
  type FieldComponent, type FieldStates, type FormSchema, type WorkflowCategory, type WorkflowDef, type WorkflowStatusDef,
  type WorkflowTransitionDef,
} from "@/components/forms/schema";
import type { FieldDef } from "@/components/ConditionBuilder";
import type { RqlField } from "@/lib/rql";
import { faDigits } from "@/lib/persian";
import type { FieldInfo } from "@/modules/automation/api";
import { conditionType, RECORD_STATUSES } from "@/modules/automation/model";

/** «from any status» in a transition's from list. */
export const ANY = "*";
export const CATEGORIES: WorkflowCategory[] = ["todo", "doing", "done"];
export const CATEGORY_LABELS: Record<WorkflowCategory, string> = { todo: "انجام‌نشده", doing: "در جریان", done: "انجام‌شده" };
/** The colours of statuses (AntD's preset tag colours; server: WorkflowDef.Colors). */
export const COLORS = ["default", "blue", "cyan", "green", "lime", "gold", "orange", "volcano", "red", "magenta", "purple", "geekblue"] as const;
export const COLOR_LABELS: Record<string, string> = {
  default: "خاکستری", blue: "آبی", cyan: "فیروزه‌ای", green: "سبز", lime: "لیمویی", gold: "طلایی", orange: "نارنجی", volcano: "آجری",
  red: "قرمز", magenta: "سرخابی", purple: "بنفش", geekblue: "نیلی",
};
/** The colours as drawn (the diagram's borders, a board column's mark). */
export const COLOR_HEX: Record<string, string> = {
  default: "#8c8c8c", blue: "#1677ff", cyan: "#13c2c2", green: "#52c41a", lime: "#a0d911", gold: "#faad14", orange: "#fa8c16",
  volcano: "#fa541c", red: "#f5222d", magenta: "#eb2f96", purple: "#722ed1", geekblue: "#2f54eb",
};
export const colorHex = (color?: string | null) => COLOR_HEX[color ?? "default"] ?? COLOR_HEX.default;
/** Transition ids (server: WorkflowLinter). */
export const ID_PATTERN = /^[A-Za-z0-9_-]{1,40}$/;
/** Who-fields that are columns of every record. */
export const SYSTEM_WHO_FIELDS = [{ key: "$owner", label: "مالک رکورد" }, { key: "$createdBy", label: "ثبت‌کنندهٔ رکورد" }];

// ------------------------------------------------------------------------------------------ what the server answers

/** A status as the record page and the board get it. */
export interface StatusInfo { value: string; label: string; category: WorkflowCategory; color?: string | null }
/** A transition the person may take now: the fields it requires are filled before it is taken, those of its screen are
 * shown when it is. Both lists leave out the fields the person may not fill in the state the transition leaves the record
 * in (their field access, the open step of its case, the form's own rules there; server: RecordWorkflow.Evaluator.Available). */
export interface TransitionInfo { id: string; label: string; to: string; require: string[]; screen?: string[] }
/** The record page's workflow (GET /forms/{id}/records/{rid}). */
export interface RecordWorkflowInfo { field: string; status: string | null; statuses: StatusInfo[]; transitions: TransitionInfo[] }
/** The board's workflow (the grouped query): its statuses in order, the initial status (records without one read as it)
 * and, for this person, the statuses each status's records may move to as a whole (a column's menu; server:
 * RecordWorkflow.Evaluator.Targets). Each card brings the transitions the person may take on it now. */
export interface BoardWorkflowInfo { field: string; initial?: string | null; statuses: StatusInfo[]; moves?: Record<string, string[]> }

// ------------------------------------------------------------------------------------------ the definition

/** A field whose values nobody but some may read: never in a workflow (server: RecordWorkflow.Evaluator.Restricted). */
export const restricted = (f: FieldComponent) =>
  !!f.sensitive || (f.type === "grid" && !!f.components?.some((c) => c.sensitive)) || (f.access?.hiddenFor?.length ?? 0) > 0;

/** Fields that can hold a workflow's status: a select or radio with fixed options, open to everyone who reads the form. */
export const statusFieldChoices = (schema: FormSchema) =>
  flattenFields(schema.components).filter((f) => (f.type === "select" || f.type === "radio") && !f.optionsSource && (f.options?.length ?? 0) > 0 && !restricted(f));

const optionsOf = (f: FieldComponent | undefined) => {
  const seen = new Set<string>();
  return (f?.options ?? []).filter((o) => o.value !== "" && !seen.has(o.value) && seen.add(o.value));
};

/** The statuses of a workflow: the options of its field in their order, with the category (default «انجام‌نشده») and
 * colour the workflow gives them (server: WorkflowDef.Parse). */
export function statusesOf(schema: FormSchema, wf: WorkflowDef): StatusInfo[] {
  const f = flattenFields(schema.components).find((x) => x.key === wf.field);
  return optionsOf(f).map((o) => {
    const e = wf.statuses?.find((s) => s.value === o.value);
    return {
      value: o.value,
      label: o.label || o.value,
      category: e?.category && CATEGORIES.includes(e.category) ? e.category : "todo",
      color: e?.color && (COLORS as readonly string[]).includes(e.color) ? e.color : null,
    };
  });
}

/** The status a new record starts in: the workflow's initial status, else the field's default, else the first option. */
export function initialOf(schema: FormSchema, wf: WorkflowDef): string | null {
  const statuses = statusesOf(schema, wf);
  const is = (v: unknown): v is string => typeof v === "string" && statuses.some((s) => s.value === v);
  const f = flattenFields(schema.components).find((x) => x.key === wf.field);
  return is(wf.initial) ? wf.initial : is(f?.default) ? (f!.default as string) : statuses[0]?.value ?? null;
}

const transitionsOf = (wf: WorkflowDef) => wf.transitions ?? [];
export const fromAny = (t: WorkflowTransitionDef) => (t.from ?? []).includes(ANY);

/** The transition from one status to another: one naming the source wins over one from any status (server: WorkflowDef.Find). */
export function findTransition(wf: WorkflowDef, from: string, to: string): WorkflowTransitionDef | undefined {
  if (from === to) return undefined;
  const list = transitionsOf(wf);
  return list.find((t) => t.to === to && !fromAny(t) && (t.from ?? []).includes(from)) ?? list.find((t) => t.to === to && fromAny(t));
}

/** The transitions out of a status, one per target, in the workflow's order (server: WorkflowDef.Out). */
export const outgoing = (wf: WorkflowDef, from: string) => transitionsOf(wf).filter((t) => t.to !== from && findTransition(wf, from, t.to) === t);

/** The statuses a transition leaves (one from any status: those no transition naming them replaces; server: Sources). */
export function sourcesOf(wf: WorkflowDef, statuses: StatusInfo[], t: WorkflowTransitionDef): string[] {
  if (fromAny(t)) return statuses.map((s) => s.value).filter((v) => v !== t.to && findTransition(wf, v, t.to) === t);
  return (t.from ?? []).filter((v) => v !== t.to);
}

/** A workflow for a field: its first option «انجام‌نشده», its last «انجام‌شده», those between «در جریان», no transitions;
 * a new record starts in the field's default (when it is an option), else in the first option. */
export function newWorkflow(schema: FormSchema, field: string): WorkflowDef {
  const f = flattenFields(schema.components).find((x) => x.key === field);
  const options = optionsOf(f);
  const statuses: WorkflowStatusDef[] = options.map((o, i) => {
    const category: WorkflowCategory = i === 0 ? "todo" : i === options.length - 1 && options.length > 1 ? "done" : "doing";
    return { value: o.value, category, color: category === "todo" ? "default" : category === "doing" ? "blue" : "green" };
  });
  const initial = options.some((o) => o.value === f?.default) ? (f!.default as string) : options[0]?.value;
  return { field, initial, statuses, transitions: [] };
}

/** The workflow moved to another status field: its statuses start afresh, transitions naming other values are dropped. */
export function changeField(schema: FormSchema, wf: WorkflowDef, field: string): WorkflowDef {
  const next = newWorkflow(schema, field);
  const values = new Set((next.statuses ?? []).map((s) => s.value));
  const transitions = transitionsOf(wf).filter((t) => values.has(t.to) && (t.from ?? []).every((v) => v === ANY || values.has(v)));
  return { ...next, transitions };
}

/** A status's category or colour changed. */
export function setStatus(wf: WorkflowDef, value: string, patch: Partial<Omit<WorkflowStatusDef, "value">>): WorkflowDef {
  const list = [...(wf.statuses ?? [])];
  const i = list.findIndex((s) => s.value === value);
  if (i >= 0) list[i] = { ...list[i], ...patch };
  else list.push({ value, ...patch });
  return { ...wf, statuses: list };
}

/** The initial status changed — the status field's default (when it has one) follows, as the server requires. */
export function setInitial(schema: FormSchema, value: string): FormSchema {
  const wf = schema.workflow;
  if (!wf) return schema;
  const f = flattenFields(schema.components).find((x) => x.key === wf.field);
  const components = f && f.default !== undefined && f.default !== null && f.default !== ""
    ? mapFields(schema.components, (c) => (c.key === wf.field ? { ...c, default: value } : c))
    : schema.components;
  return { ...schema, components, workflow: { ...wf, initial: value } };
}

function mapFields(list: FormSchema["components"], fn: (f: FieldComponent) => FieldComponent): FormSchema["components"] {
  return list.map((c: any) => {
    if (c.type === "section") return { ...c, components: mapFields(c.components ?? [], fn) };
    if (c.type === "columns") return { ...c, columns: (c.columns ?? []).map((col: any) => ({ ...col, components: mapFields(col.components ?? [], fn) })) };
    if (c.type === "tabs") return { ...c, tabs: (c.tabs ?? []).map((t: any) => ({ ...t, components: mapFields(t.components ?? [], fn) })) };
    return fn(c as FieldComponent);
  });
}

/** An id no transition has (t1, t2, …). */
export function nextId(wf: WorkflowDef): string {
  const ids = new Set(transitionsOf(wf).map((t) => t.id));
  let n = transitionsOf(wf).length + 1;
  while (ids.has(`t${n}`)) n++;
  return `t${n}`;
}

/** A transition to add: from the first status that has no way on yet to the status after it. */
export function newTransition(wf: WorkflowDef, statuses: StatusInfo[]): WorkflowTransitionDef {
  const pairs = statuses.slice(0, -1).map((s, i) => [s.value, statuses[i + 1].value] as const);
  const free = pairs.find(([a, b]) => !findTransition(wf, a, b)) ?? pairs[0];
  const to = free?.[1] ?? statuses[0]?.value ?? "";
  return { id: nextId(wf), label: statuses.find((s) => s.value === to)?.label ?? "", from: free ? [free[0]] : [], to };
}

/** «گذارهای پیاپی»: a transition from each status to the next, named after the target. */
export function sequentialTransitions(wf: WorkflowDef, statuses: StatusInfo[]): WorkflowDef {
  let next: WorkflowDef = { ...wf, transitions: [...transitionsOf(wf)] };
  for (let i = 0; i + 1 < statuses.length; i++) {
    const [a, b] = [statuses[i], statuses[i + 1]];
    if (findTransition(next, a.value, b.value)) continue;
    next = { ...next, transitions: [...transitionsOf(next), { id: nextId(next), label: b.label, from: [a.value], to: b.value }] };
  }
  return next;
}

/** The workflow as saved: the category and colour of an option the status field no longer has, and an initial status
 * that is no longer an option, are dropped (the server refuses them; the editor shows only the field's options). */
export function syncWorkflow(schema: FormSchema): FormSchema {
  const wf = schema.workflow;
  const f = wf ? flattenFields(schema.components).find((x) => x.key === wf.field) : undefined;
  if (!wf || !f || (f.type !== "select" && f.type !== "radio") || f.optionsSource) return schema;
  const values = new Set(optionsOf(f).map((o) => o.value));
  const statuses = (wf.statuses ?? []).filter((s, i, all) => values.has(s.value) && all.findIndex((x) => x.value === s.value) === i);
  const initial = wf.initial !== undefined && wf.initial !== null && !values.has(wf.initial) ? undefined : wf.initial;
  if (statuses.length === (wf.statuses ?? []).length && initial === wf.initial) return schema;
  return { ...schema, workflow: { ...wf, statuses, initial } };
}

/** References to a field renamed in the designer follow it (status field, who-fields, required and screen fields). */
export function renameField(wf: WorkflowDef | null | undefined, from: string, to: string): WorkflowDef | null | undefined {
  if (!wf || from === to) return wf;
  const swap = (list?: string[]) => list?.map((k) => (k === from ? to : k));
  return {
    ...wf,
    field: wf.field === from ? to : wf.field,
    transitions: transitionsOf(wf).map((t) => ({ ...t, whoFields: swap(t.whoFields), require: swap(t.require), screen: swap(t.screen) })),
  };
}

// ------------------------------------------------------------------------------------------ fields the editor offers

/** Fields whose people may take a transition: user, users, group and org-unit fields open to everyone, $owner, $createdBy. */
export const whoFieldChoices = (schema: FormSchema) => [
  ...flattenFields(schema.components).filter((f) => PRINCIPAL_TYPES.includes(f.type) && !restricted(f)).map((f) => ({ key: f.key, label: f.label })),
  ...SYSTEM_WHO_FIELDS,
];

/** Fields a transition may require or show on its screen: anything a person fills, open to everyone (the screen: not the
 * status field, which the transition sets). */
export const requireChoices = (schema: FormSchema) =>
  flattenFields(schema.components).filter((f) => !COMPUTED_TYPES.includes(f.type) && f.type !== "hidden" && !restricted(f));
export const screenChoices = (schema: FormSchema) => requireChoices(schema).filter((f) => f.key !== schema.workflow?.field);

/** What an RQL condition of a transition may name: the draft's fields open to everyone and the record's system columns. */
export function rqlFields(schema: FormSchema): RqlField[] {
  const form = flattenFields(schema.components)
    .filter((f) => !restricted(f) && !["grid", "html", "divider"].includes(f.type))
    .map((f) => ({ key: f.key, label: f.label, type: f.type, options: f.optionsSource ? null : f.options ?? null }));
  return [...form, ...SYSTEM_FIELDS.map((s) => ({ key: s.key, label: s.label, type: s.type }))];
}

/** What a transition's condition may name (ConditionBuilder): the draft's fields open to everyone and the system columns. */
export function conditionFieldsOf(schema: FormSchema): FieldDef[] {
  const form = flattenFields(schema.components)
    .filter((f) => !restricted(f) && !["grid", "files", "file", "image", "signature", "html", "divider"].includes(f.type))
    .map((f) => ({ key: f.key, label: f.label, type: conditionType(f.type), options: f.optionsSource ? undefined : f.options ?? undefined }));
  const system = SYSTEM_FIELDS.map((s) => ({
    key: s.key, label: `${s.label} (سامانه)`, type: s.key === "$status" ? "select" : conditionType(s.type),
    options: s.key === "$status" ? RECORD_STATUSES : undefined,
  }));
  return [...form, ...system];
}

/** The fields the actions after a transition know (the automation action editor's): the draft's fields — those not open
 * to everyone marked sensitive, as the server's /fields marks them — and the system columns. */
export function actionFields(schema: FormSchema): FieldInfo[] {
  const form = flattenFields(schema.components)
    .filter((f) => !["html", "divider"].includes(f.type))
    .map((f) => ({
      key: f.key, label: f.label, type: f.type, sensitive: restricted(f), system: false, filterable: !restricted(f),
      options: f.optionsSource ? null : f.options ?? null,
    }));
  const system = SYSTEM_FIELDS.map((s) => ({
    key: s.key, label: s.label, type: s.type, sensitive: false, system: true, filterable: true, options: s.key === "$status" ? RECORD_STATUSES : null,
  }));
  return [...form, ...system];
}

// ------------------------------------------------------------------------------------------ quick checks

export interface WorkflowIssue { severity: "error" | "warning"; message: string; transition?: string }

/** The designer's checks as the workflow is edited (the server's WorkflowLinter says the same and more on save). */
export function checkWorkflow(schema: FormSchema): WorkflowIssue[] {
  const wf = schema.workflow;
  if (!wf) return [];
  const out: WorkflowIssue[] = [];
  const error = (message: string, transition?: string) => out.push({ severity: "error", message, transition });
  const f = flattenFields(schema.components).find((x) => x.key === wf.field);
  if (!wf.field) { error("فیلد وضعیت گردش کار را انتخاب کنید."); return out; }
  if (!f) { error(`فیلد وضعیت گردش کار («${wf.field}») در فرم نیست.`); return out; }
  if (f.type !== "select" && f.type !== "radio") { error(`«${f.label}» فهرست کشویی یا گزینه‌ای نیست؛ وضعیت گردش کار یکی از این دو است.`); return out; }
  if (f.optionsSource || !(f.options?.length)) { error(`گزینه‌های «${f.label}» باید ثابت باشند (نه از فرم دیگر) تا وضعیت‌های گردش کار باشند.`); return out; }
  if (restricted(f)) error(`«${f.label}» حساس است یا برای کسانی پنهان است و فیلد وضعیت گردش کار نمی‌شود.`);
  const statuses = statusesOf(schema, wf);
  const label = (v: string) => statuses.find((s) => s.value === v)?.label ?? v;
  const isStatus = (v?: string | null) => !!v && v !== ANY && statuses.some((s) => s.value === v);
  const start = initialOf(schema, wf);
  if (f.default !== undefined && f.default !== null && f.default !== "" && f.default !== start)
    error(`مقدار پیش‌فرض «${f.label}» باید وضعیت آغازین گردش کار («${label(start ?? "")}») باشد.`);
  const list = transitionsOf(wf);
  if (list.length === 0) { out.push({ severity: "warning", message: "گردش کار هیچ گذاری ندارد؛ وضعیت رکوردها پس از ثبت تغییر نمی‌کند." }); return out; }
  const ids = new Set<string>();
  const pairs = new Set<string>();
  const anyTo = new Set<string>();
  const reached = new Set<string>();
  list.forEach((t, i) => {
    const name = t.label?.trim() ? `«${t.label.trim()}»` : `گذار ${faDigits(i + 1)}`;
    if (!t.label?.trim()) error(`${name} عنوان ندارد.`, t.id);
    else if (t.label.trim().length > 60) error(`عنوان گذار ${name} حداکثر ۶۰ نویسه است.`, t.id);
    if (!t.id || !ID_PATTERN.test(t.id)) error(`شناسهٔ گذار ${name} باید حرف و عدد لاتین، خط تیره یا زیرخط باشد (حداکثر ۴۰ نویسه).`, t.id);
    else if (ids.has(t.id)) error(`شناسهٔ گذار «${t.id}» تکراری است.`, t.id);
    else ids.add(t.id);
    if (!isStatus(t.to)) error(`وضعیت مقصد گذار ${name} را از گزینه‌های «${f.label}» انتخاب کنید.`, t.id);
    else reached.add(t.to);
    const from = [...new Set((t.from ?? []).filter(Boolean))];
    if (from.length === 0) error(`گذار ${name} وضعیت مبدأ ندارد؛ وضعیت‌هایی را که از آن‌ها انجام می‌شود انتخاب کنید.`, t.id);
    const any = from.includes(ANY);
    if (any && from.length > 1) error(`گذار ${name} از «هر وضعیت» است؛ وضعیت دیگری کنار آن نمی‌آید.`, t.id);
    // required and screen fields that are gone, or closed to someone since (the server's linter says the same)
    const fieldOf = (k: string) => flattenFields(schema.components).find((x) => x.key === k);
    for (const k of t.require ?? []) {
      const rf = fieldOf(k);
      if (!rf) error(`فیلد «${k}» که گذار ${name} لازم می‌داند در فرم نیست.`, t.id);
      else if (restricted(rf)) error(`گذار ${name} «${rf.label}» را لازم می‌داند که حساس است یا برای کسانی پنهان است.`, t.id);
    }
    for (const k of t.screen ?? []) {
      const sf = fieldOf(k);
      if (!sf) error(`فیلد «${k}» در صفحهٔ گذار ${name} در فرم نیست.`, t.id);
      else if (k === wf.field) error(`وضعیت را خود گذار ${name} تعیین می‌کند؛ «${sf.label}» در صفحهٔ آن نمی‌آید.`, t.id);
      else if (restricted(sf)) error(`صفحهٔ گذار ${name} «${sf.label}» را نشان می‌دهد که حساس است یا برای کسانی پنهان است.`, t.id);
    }
    if (isStatus(t.to)) {
      if (from.includes(t.to)) error(`گذار ${name} از «${label(t.to)}» به خودش است.`, t.id);
      for (const x of from.filter(isStatus)) {
        const key = `${x}\u0000${t.to}`;
        if (x !== t.to && pairs.has(key)) error(`دو گذار از «${label(x)}» به «${label(t.to)}» هست؛ هر جفت وضعیت یک گذار دارد.`, t.id);
        pairs.add(key);
      }
      if (any) {
        if (anyTo.has(t.to)) error(`دو گذار از «هر وضعیت» به «${label(t.to)}» هست.`, t.id);
        anyTo.add(t.to);
      }
    }
  });
  for (const s of statuses)
    if (s.value !== start && !reached.has(s.value)) out.push({ severity: "warning", message: `هیچ گذاری به وضعیت «${s.label}» نمی‌رسد.` });
  return out;
}

// ------------------------------------------------------------------------------------------ forms showing the field

/** The status field as a form shows it with a workflow: read-only (transitions change it), and on a new record the
 * initial status (the server gives an empty field the same). Without a workflow both stay as they are. */
export function workflowView(schema: FormSchema, states: FieldStates | undefined, isNew: boolean): { schema: FormSchema; states: FieldStates | undefined } {
  const wf = schema.workflow;
  if (!wf?.field || !flattenFields(schema.components).some((f) => f.key === wf.field)) return { schema, states };
  const lockedStates: FieldStates = { ...(states ?? {}) };
  if (lockedStates[wf.field] !== "hidden") lockedStates[wf.field] = "readonly";
  const initial = initialOf(schema, wf);
  const shown = isNew && initial
    ? { ...schema, components: mapFields(schema.components, (c) => (c.key === wf.field && (c.default === undefined || c.default === null || c.default === "") ? { ...c, default: initial } : c)) }
    : schema;
  return { schema: shown, states: lockedStates };
}

/** Values filled in from elsewhere (a document) without the workflow's status field, which only transitions change. */
export function withoutStatus(schema: FormSchema, values: Record<string, unknown>): Record<string, unknown> {
  const field = schema.workflow?.field;
  return field && field in values ? Object.fromEntries(Object.entries(values).filter(([k]) => k !== field)) : values;
}

/** Whether a value fills a field (a transition's required fields; same notion as the server's FormValidator.Empty). */
export const isEmptyValue = (v: unknown) =>
  v === null || v === undefined || (typeof v === "string" && v.trim() === "") || (Array.isArray(v) && v.length === 0);

/** What taking a transition shows first (its screen: the record page's button, a card moved on the board): the fields of
 * its screen, then the required fields the record leaves empty. None: it is taken at once. */
export function screenOf(t: TransitionInfo, data: Record<string, unknown> | undefined, field: (key: string) => FieldComponent | undefined): FieldComponent[] {
  const screen = t.screen ?? [];
  const keys = [...screen, ...t.require.filter((k) => !screen.includes(k) && isEmptyValue(data?.[k]))];
  return keys.map(field).filter((f): f is FieldComponent => !!f);
}

// ------------------------------------------------------------------------------------------ the diagram

export interface DiagramNode { value: string; label: string; category: WorkflowCategory; color: string; x: number; y: number; w: number; h: number; initial: boolean }
export interface DiagramEdge {
  key: string;
  transition: string;
  label: string;
  /** a transition from any status: drawn as an arrow coming into its target from above */
  any: boolean;
  from?: string;
  to: string;
  /** a quadratic curve: start, control point, end; the label sits at (lx, ly) */
  x1: number; y1: number; cx: number; cy: number; x2: number; y2: number; lx: number; ly: number;
}
export interface DiagramColumn { category: WorkflowCategory; label: string; x: number }
export interface Diagram { width: number; height: number; columns: DiagramColumn[]; nodes: DiagramNode[]; edges: DiagramEdge[] }

export const NODE_W = 150;
export const NODE_H = 40;
const COL_GAP = 130;
const ROW_GAP = 50;
const SIDE = 56;
/** room above the first row: the column titles and the arrows of transitions from any status */
const TOP = 76;
const BOTTOM = 40;

/** The point where the segment from a box's centre towards (tx, ty) leaves the box. */
function border(n: DiagramNode, tx: number, ty: number): [number, number] {
  const cx = n.x + n.w / 2;
  const cy = n.y + n.h / 2;
  const dx = tx - cx;
  const dy = ty - cy;
  if (dx === 0 && dy === 0) return [cx, cy];
  const sx = dx === 0 ? Infinity : n.w / 2 / Math.abs(dx);
  const sy = dy === 0 ? Infinity : n.h / 2 / Math.abs(dy);
  const s = Math.min(sx, sy);
  return [cx + dx * s, cy + dy * s];
}

/**
 * The state diagram: one column per category, read from right to left as the page is (انجام‌نشده on the right, انجام‌شده on
 * the left), the statuses of a category stacked in the field's order; a curved arrow per source → target of each
 * transition (two opposite transitions curve apart, one past a status in between curves around it), a transition from any
 * status as an arrow into its target from above.
 */
export function layoutDiagram(statuses: StatusInfo[], wf: WorkflowDef, initial: string | null): Diagram {
  const used = CATEGORIES.filter((c) => statuses.some((s) => s.category === c));
  const categories = used.length ? used : (["todo"] as WorkflowCategory[]);
  const nodes: DiagramNode[] = [];
  const columns: DiagramColumn[] = [];
  let rows = 0;
  categories.forEach((category, ci) => {
    const inCol = statuses.filter((s) => s.category === category);
    rows = Math.max(rows, inCol.length);
    // right to left: the first category is the rightmost column
    const x = SIDE + (categories.length - 1 - ci) * (NODE_W + COL_GAP);
    columns.push({ category, label: CATEGORY_LABELS[category], x: x + NODE_W / 2 });
    inCol.forEach((s, ri) => nodes.push({
      value: s.value, label: s.label, category: s.category, color: colorHex(s.color), x, y: TOP + ri * (NODE_H + ROW_GAP), w: NODE_W, h: NODE_H,
      initial: s.value === initial,
    }));
  });
  const byValue = new Map(nodes.map((n) => [n.value, n]));
  const edges: DiagramEdge[] = [];
  const transitions = wf.transitions ?? [];
  for (const t of transitions) {
    const target = byValue.get(t.to);
    if (!target) continue;
    if (fromAny(t)) {
      const x = target.x + target.w / 2 + 24;
      edges.push({ key: `${t.id}:*`, transition: t.id, label: t.label, any: true, to: t.to, x1: x, y1: target.y - 30, cx: x, cy: target.y - 15, x2: x, y2: target.y, lx: x, ly: target.y - 36 });
      continue;
    }
    for (const from of new Set(t.from ?? [])) {
      const source = byValue.get(from);
      if (!source || from === t.to) continue;
      const sx = source.x + source.w / 2;
      const sy = source.y + source.h / 2;
      const tx = target.x + target.w / 2;
      const ty = target.y + target.h / 2;
      const opposite = transitions.some((o) => o !== t && o.to === from && !fromAny(o) && (o.from ?? []).includes(t.to));
      // in one column, past a status between them: around it; two opposite transitions apart; others a little, so a
      // line never hides behind a box
      const rowsApart = source.x === target.x ? Math.round(Math.abs(ty - sy) / (NODE_H + ROW_GAP)) : 0;
      const bend = rowsApart > 1 ? NODE_W / 2 + 30 : opposite ? 34 : 16;
      const dx = tx - sx;
      const dy = ty - sy;
      const len = Math.hypot(dx, dy) || 1;
      // the normal on the left of the direction of travel: opposite arrows take opposite sides
      const mx = (sx + tx) / 2 + (-dy / len) * bend;
      const my = (sy + ty) / 2 + (dx / len) * bend;
      const [x1, y1] = border(source, mx, my);
      const [x2, y2] = border(target, mx, my);
      edges.push({
        key: `${t.id}:${from}`, transition: t.id, label: t.label, any: false, from, to: t.to,
        x1, y1, cx: mx, cy: my, x2, y2, lx: (x1 + 2 * mx + x2) / 4, ly: (y1 + 2 * my + y2) / 4,
      });
    }
  }
  const width = SIDE * 2 + categories.length * NODE_W + (categories.length - 1) * COL_GAP;
  const height = TOP + BOTTOM + Math.max(1, rows) * NODE_H + Math.max(0, rows - 1) * ROW_GAP;
  return { width, height, columns, nodes, edges };
}
