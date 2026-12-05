// API of the process module (/api/processes, /api/instances, /api/tasks, /api/kartable, /api/decisions).
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useCallback } from "react";
import { api, type Paged } from "@/app/api";
import { useLiveEvent } from "@/app/live";
import type { FieldStates, FormSchema } from "@/components/forms/schema";
import { kartableRefresh, type KartablePush } from "./live";

export interface LintIssue {
  severity: "error" | "warning";
  code: string;
  message: string;
  elementId?: string;
}

export interface ProcessSummary {
  id: string;
  workspaceId: string;
  securableId: string;
  key: string;
  name: string;
  description?: string;
  category?: string;
  icon?: string;
  status: "draft" | "published" | "archived";
  currentVersion?: number;
  updatedAt: string;
  permissions: string[];
  activeInstances?: number | null;
}

export interface ProcessDetail extends ProcessSummary {
  settings: Record<string, any>;
  createdAt: string;
  draftUpdatedAt?: string;
  draftXml?: string | null;
  versions: { version: number; publishedAt: string; note?: string; publishedByName?: string; activeInstances: number }[];
}

export interface Outcome {
  key: string;
  label: string;
  type?: "positive" | "negative" | "neutral";
  requireComment?: boolean;
}

export interface TaskListItem {
  id: string;
  name: string;
  kind: string;
  status: string;
  priority: number;
  dueAt?: string;
  slaStatus: string;
  createdAt: string;
  claimedAt?: string;
  completedAt?: string;
  outcome?: string;
  /** the outcome's label, when the server knows it (the step's outcomes or the engine's own) */
  outcomeLabel?: string | null;
  assigneeId?: string;
  assigneeName?: string;
  delegatedFromName?: string;
  actingFor?: string;
  instanceId: string;
  processId: string;
  processName: string;
  number?: string;
  title?: string;
  initiatorName?: string;
  claimable: boolean;
  returned: boolean;
  hasDraft: boolean;
  escalationLevel: number;
}

export interface TimelineEntry {
  type: "activity" | "action" | "comment";
  key: string;
  at: string;
  endedAt?: string;
  nodeId?: string;
  nodeType?: string;
  nodeName?: string;
  outcome?: string;
  outcomeLabel?: string | null;
  action?: string;
  note?: string;
  data?: any;
  /** A business rule task or DMN service task: the table it decided with, at which version, and the rules that matched. */
  decision?: DecisionRecord | null;
  taskId?: string;
  taskName?: string;
  actorName?: string;
  targetName?: string;
  onBehalfOfName?: string;
}

export interface Attachment {
  id: string;
  blobId: string;
  name: string;
  createdAt: string;
  taskId?: string;
  uploadedByName?: string;
  size: number;
  contentType: string;
}

export interface TaskDetail {
  task: {
    id: string;
    name: string;
    description?: string;
    kind: string;
    status: string;
    priority: number;
    dueAt?: string;
    warnAt?: string;
    slaStatus: string;
    createdAt: string;
    claimedAt?: string;
    completedAt?: string;
    outcome?: string;
    outcomeLabel?: string | null;
    comment?: string;
    nodeId: string;
    nodeType?: string;
    assigneeId?: string;
    delegatedFrom?: string;
    escalationLevel: number;
    returnInfo?: { by?: string; byName?: string; reason?: string; from?: string; at?: string; resubmitted?: boolean } | null;
    pausedAt?: string;
    approval: boolean;
    outcomes: Outcome[];
    note?: string;
    actingFor?: string | null;
    names?: { assignee?: string; delegatedFrom?: string; completedBy?: string; onBehalfOf?: string; initiator?: string };
    candidates: { type: string; id: string; name: string }[];
  };
  instance: {
    id: string;
    number?: string;
    title?: string;
    status: string;
    businessKey?: string;
    startedAt: string;
    dueAt?: string;
    slaStatus: string;
    initiatorId?: string;
    process: { id: string; key: string; name: string };
  };
  form: null | {
    formId?: string;
    formKey: string;
    version?: number;
    mode: string;
    schema?: FormSchema | null;
    fieldStates?: FieldStates | null;
    data: Record<string, any>;
    recordId?: string;
    readOnly: boolean;
    available: boolean;
  };
  actions: Record<
    | "complete" | "claim" | "unclaim" | "forward" | "cc" | "delegate" | "returnPrevious" | "returnInitiator"
    | "requestInfo" | "cancelInfo" | "saveDraft" | "comment" | "attach" | "reassign",
    boolean
  >;
  makerChecker?: string | null;
  canAct: boolean;
  infoRequests: { id: string; status: string; question?: string; createdAt: string; completedAt?: string; answer?: string; assigneeName?: string }[];
  history: TimelineEntry[];
  attachments: Attachment[];
}

