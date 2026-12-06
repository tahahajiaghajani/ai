// Moving records to the current version of their form (server: Modules/Forms/UpgradeEndpoints.cs, Services/RecordStore.Upgrade.cs;
// docs/spec/MODULES.md §1): what the record page and the bulk menu read and send. A record keeps the version it was saved
// with until it moves — by its own move (a mapping of renamed fields and values for the fields the current version added),
// a bulk move, or an edit the form's settings save under the current version. The server decides again: the current
// version's rules, the person's rights, and never a value shown to more people than its version showed it to.
import { api } from "@/app/api";
import type { FieldStates, FormSchema } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";

/** RecordView.upgrade: the record's version is older than the form's current one (null on the current one). */
export interface UpgradeInfo {
  from: number;
  to: number;
  /** the person may move it (edits it; not a record of a process case, not in the recycle bin) */
  canMove: boolean;
  /** their edit saves it under the current version (the form's settings): the page edits it on the current form */
  onEdit: boolean;
}

/** A field of a version with its kind of value (`family`): a value goes only into a field of the same kind. */
export interface VersionField {
  key: string;
  label: string;
  type: string;
  family: string;
  /** sensitive (or a table with a sensitive column): its value goes only into a sensitive field */
  sensitive?: boolean;
  /** masked whole (the mask «all»; a table: a column masked so): its value goes only into a field masked whole, never into
   *  one that shows its last four characters */
  maskAll?: boolean;
}

/** GET /forms/{id}/records/{rid}/upgrade: the record as it would move, for the person. */
export interface UpgradePreview {
  from: number;
  to: number;
  /** already on the current version */
  upToDate?: boolean;
  /** the current version's form */
  schema?: FormSchema;
  /** the record as it moves (no mapping), as the person reads it: masked, hidden fields left out */
  data?: Record<string, any>;
  masked?: string[];
  fieldAccess?: FieldStates;
  /** fields of the record's version with a value the current one no longer has (kept in the history only, or mapped) */
  dropped?: VersionField[];
  /** fields the current version added to the record's version */
  added?: VersionField[];
  /** why it may not move for this person, by field ("$hidden": a field they do not see) */
  refused?: Record<string, string[]>;
  /** what the current version's rules find in it as it would move (not for a draft) */
  errors?: Record<string, string[]>;
  canMove?: boolean;
  /** a record of a process case: keeps its version */
  inCase?: boolean;
}

export interface PlanField extends VersionField {
  /** the older versions (with records the person reads) that have the field, or that lack it (added) */
  versions: number[];
}

export interface AddedField extends PlanField {
  computed: boolean;
  /** the person may give it a value */
  editable: boolean;
  /** a submitted record must have a value */
  required: boolean;
  default?: unknown;
}

/** GET /forms/{id}/upgrade: what a bulk move of the form's records involves. */
export interface UpgradePlan {
  current?: number | null;
  /** how many of the records the person reads have each older version (counted by the database) */
  versions: { version: number; count: number }[];
  dropped: PlanField[];
  added: AddedField[];
}

export interface FieldMove { from: string; to: string }

export interface MoveResult { moved: boolean; version: number; formVersion: number; number?: string | null }

export const upgradeApi = {
  preview: (formId: string, recordId: string) => api.get<UpgradePreview>(`/forms/${formId}/records/${recordId}/upgrade`),
  /** `version`: the record's version the person saw (409 when it changed); `formVersion`: the version they moved it to
   *  (409 form_version_changed when a newer one was published meanwhile) */
  move: (formId: string, recordId: string, body: { mapping?: FieldMove[]; values?: Record<string, unknown>; version: number; formVersion: number }) =>
    api.post<MoveResult>(`/forms/${formId}/records/${recordId}/upgrade`, body),
  plan: (formId: string) => api.get<UpgradePlan>(`/forms/${formId}/upgrade`),
};

export const upgradeKeys = {
  preview: (formId: string, recordId: string) => ["record-upgrade", formId, recordId] as const,
  plan: (formId: string) => ["form-upgrade-plan", formId] as const,
};

/** The server's answer when a newer version of the form was published after the page read it. */
export const VERSION_CHANGED = "form_version_changed";

/**
 * The fields of the current version a field the record's version had (and the current one dropped) may go into: of the
 * same kind of value, given by people (not computed, not read-only for them), not chosen already for another field, and a
 * sensitive value only into a field that masks it at least as much (sensitive; masked whole when it was). The server
 * decides again for each record.
 */
