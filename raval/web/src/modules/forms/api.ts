// Types and hooks of /api/forms (server: Modules/Forms/FormEndpoints.cs).
import { useQuery } from "@tanstack/react-query";
import { api, ApiError } from "@/app/api";
import type { Condition } from "@/lib/conditions";
import type { FieldDef } from "@/components/ConditionBuilder";
import type { FieldStates, FormSchema } from "@/components/forms/schema";
import type { FormErrors } from "@/components/forms/FormRenderer";
import type { BoardOptions, CalendarOptions, LayoutKind, TimelineOptions } from "./views/types";
import type { UpgradeInfo } from "./upgrade/upgrade";
import type { RecordWorkflowInfo } from "./workflow/model";

export interface FormSummary {
  id: string;
  key: string;
  title: string;
  description?: string;
  icon?: string;
  kind: "form" | "list";
  status: "draft" | "published" | "archived";
  currentVersion?: number | null;
  workspaceId: string;
  workspaceName?: string;
  securableId: string;
  createdAt: string;
  updatedAt: string;
  permissions: string[];
  /** The form's workspace is archived: the form and its records are read-only until it is restored. */
  workspaceArchived?: boolean;
  /** The person adds records on the form's own page («ثبت»), as its fill page decides: not on a case form, whose records
   *  come only through its process, nor in an archived workspace (the server's FormStore.Submittable). */
  canSubmit?: boolean;
}

export interface FormDetail {
  form: FormSummary;
  draftSchema?: FormSchema | null;
  draftRev?: number | null;
  schema?: FormSchema | null;
  settings: Record<string, any>;
  versions: number;
  draftChanged: boolean;
}

export interface RecordItem {
  id: string;
  formId: string;
  formVersion: number;
  number?: string | null;
  title?: string | null;
  status: "draft" | "submitted" | "archived";
  version: number;
  data: Record<string, any>;
  ownerId?: string;
  ownerName?: string;
  createdBy?: string;
  createdByName?: string;
  createdAt: string;
  updatedBy?: string;
  updatedByName?: string;
  updatedAt: string;
  submittedAt?: string | null;
  /** when the workflow status last entered the «انجام‌شده» category ($resolvedAt) */
  resolvedAt?: string | null;
  deletedAt?: string | null;
  processInstanceId?: string | null;
  securableId?: string | null;
  uniquePermissions: boolean;
  masked?: string[];
}

export interface ViewDefinition {
  /** table (views saved before layouts existed have none), board, calendar or timeline: ./views */
  layout?: LayoutKind;
  columns: string[];
  filter: Condition | null;
  /** the advanced search's RQL text, run for the reader at every query */
  rql?: string | null;
  sort: { field: string; dir: "asc" | "desc" }[];
  groupBy: string | null;
  pageSize: number;
  board?: BoardOptions | null;
  calendar?: CalendarOptions | null;
  timeline?: TimelineOptions | null;
}

export interface SavedView {
  id: string;
  name: string;
  shared: boolean;
  ownerId?: string | null;
  definition: ViewDefinition;
  isDefault: boolean;
  createdAt: string;
}

export interface RecordList {
  items: RecordItem[];
  total: number;
  page: number;
  pageSize: number;
  view?: SavedView | null;
  groups?: { value: string | null; label: string; count: number }[];
  groupBy?: string;
}

export interface RecordView {
  record: RecordItem;
  /** archived: the record's workspace is archived, read-only until it is restored */
  form: { id: string; key: string; title: string; kind: string; securableId: string; currentVersion?: number; archived?: boolean };
  schema: FormSchema;
  masked: string[];
  fieldAccess: FieldStates;
  permissions: {
    edit: boolean; delete: boolean; restore: boolean; comment: boolean; history: boolean; share: boolean;
    managePermissions: boolean; export: boolean; viewSensitive: boolean; design: boolean;
    /** reads the record through its permissions (not only as its submitter): reads, and with comment writes, internal comments */
    internalComments?: boolean;
    /** attaches files to the record (what a comment needs, or editing it) */
    attach?: boolean;
  };
  /** the record's version is older than the form's current one: whether the person may move it, and whether an edit does */
  upgrade?: UpgradeInfo | null;
  /** the form's workflow: the record's status and the transitions the person may take now (null: the form has none) */
  workflow?: RecordWorkflowInfo | null;
  /** a case's record: why the person, who would change it outside the case's steps, does not (an open step of the case is
   *  about them; its managers are others until the step is done) */
  managedByOthers?: string | null;
}

