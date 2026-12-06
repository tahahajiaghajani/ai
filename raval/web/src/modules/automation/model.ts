// Pure helpers of the rule builder (no React): labels, defaults, descriptions and the field lists the editors offer.
// The server (Modules/Automation/Services/RuleValidator.cs) validates everything again when a rule is saved.
import type { FieldDef } from "@/components/ConditionBuilder";
import { faDigits } from "@/lib/persian";
import type { RqlField } from "@/lib/rql";
import type { ActionLog, ActionType, FieldInfo, Rule, RuleAction, RunStatus, Schedule, Trigger, TriggerType } from "./api";

export const TRIGGERS: { value: TriggerType; label: string; help: string }[] = [
  { value: "record.created", label: "ثبت رکورد", help: "وقتی رکوردی ثبت می‌شود (پیش‌نویس‌ها هنگام ثبت نهایی)." },
  { value: "record.updated", label: "ویرایش رکورد", help: "وقتی فیلدی از رکورد تغییر می‌کند؛ می‌توانید فیلدها را محدود کنید." },
  { value: "record.status", label: "تغییر وضعیت", help: "وقتی وضعیت رکورد یا یک فیلد گزینه‌ای از مقداری به مقدار دیگر می‌رود." },
  { value: "record.commented", label: "نظر تازه", help: "وقتی کسی روی رکورد نظر می‌نویسد." },
  { value: "schedule", label: "زمان‌بندی", help: "هر روز یا روزهای انتخابی هفته به وقت تهران، روی رکوردهایی که شرط را دارند." },
  { value: "manual", label: "دکمهٔ دستی", help: "دکمه‌ای در صفحهٔ رکورد برای کسانی که اجازهٔ ویرایش آن را دارند." },
];

export const ACTIONS: { value: ActionType; label: string; help: string }[] = [
  { value: "setField", label: "تغییر فیلد", help: "مقدار ثابت، قالب متنی، عبارت یا مقدار فیلد دیگر" },
  { value: "notify", label: "اعلان", help: "به کاربران، گروه‌ها یا کسانی که در رکورد آمده‌اند (فقط اگر رکورد را ببینند)" },
  { value: "comment", label: "نوشتن نظر", help: "نظری با متن قالب‌دار روی رکورد" },
  { value: "startProcess", label: "شروع فرایند", help: "پروندهٔ تازه با مقدارهای رکورد" },
  { value: "createRecord", label: "ساخت رکورد", help: "رکوردی در فرم دیگر با نگاشت فیلدها" },
  { value: "webhook", label: "وب‌هوک", help: "ارسال JSON به میزبان مجاز (بدون فیلدهای حساس)" },
  { value: "setOwner", label: "تغییر مالک", help: "مالک رکورد را عوض می‌کند" },
];

export const triggerLabel = (t: string) => TRIGGERS.find((x) => x.value === t)?.label ?? t;
export const actionLabel = (t: string) => ACTIONS.find((x) => x.value === t)?.label ?? t;

export const RUN_STATUS: Record<RunStatus, { label: string; color: string }> = {
  queued: { label: "در صف", color: "default" },
  running: { label: "در حال اجرا", color: "processing" },
  ok: { label: "انجام شد", color: "green" },
  skipped: { label: "اجرا نشد", color: "gold" },
  failed: { label: "خطا", color: "red" },
};

export const ACTION_STATUS: Record<ActionLog["status"], { label: string; color: string }> = {
  ok: { label: "انجام شد", color: "green" },
  failed: { label: "خطا", color: "red" },
  notRun: { label: "اجرا نشد", color: "default" },
  rolledBack: { label: "برگشت خورد", color: "orange" },
};

export const SKIP_LABELS: Record<string, string> = {
  condition: "شرط برقرار نبود",
  no_access: "نویسنده به رکورد دسترسی ندارد",
  identity: "هویت اجرا معتبر نیست",
  disabled: "قاعده غیرفعال است",
  deleted: "رکورد حذف شده است",
  draft: "رکورد پیش‌نویس است",
  depth: "زنجیرهٔ طولانی (جلوگیری از چرخه)",
  rate_limit: "سقف اجرا برای این رکورد",
  rule_limit: "سقف اجرای قاعده در ساعت",
  rule_changed: "محرک قاعده تغییر کرده است",
  workspace_archived: "فضای کاری بایگانی شده است",
};