export function targetsFor<T extends VersionField & { editable?: boolean; computed?: boolean }>(
  from: VersionField, added: readonly T[], choice: Readonly<Record<string, string | undefined>>,
): T[] {
  const taken = new Set(Object.entries(choice).filter(([k, v]) => k !== from.key && !!v).map(([, v]) => v));
  return added.filter((f) => f.family === from.family && f.family !== "hidden" && !taken.has(f.key)
    && f.computed !== true && f.editable !== false && (!from.sensitive || f.sensitive === true) && (!from.maskAll || f.maskAll === true));
}

/** The mapping as the server takes it: the pairs chosen, in the order of the fields. */
export const mappingOf = (choice: Readonly<Record<string, string | undefined>>): FieldMove[] =>
  Object.entries(choice).filter(([, to]) => !!to).map(([from, to]) => ({ from, to: to! }));

const blank = (v: unknown) => v === null || v === undefined || v === "" || (Array.isArray(v) && v.length === 0);

/** The values to send for fields the current version added: those the person gave (not blank) to a field a pair of the
 *  mapping does not fill and that they may change. */
export function valuesOf(data: Readonly<Record<string, unknown>>, added: readonly { key: string; editable?: boolean; computed?: boolean }[],
  mapping: readonly FieldMove[], states?: FieldStates): Record<string, unknown> {
  const mapped = new Set(mapping.map((m) => m.to));
  const out: Record<string, unknown> = {};
  for (const f of added) {
    if (mapped.has(f.key) || f.computed || f.editable === false || states?.[f.key] === "readonly" || states?.[f.key] === "hidden") continue;
    if (!blank(data[f.key])) out[f.key] = data[f.key];
  }
  return out;
}

/**
 * How the move dialog shows the current version's form: only the fields the current version added are given by the person
 * (as their access allows); the rest, and a field a pair of the mapping fills, read as the record holds them.
 */
export function moveStates(fieldKeys: readonly string[], added: readonly { key: string }[], mapping: readonly FieldMove[], access?: FieldStates): FieldStates {
  const open = new Set(added.map((f) => f.key));
  const mapped = new Set(mapping.map((m) => m.to));
  const out: FieldStates = {};
  for (const k of fieldKeys) {
    const own = access?.[k];
    out[k] = own === "hidden" ? "hidden" : !open.has(k) || mapped.has(k) ? "readonly" : own ?? "editable";
  }
  return out;
}

/** «۱۲ رکورد با نسخهٔ ۱، ۳ رکورد با نسخهٔ ۲» */
export const versionsText = (versions: readonly { version: number; count: number }[]) =>
  versions.map((v) => `${faNum(v.count)} رکورد با نسخهٔ ${faNum(v.version)}`).join("، ");

/** «نسخه‌های ۱ و ۲» / «نسخهٔ ۱» */
export function versionList(versions: readonly number[]): string {
  if (versions.length === 1) return `نسخهٔ ${faNum(versions[0])}`;
  const fa = versions.map((v) => faNum(v));
  return `نسخه‌های ${fa.slice(0, -1).join("، ")} و ${fa[fa.length - 1]}`;
}

/** The note of the record page on a record of an older version. */
export function upgradeNote(info: UpgradeInfo, editing: boolean, editsCurrent: boolean): string {
  const head = `این رکورد با نسخهٔ ${faNum(info.from)} فرم ثبت شده است؛ نسخهٔ فعلی ${faNum(info.to)} است.`;
  if (editing) return editsCurrent ? `${head} با ذخیره، رکورد به نسخهٔ فعلی منتقل می‌شود.` : head;
  return info.onEdit ? `${head} با ویرایش، رکورد به نسخهٔ فعلی منتقل می‌شود.` : head;
}

/** A save refused with 409: a newer version of the form was published meanwhile, or someone else changed the record. */
export const conflictText = (code: string | undefined) => code === VERSION_CHANGED
  ? "در این فاصله نسخهٔ تازه‌تری از فرم منتشر شده است. صفحه دوباره بارگذاری شود؟ (تغییرهای شما از بین می‌رود)"
  : "این رکورد را شخص دیگری در این فاصله تغییر داده است. نسخهٔ تازه بارگذاری شود؟ (تغییرهای شما از بین می‌رود)";