export interface FieldInfo {
  key: string;
  label: string;
  type: string;
  sensitive: boolean;
  system: boolean;
  filterable: boolean;
  options?: { value: string; label: string }[] | null;
}

export interface LintIssue { severity: "error" | "warning"; key?: string | null; message: string }

/** The permission codes that change a form or its records: none applies in a form of an archived workspace (read-only
 * until the workspace is restored; the server refuses such writes with 409 workspace_archived). */
const WRITE_CODES = new Set(["add", "edit", "delete", "comment", "manage_lists"]);

export const can = (form: { permissions: string[]; workspaceArchived?: boolean } | undefined, code: string) =>
  !!form?.permissions.includes(code) && !(form.workspaceArchived && WRITE_CODES.has(code));

export const useFormDetail = (id?: string) =>
  useQuery({ queryKey: ["form", id], queryFn: () => api.get<FormDetail>(`/forms/${id}`), enabled: !!id });

export const useFormFields = (id?: string) =>
  useQuery({ queryKey: ["form-fields", id], queryFn: () => api.get<FieldInfo[]>(`/forms/${id}/fields`), enabled: !!id });

export const useViews = (id?: string) =>
  useQuery({ queryKey: ["form-views", id], queryFn: () => api.get<SavedView[]>(`/forms/${id}/views`), enabled: !!id });

/** Fields as ConditionBuilder wants them (filters, row filters of permissions). */
export function conditionFields(fields: FieldInfo[] | undefined, onlyFilterable = true): FieldDef[] {
  return (fields ?? [])
    .filter((f) => !onlyFilterable || f.filterable)
    .filter((f) => !["grid", "files", "file", "image", "signature", "html", "divider"].includes(f.type))
    .map((f) => ({
      key: f.key,
      label: f.system ? `${f.label} (سامانه)` : f.label,
      type: ["number", "currency", "percent", "rating", "slider"].includes(f.type) ? "number"
        : ["date", "datetime"].includes(f.type) ? "date"
        : ["checkbox", "switch"].includes(f.type) ? "bool"
        : f.options ? "select" : "text",
      options: f.options ?? undefined,
    }));
}

/** Field errors of a 422 answer (first message of each key). */
export function fieldErrors(e: unknown): FormErrors | null {
  if (!(e instanceof ApiError) || !e.errors) return null;
  const out: FormErrors = {};
  for (const [k, v] of Object.entries(e.errors)) out[k] = Array.isArray(v) ? v[0] : String(v);
  return out;
}

/** Every file referenced by a record (file fields and grid cells). */
export function recordFiles(schema: FormSchema, data: Record<string, any>): { field: string; id: string; name: string; size?: number }[] {
  const out: { field: string; id: string; name: string; size?: number }[] = [];
  const add = (label: string, v: any) => {
    const list = Array.isArray(v) ? v : v ? [v] : [];
    for (const x of list) if (x && typeof x === "object" && x.id) out.push({ field: label, id: x.id, name: x.name, size: x.size });
  };
  const walk = (comps: any[]) => {
    for (const c of comps ?? []) {
      if (c.type === "section") walk(c.components);
      else if (c.type === "columns") c.columns?.forEach((col: any) => walk(col.components));
      else if (c.type === "tabs") c.tabs?.forEach((t: any) => walk(t.components));
      else if (["file", "files", "image", "signature"].includes(c.type)) add(c.label, data[c.key]);
      else if (c.type === "grid" && Array.isArray(data[c.key]))
        for (const col of c.components ?? []) if (["file", "files", "image", "signature"].includes(col.type)) for (const row of data[c.key]) add(`${c.label} — ${col.label}`, row?.[col.key]);
    }
  };
  walk(schema.components);
  return out;
}
