// Types and calls of /api/automation (server: Modules/Automation/AutomationEndpoints.cs).
import { api } from "@/app/api";
import type { Condition } from "@/lib/conditions";

export type TriggerType = "record.created" | "record.updated" | "record.status" | "record.commented" | "schedule" | "manual";
export type ActionType = "setField" | "notify" | "comment" | "startProcess" | "createRecord" | "webhook" | "setOwner";
export type SourceMode = "value" | "template" | "expression" | "field";
export type RunStatus = "queued" | "running" | "ok" | "skipped" | "failed";

export interface Schedule {
  frequency: "daily" | "weekly";
  /** Tehran time "HH:mm" */
  time: string;
  /** 0 = Saturday … 6 = Friday */
  weekdays: number[];
}

export interface Trigger {
  type: TriggerType;
  /** record.updated: only when one of these changed (empty = any field) */
  fields?: string[];
  /** record.status: "$status" or a select/radio field */
  field?: string;
  from?: string[];
  to?: string[];
  schedule?: Schedule;
  /** manual: the button's text */
  label?: string | null;
}

export interface PrincipalValue {
  type: string;
  id: string;
  name?: string;
}

/** Where a value comes from: a fixed value, a {{template}}, an expression or a field / system value. */
export interface ValueSource {
  mode?: SourceMode;
  value?: unknown;
  template?: string;
  expression?: string;
  source?: string;
}

export interface Mapping extends ValueSource {
  target: string;
}

export interface RuleAction extends ValueSource {
  id?: string;
  type: ActionType;
  // setField
  field?: string;
  // notify
  users?: PrincipalValue[];
  groups?: PrincipalValue[];
  fields?: string[] | null;
  special?: string[];
  title?: string;
  body?: string;
  // startProcess
  processKey?: string;
  processName?: string;
  businessKey?: string | null;
  mapping?: Mapping[];
  // createRecord
  formId?: string;
  formKey?: string;
  formTitle?: string;
  // webhook
  url?: string;
  headers?: Record<string, string>;
  secretHeader?: { name: string; value: string } | null;
  includePrevious?: boolean;
  // setOwner ("source" is shared with ValueSource: field | user | creator | actor)
  user?: PrincipalValue | null;
}

export interface Rule {
  id?: string;
  workspaceId: string;
  formId?: string | null;
  formTitle?: string | null;
  name: string;
  description?: string | null;
  enabled: boolean;
  trigger: Trigger;
  condition: Condition | null;
  /** RQL condition text (optional): applied together with `condition` (AND), compiled by the server at every run */
  conditionText?: string | null;
  actions: RuleAction[];
  runAs: "owner" | "system";
  rateLimit: number;
  version?: number;
  ownerId?: string;
  ownerName?: string | null;
  nextRunAt?: string | null;
  lastError?: string | null;
  lastErrorAt?: string | null;
  permissions?: { manage: boolean; viewRuns: boolean };
  /** the actions after this transition of the form's workflow: changed in the form designer only (read-only here) */
  workflowTransition?: string | null;
}

export interface RuleStats {
  lastStatus?: RunStatus;
  lastAt?: string;
  failures?: number;
  runs24h?: number;
}

export interface RuleSummary {
  id: string;
  name: string;
  description?: string | null;
  formId?: string | null;
  formTitle?: string | null;
  enabled: boolean;
  triggerType: TriggerType;
  triggerLabel: string;
  schedule?: string | null;
  actions: ActionType[];
  runAs: "owner" | "system";
  ownerName?: string | null;
  nextRunAt?: string | null;
  lastError?: string | null;
  lastErrorAt?: string | null;
  updatedAt: string;
  stats: RuleStats | null;
  permissions: { manage: boolean; viewRuns: boolean };
  /** kept by the form's workflow (the actions after this transition): read-only, changed in the form designer */
  workflowTransition?: string | null;
}

export interface ActionLog {
  id?: string;
  type: ActionType;
  status: "ok" | "failed" | "notRun" | "rolledBack";
  message?: string | null;
  preview?: Record<string, any> | null;
  recordId?: string;
  formId?: string;
  recordNumber?: string | null;
  recordTitle?: string | null;
}