export interface InstanceDetail {
  instance: {
    id: string;
    number?: string;
    title?: string;
    status: string;
    businessKey?: string;
    startedAt: string;
    endedAt?: string;
    endReason?: string;
    dueAt?: string;
    slaStatus: string;
    suspendedAt?: string;
    initiatorId?: string;
    initiatorName?: string;
    recordId?: string;
    securableId?: string;
    currentNodes: string[];
    version: number;
    process: { id: string; key: string; name: string; securableId: string; currentVersion?: number };
  };
  rights: { view: boolean; monitor: boolean; manage: boolean; participant: boolean; managePermissions: boolean };
  xml: string;
  activeNodes: string[];
  completedNodes: string[];
  incidentNodes: string[];
  /** Monitors only: the case data as the case's forms let them read it (hidden fields left out, sensitive ones masked). */
  variables?: Record<string, any> | null;
  /** The variables they read masked: never edited or removed from here (the value shown is not the value). */
  maskedVariables?: string[] | null;
  tokens?: any[] | null;
  tasks: {
    id: string; name: string; kind: string; status: string; nodeId: string; createdAt: string; completedAt?: string; dueAt?: string;
    slaStatus: string; outcome?: string; outcomeLabel?: string | null; assigneeName?: string; completedByName?: string; onBehalfOfName?: string;
  }[];
  timers: { id: string; nodeId: string; kind: string; dueAt: string; status: string }[];
  incidents?: { id: string; nodeId?: string; error: string; kind?: string; createdAt: string; resolvedAt?: string; attempts: number; resolvedByName?: string }[] | null;
  children: { id: string; number?: string; status: string; startedAt: string; processName: string }[];
  parent?: { id: string; number?: string; processName: string } | null;
  versions: number[];
  timeline: TimelineEntry[];
  attachments: Attachment[];
}

export interface KartableCounts {
  counts: { current: number; overdue: number; unseen: number; group: number; followup: number; cc: number; drafts: number };
  queues: { key: string; type: string; name: string; count: number }[];
  delegations: number;
}

export interface DecisionDefinition {
  hitPolicy: string;
  aggregation?: string | null;
  inputs: { id: string; label?: string; expression: string; type?: string }[];
  outputs: { id: string; label?: string; name: string; type?: string; values?: string[] | null }[];
  rules: { id?: string; inputs: string[]; outputs: string[]; annotation?: string }[];
}

/** What a step recorded about its decision: the table, the version the case's process version decides with (pinned
 * when that version was published), the hit policy and the matched rules numbered from 1 — never inputs or outputs. */
export interface DecisionRecord { key: string; id: string; name: string; version: number; hitPolicy: string; matchedRules: number[] }

/** A process version that decides with a table, and with which of the table's versions. */
export interface DecisionUse { processId: string; processName: string; processVersion: number; decisionVersion: number; current: boolean }

/** What stands for a stored secret in a connection's answer: sent back unchanged, it keeps the stored one. */
export const SECRET_MASK = "••••••••";

/** A named connection of service tasks as people see it: the names of its secrets, never their values. */
export interface ProcessConnection {
  id: string;
  securableId: string;
  name: string;
  title: string;
  description?: string | null;
  baseUrl: string;
  authType: "none" | "basic" | "bearer";
  username?: string | null;
  password?: string | null;
  token?: string | null;
  headers: { name: string; value: string }[];
  values: { name: string; value: string }[];
  certificate?: { subject: string; issuer: string; thumbprint: string; notAfter: string } | null;
  serverThumbprint?: string | null;
  createdAt: string;
  updatedAt: string;
  canManage: boolean;
  canUse: boolean;
  /** For integration administrators: the processes whose draft or versions call through it. */
  usedBy?: { processId: string; name: string; draft: boolean; versions: number[] }[];
}

/** A connection a designer may put in a model (the properties panel's picker). */
export interface ConnectionRef { name: string; title: string; baseUrl: string; values: string[] }

export const processApi = {
  list: (workspaceId?: string) => api.get<ProcessSummary[]>("/processes", { workspaceId }),
  startable: () => api.get<{ id: string; key: string; name: string; description?: string; category?: string; workspaceId: string }[]>("/processes/startable"),
  get: (id: string) => api.get<ProcessDetail>(`/processes/${id}`),
  /** The properties panel's pickers; a model's decision tables are those of its workspace. */
  reference: (workspaceId?: string) =>
    api.get<{ roles: any[]; decisions: any[]; processes: any[]; unitKinds: { kind: string }[]; connections?: ConnectionRef[] }>("/processes/reference", { workspaceId }),
  formFields: (key: string, version?: number) =>
    api.get<{ available: boolean; formId?: string; title?: string; version?: number; fields: { key: string; label: string; type: string; sensitive: boolean; options: { value: string; label: string }[] }[] }>(
      `/processes/forms/${encodeURIComponent(key)}/fields`, { version }),
};

export function useKartableCounts() {
  return useQuery({ queryKey: ["kartable", "counts"], queryFn: () => api.get<KartableCounts>("/kartable/counts"), refetchInterval: 60_000 });
}

export function useKartable(folder: string, params: Record<string, any>) {
  return useQuery({
    queryKey: ["kartable", "list", folder, params],
    queryFn: () => api.get<Paged<any>>("/kartable", { folder, ...params }),
    refetchInterval: 90_000,
  });
}

/** Refreshes the kartable (and the open task/instance pages the push names) when the server says it changed —
 * coalesced to at most one refresh per few seconds (see live.ts). */
export function useKartableLive() {
  const qc = useQueryClient();
  const handler = useCallback((data?: KartablePush) => kartableRefresh(qc)(data), [qc]);
  useLiveEvent("kartable.changed", handler);
}

export function useReference(workspaceId?: string) {
  return useQuery({ queryKey: ["process-reference", workspaceId ?? "all"], queryFn: () => processApi.reference(workspaceId), staleTime: 120_000 });
}