export const WEEKDAYS = ["شنبه", "یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه"];

export const SPECIAL_RECIPIENTS = [
  { value: "owner", label: "مالک رکورد" },
  { value: "creator", label: "ثبت‌کننده" },
  { value: "actor", label: "انجام‌دهندهٔ رویداد" },
  { value: "unitManager", label: "مدیر واحد ثبت‌کننده" },
  { value: "ownerManager", label: "مدیر مستقیم مالک" },
  { value: "watchers", label: "دنبال‌کنندگان رکورد" },
];

export const OWNER_SOURCES = [
  { value: "user", label: "کاربر مشخص" },
  { value: "field", label: "کاربرِ یک فیلد" },
  { value: "creator", label: "ثبت‌کننده" },
  { value: "actor", label: "انجام‌دهندهٔ رویداد" },
];

export const RECORD_STATUSES = [
  { value: "submitted", label: "ثبت‌شده" },
  { value: "archived", label: "بایگانی" },
];

/** The record's system columns the RQL condition text may name (server: SystemFields via RecordQuery.RqlFields) — all a
 * rule of every form of the workspace knows; a rule of one form gets its fields from /query/rql/fields. */
export const SYSTEM_RQL_FIELDS: RqlField[] = [
  { key: "$number", label: "شماره", type: "text" },
  { key: "$title", label: "عنوان", type: "text" },
  { key: "$status", label: "وضعیت", type: "select", options: [{ value: "draft", label: "پیش‌نویس" }, ...RECORD_STATUSES] },
  { key: "$createdAt", label: "تاریخ ثبت", type: "datetime" },
  { key: "$updatedAt", label: "آخرین تغییر", type: "datetime" },
  { key: "$createdBy", label: "ثبت‌کننده", type: "user" },
  { key: "$owner", label: "مالک", type: "user" },
  { key: "$orgUnit", label: "واحد ثبت‌کننده", type: "orgUnit" },
  { key: "$updatedBy", label: "آخرین ویرایشگر", type: "user" },
  { key: "$resolvedAt", label: "تاریخ انجام", type: "datetime" },
];

/** Triggers whose event is a row of the record's history (previous values and changed fields exist). */
export const isHistoryTrigger = (t: TriggerType) => t === "record.created" || t === "record.updated" || t === "record.status";