export interface RunItem {
  id: string;
  ruleId: string;
  ruleName: string;
  formId?: string;
  formTitle?: string;
  recordId?: string;
  recordNumber?: string | null;
  recordTitle?: string | null;
  recordDeleted?: boolean;
  trigger: TriggerType;
  triggerLabel?: string;
  actorName?: string | null;
  depth: number;
  status: RunStatus;
  skipCode?: string | null;
  error?: string | null;
  actions: ActionLog[];
  createdAt: string;
  startedAt?: string | null;
  finishedAt?: string | null;
  durationMs?: number | null;
  aboutRecord?: boolean;
}

export interface RunPage {
  items: RunItem[];
  total: number;
  page: number;
  pageSize: number;
}

export interface RunFilter {
  workspaceId?: string;
  ruleId?: string;
  formId?: string;
  recordId?: string;
  status?: string;
  from?: string;
  to?: string;
  page?: number;
  pageSize?: number;
}

export interface DryRunResult {
  valid: boolean;
  errors?: Record<string, string[]>;
  record?: { id: string; number?: string | null; title?: string | null; formTitle?: string };
  event?: string;
  triggerMatched?: boolean | null;
  conditionMet?: boolean;
  wouldRun?: boolean;
  error?: string | null;
  actions?: ActionLog[];
}

export interface Meta {
  enabled: boolean;
  maxDepth: number;
  defaultRateLimit: number;
  allowedHosts: string[];
  canRunAsSystem: boolean;
  triggers: Record<string, string>;
  actions: Record<string, string>;
  placeholders: string[];
  sources: string[];
}

export interface ManualButton {
  id: string;
  name: string;
  description?: string | null;
  label: string;
}

/** A field of a form as /api/forms/{id}/fields returns it. */
export interface FieldInfo {
  key: string;
  label: string;
  type: string;
  sensitive: boolean;
  system: boolean;
  filterable: boolean;
  options?: { value: string; label: string }[] | null;
}

export interface FormBrief {
  id: string;
  key: string;
  title: string;
  kind: string;
  currentVersion?: number | null;
  permissions: string[];
}

export interface ProcessBrief {
  id: string;
  key: string;
  name: string;
  workspaceId: string;
}

export interface RecordBrief {
  id: string;
  number?: string | null;
  title?: string | null;
}

const clean = <T,>(v: T): T => JSON.parse(JSON.stringify(v));

export const automationApi = {
  meta: (workspaceId?: string, formId?: string | null) => api.get<Meta>("/automation/meta", { workspaceId, formId: formId || undefined }),
  rules: (workspaceId: string, formId?: string) => api.get<RuleSummary[]>("/automation/rules", { workspaceId, formId }),
  rule: (id: string) => api.get<Rule>(`/automation/rules/${id}`),
  create: (rule: Rule) => api.post<{ id: string }>("/automation/rules", clean(rule)),
  update: (id: string, rule: Rule) => api.put<{ version: number }>(`/automation/rules/${id}`, clean(rule)),
  setEnabled: (id: string, enabled: boolean) => api.post(`/automation/rules/${id}/enabled`, { enabled }),
  remove: (id: string) => api.del(`/automation/rules/${id}`),
  validate: (rule: Rule, ruleId?: string) =>
    api.post<{ valid: boolean; errors: Record<string, string[]> }>("/automation/rules/validate", { rule: clean(rule), ruleId }),
  dryRun: (rule: Rule, recordId: string, ruleId?: string) => api.post<DryRunResult>("/automation/dry-run", { rule: clean(rule), ruleId, recordId }),
  runs: (f: RunFilter) => api.get<RunPage>("/automation/runs", { ...f }),
  run: (id: string) => api.get<RunItem>(`/automation/runs/${id}`),
  recordRuns: (recordId: string) => api.get<RunItem[]>(`/automation/records/${recordId}/runs`),
  manual: (recordId: string) => api.get<ManualButton[]>(`/automation/records/${recordId}/manual`),
  trigger: (ruleId: string, recordId: string) => api.post<{ runId: string; queued: boolean }>(`/automation/rules/${ruleId}/run`, { recordId }),
  // what the builder reads from other modules (their public endpoints)
  forms: (workspaceId: string) => api.get<FormBrief[]>("/forms", { workspaceId }),
  fields: (formId: string) => api.get<FieldInfo[]>(`/forms/${formId}/fields`),
  processes: () => api.get<ProcessBrief[]>("/processes/startable"),
  records: (formId: string, q?: string) =>
    api.post<{ items: RecordBrief[]; total: number }>(`/forms/${formId}/records/query`, { q: q || undefined, page: 1, pageSize: 20 }),
};