const NUMERIC = ["number", "currency", "percent", "rating", "slider"];
const PRINCIPALS = ["user", "users", "group", "orgUnit"];
const NOT_SETTABLE = ["calc", "autonumber", "file", "files", "image", "signature", "grid", "html", "divider"];
const TEXT_LIKE = ["text", "textarea", "richtext", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode"];

export const isTextLike = (type?: string) => !!type && TEXT_LIKE.includes(type);
export const isPrincipal = (type?: string) => !!type && PRINCIPALS.includes(type);

let counter = 0;
/** Short id of an action (kept by the server; webhook secrets are matched by it). */
export const newId = () => `a${Date.now().toString(36)}${(counter++).toString(36)}`;

export function emptyRule(workspaceId: string, formId?: string | null, rateLimit = 10): Rule {
  return {
    workspaceId,
    formId: formId ?? null,
    name: "",
    description: null,
    enabled: true,
    trigger: { type: "record.created" },
    condition: null,
    conditionText: null,
    actions: [],
    runAs: "owner",
    rateLimit,
  };
}

export function newAction(type: ActionType): RuleAction {
  const id = newId();
  switch (type) {
    case "setField": return { id, type, field: "", mode: "value", value: null };
    case "notify": return { id, type, users: [], groups: [], fields: [], special: [], title: "{{$title}}", body: "" };
    case "comment": return { id, type, body: "" };
    case "startProcess": return { id, type, processKey: "", businessKey: "{{$number}}", mapping: [] };
    case "createRecord": return { id, type, formId: "", mapping: [] };
    case "webhook": return { id, type, url: "https://", fields: null, headers: {}, secretHeader: null, includePrevious: false };
    case "setOwner": return { id, type, source: "user", user: null };
  }
}

export function defaultTrigger(type: TriggerType): Trigger {
  switch (type) {
    case "record.updated": return { type, fields: [] };
    case "record.status": return { type, field: "$status", from: [], to: [] };
    case "schedule": return { type, schedule: { frequency: "daily", time: "08:00", weekdays: [] } };
    case "manual": return { type, label: null };
    default: return { type };
  }
}

export function describeSchedule(s?: Schedule | null): string {
  if (!s) return "";
  const time = faDigits(s.time);
  if (s.frequency === "weekly" && s.weekdays.length > 0)
    return `${[...s.weekdays].sort((a, b) => a - b).map((d) => WEEKDAYS[d]).join("، ")} ساعت ${time}`;
  return `هر روز ساعت ${time}`;
}

const labelOf = (fields: FieldInfo[], key: string) =>
  key === "$status" ? "وضعیت رکورد" : fields.find((f) => f.key === key)?.label ?? key;

const optionLabel = (fields: FieldInfo[], key: string, value: string) =>
  key === "$status" ? RECORD_STATUSES.find((s) => s.value === value)?.label ?? value : fields.find((f) => f.key === key)?.options?.find((o) => o.value === value)?.label ?? value;

/** «وقتی «مبلغ» تغییر کند» — one line for lists and the builder's summary. */
export function describeTrigger(t: Trigger, fields: FieldInfo[]): string {
  switch (t.type) {
    case "record.created": return "وقتی رکوردی ثبت شود";
    case "record.updated":
      return t.fields?.length ? `وقتی ${t.fields.map((f) => `«${labelOf(fields, f)}»`).join(" یا ")} تغییر کند` : "وقتی رکورد ویرایش شود";
    case "record.status": {
      const field = t.field ?? "$status";
      const from = t.from?.length ? ` از ${t.from.map((v) => `«${optionLabel(fields, field, v)}»`).join(" یا ")}` : "";
      const to = t.to?.length ? ` به ${t.to.map((v) => `«${optionLabel(fields, field, v)}»`).join(" یا ")}` : "";
      return `وقتی «${labelOf(fields, field)}»${from}${to} برود`;
    }
    case "record.commented": return "وقتی نظر تازه‌ای نوشته شود";
    case "schedule": return describeSchedule(t.schedule);
    case "manual": return `با دکمهٔ «${t.label || "اجرا"}» در صفحهٔ رکورد`;
  }
}

export function describeAction(a: RuleAction, fields: FieldInfo[]): string {
  switch (a.type) {
    case "setField": return a.field ? `«${labelOf(fields, a.field)}» تغییر کند` : "تغییر فیلد";
    case "notify": {
      const n = (a.users?.length ?? 0) + (a.groups?.length ?? 0) + (a.fields?.length ?? 0) + (a.special?.length ?? 0);
      return n ? `اعلان به ${faDigits(n)} گیرنده` : "اعلان";
    }
    case "comment": return "نظر روی رکورد";
    case "startProcess": return a.processName || a.processKey ? `شروع «${a.processName || a.processKey}»` : "شروع فرایند";
    case "createRecord": return a.formTitle ? `رکورد تازه در «${a.formTitle}»` : "ساخت رکورد";
    case "webhook": {
      try { return `وب‌هوک به ${new URL(a.url ?? "").host}`; } catch { return "وب‌هوک"; }
    }
    case "setOwner": return "تغییر مالک";
  }
}

/** ConditionBuilder field type of a form field. */
export function conditionType(type: string): string {
  if (NUMERIC.includes(type)) return "number";
  if (type === "date" || type === "datetime") return "date";
  if (type === "checkbox" || type === "switch") return "bool";
  if (["select", "radio", "multiselect", "checkboxes"].includes(type)) return "select";
  if (type === "user" || type === "users") return "user";
  if (type === "orgUnit") return "unit";
  return "text";
}

const YES_NO = [{ value: "true", label: "بله" }, { value: "false", label: "خیر" }];

/**
 * Fields a condition may name: the form's fields (sensitive ones only when the person may filter on them), the
 * system fields, and for history triggers «previous.x» and «changed.x»; $actor for events, $comment for comments.
 */
export function conditionFields(fields: FieldInfo[], trigger: TriggerType): FieldDef[] {
  const usable = fields.filter((f) => f.filterable);
  const list: FieldDef[] = usable.map((f) => ({ key: f.key, label: f.label, type: conditionType(f.type), options: f.options ?? undefined }));
  if (isHistoryTrigger(trigger)) {
    for (const f of usable.filter((x) => !x.system)) list.push({ key: `previous.${f.key}`, label: `${f.label} (پیش از تغییر)`, type: conditionType(f.type), options: f.options ?? undefined });
    list.push({ key: "previous.$status", label: "وضعیت رکورد (پیش از تغییر)", type: "select", options: RECORD_STATUSES });
    for (const f of usable.filter((x) => !x.system)) list.push({ key: `changed.${f.key}`, label: `«${f.label}» تغییر کرد`, type: "bool", options: YES_NO });
  }
  if (trigger !== "schedule") list.push({ key: "$actor", label: "انجام‌دهندهٔ رویداد", type: "user" });
  if (trigger === "record.commented") list.push({ key: "$comment", label: "متن نظر", type: "text" });
  return list;
}

/** {{…}} placeholders of templates, with Persian labels (template help). */
export function placeholders(fields: FieldInfo[], trigger: TriggerType): { token: string; label: string }[] {
  const own = fields.filter((f) => !f.system).map((f) => ({ token: `{{${f.key}}}`, label: f.sensitive ? `${f.label} (ماسک‌شده)` : f.label }));
  const system = [
    { token: "{{$number}}", label: "شمارهٔ رکورد" },
    { token: "{{$title}}", label: "عنوان رکورد" },
    { token: "{{$status}}", label: "وضعیت رکورد" },
    { token: "{{$form}}", label: "نام فرم" },
    { token: "{{$link}}", label: "پیوند رکورد" },
    { token: "{{$rule}}", label: "نام قاعده" },
    { token: "{{$owner}}", label: "مالک" },
    { token: "{{$createdBy}}", label: "ثبت‌کننده" },
    { token: "{{$createdAt}}", label: "زمان ثبت" },
    { token: "{{$today}}", label: "تاریخ امروز" },
    { token: "{{$now}}", label: "اکنون" },
  ];
  if (trigger !== "schedule") system.push({ token: "{{$actor}}", label: "انجام‌دهندهٔ رویداد" });
  if (isHistoryTrigger(trigger)) {
    system.push({ token: "{{$changed}}", label: "فیلدهای تغییرکرده" });
    for (const f of fields.filter((x) => !x.system)) system.push({ token: `{{previous.${f.key}}}`, label: `${f.label} (پیش از تغییر)` });
  }
  if (trigger === "record.commented") system.push({ token: "{{$comment}}", label: "متن نظر" });
  return [...own, ...system];
}

/** Where a copied value may come from: the form's fields, previous values and system values. */
export function sources(fields: FieldInfo[], trigger: TriggerType): { value: string; label: string }[] {
  const own = fields.filter((f) => !f.system && f.filterable).map((f) => ({ value: f.key, label: f.label }));
  const system = [
    { value: "$number", label: "شمارهٔ رکورد" },
    { value: "$title", label: "عنوان رکورد" },
    { value: "$status", label: "وضعیت رکورد" },
    { value: "$owner", label: "مالک" },
    { value: "$createdBy", label: "ثبت‌کننده" },
    { value: "$updatedBy", label: "آخرین ویرایشگر" },
    { value: "$orgUnit", label: "واحد ثبت‌کننده" },
    { value: "$createdAt", label: "زمان ثبت" },
    { value: "$today", label: "تاریخ امروز" },
    { value: "$now", label: "اکنون" },
    { value: "$link", label: "پیوند رکورد" },
    { value: "$form", label: "نام فرم" },
  ];
  if (trigger !== "schedule") system.push({ value: "$actor", label: "انجام‌دهندهٔ رویداد" });
  const previous = isHistoryTrigger(trigger) ? own.map((f) => ({ value: `previous.${f.value}`, label: `${f.label} (پیش از تغییر)` })) : [];
  return [...own, ...previous, ...system];
}

/** Fields a setField action may change (not computed, not files or grids). */
export const settableFields = (fields: FieldInfo[]) => fields.filter((f) => !f.system && !NOT_SETTABLE.includes(f.type) && f.type !== "hidden");

/** Fields that hold people (notify recipients, owner). */
export const principalFields = (fields: FieldInfo[]) => fields.filter((f) => !f.system && isPrincipal(f.type));

/** Quick checks while editing (the server's validation is the one that counts). */
export function quickCheck(rule: Rule): string[] {
  const out: string[] = [];
  if (!rule.name.trim()) out.push("نام قاعده لازم است.");
  if (rule.actions.length === 0) out.push("دست‌کم یک اقدام لازم است.");
  if (rule.trigger.type === "schedule" && !rule.formId) out.push("زمان‌بندی فقط برای قاعده‌های یک فرم است.");
  if (rule.trigger.type === "schedule" && rule.trigger.schedule?.frequency === "weekly" && !rule.trigger.schedule.weekdays.length)
    out.push("روزهای هفتهٔ اجرا را انتخاب کنید.");
  if (rule.trigger.type === "schedule" && !/^([01]\d|2[0-3]):[0-5]\d$/.test(rule.trigger.schedule?.time ?? "")) out.push("ساعت اجرا را مثل ۰۸:۳۰ وارد کنید.");
  rule.actions.forEach((a, i) => {
    const n = faDigits(i + 1);
    if (a.type === "setField" && !a.field) out.push(`اقدام ${n}: فیلد را انتخاب کنید.`);
    if (a.type === "notify" && !a.title?.trim()) out.push(`اقدام ${n}: عنوان اعلان لازم است.`);
    if (a.type === "comment" && !a.body?.trim()) out.push(`اقدام ${n}: متن نظر لازم است.`);
    if (a.type === "startProcess" && !a.processKey) out.push(`اقدام ${n}: فرایند را انتخاب کنید.`);
    if (a.type === "createRecord" && !a.formId) out.push(`اقدام ${n}: فرم مقصد را انتخاب کنید.`);
    if (a.type === "webhook" && !/^https?:\/\/[^/]+/.test(a.url ?? "")) out.push(`اقدام ${n}: نشانی وب‌هوک درست نیست.`);
  });
  return out;
}

/** Server errors of one part of the builder: "trigger" → trigger, trigger.fields …; "actions.2" → that action. */
export function errorsFor(errors: Record<string, string[]> | undefined, key: string): string[] {
  if (!errors) return [];
  return Object.entries(errors)
    .filter(([k]) => k === key || k.startsWith(key + "."))
    .flatMap(([, v]) => v);
}

/** Errors not shown next to a part of the builder (name, runAs …). */
export function otherErrors(errors: Record<string, string[]> | undefined, shown: string[]): string[] {
  if (!errors) return [];
  return Object.entries(errors)
    .filter(([k]) => !shown.some((s) => k === s || k.startsWith(s + ".")))
    .flatMap(([, v]) => v);
}

/** Moves an item of a list (action order). */
export function move<T>(list: T[], from: number, to: number): T[] {
  if (to < 0 || to >= list.length || from === to) return list;
  const copy = [...list];
  const [x] = copy.splice(from, 1);
  copy.splice(to, 0, x);
  return copy;
}

/** «۱٫۲ ثانیه» / «۳۴۰ میلی‌ثانیه» */
export function durationLabel(ms?: number | null): string {
  if (ms === null || ms === undefined) return "";
  return ms >= 1000 ? `${faDigits((ms / 1000).toFixed(1)).replace(".", "٫")} ثانیه` : `${faDigits(ms)} میلی‌ثانیه`;
}
