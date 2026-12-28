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

/**
 * The predicted SLA-breach risk of an open task (the analytics module's prediction, under the person's scope): the level,
 * the probability of missing the due time, the probable finish and what the prediction rests on — the history of the same
 * step or of the process, the share of the working budget spent ("heuristic"), "overdue", or "none" without a due time.
 */
export interface TaskRiskTag {
  level: "low" | "medium" | "high" | "breached" | "none";
  levelLabel: string;
  risk?: number | null;
  expectedFinish?: string | null;
  dueAt?: string | null;
  basis: "step" | "process" | "heuristic" | "overdue" | "none" | string;
  /** the history's size (monitors only) */
  samples?: number | null;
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
  /** the step's outcomes (bulk completion offers those the selected tasks share) */
  outcomes?: Outcome[] | null;
  /** the SLA-breach risk of an open task of the current and group folders (absent when it cannot be read) */
  risk?: TaskRiskTag | null;
}

/** An incident of a case the person monitors (GET /api/incidents); canManage: they may retry it or cancel its case;
 *  subject: they would, but an open step of the case is about them, so its managers are others until the step is done. */
export interface IncidentItem {
  id: string;
  instanceId: string;
  nodeId?: string | null;
  nodeName?: string | null;
  kind: string;
  error: string;
  attempts: number;
  createdAt: string;
  resolvedAt?: string | null;
  resolvedByName?: string | null;
  number?: string | null;
  title?: string | null;
  instanceStatus: string;
  processId: string;
  processName: string;
  canManage: boolean;
  subject?: boolean;
}

/** The incidents list, with what its filters offer (the person's open incidents; the steps of the chosen process). */
export interface IncidentList {
  items: IncidentItem[];
  total: number;
  /** Why a row marked subject is not the person's to retry or cancel. */
  managedByOthers?: string;
  page: number;
  pageSize: number;
  facets: {
    processes: { id: string; name: string; count: number }[];
    nodes: { nodeId: string; nodeName?: string | null; count: number }[];
    kinds: { kind: string; count: number }[];
  };
}

/** What a bulk retry or cancel did to each incident. */
export interface IncidentBulkResult {
  results: { incidentId: string; ok: boolean; error?: string | null; code?: string | null }[];
  done: number;
  failed: number;
}

/** A case of the follow-up folder; recallTaskId is a forward of mine its receiver has not opened, acted on or claimed yet,
 *  nor read or written in its case. */
export interface FollowUpItem {
  instanceId: string;
  number?: string;
  title?: string;
  processName: string;
  status: string;
  slaStatus: string;
  dueAt?: string;
  startedAt: string;
  endReason?: string;
  currentSteps?: string;
  currentAssignees?: string;
  recallTaskId?: string | null;
}

/** What happened to each task of a bulk action (/api/tasks/bulk). */
export interface BulkResult {
  results: { taskId: string; ok: boolean; error?: string | null; code?: string | null }[];
  done: number;
  failed: number;
}

/** An initial («پاراف») or signature («امضا») over the seal of the case data the person read (HMAC-SHA-256 keyed by the server). */
export interface CaseSignature {
  id: string;
  action: "paraf" | "sign";
  at: string;
  note?: string | null;
  seal: string;
  method?: "password" | "code" | "recovery_code" | null;
  bulk: boolean;
  step?: string | null;
  actorName?: string | null;
  onBehalfOfName?: string | null;
}

/** The printable case file (/api/instances/{id}/print): opening it is audited as a printout. */
export interface CaseFile {
  instance: {
    id: string; number?: string; title?: string; status: string; businessKey?: string; startedAt: string; endedAt?: string; endReason?: string;
    dueAt?: string; slaStatus: string; initiatorName?: string | null; process: { id: string; key: string; name: string };
  };
  form: null | {
    taskId: string; taskName: string; formId?: string; version?: number; schema?: FormSchema | null; fieldStates?: FieldStates | null; data: Record<string, any>;
  };
  /** Monitors only, when no step of the case has a form: the case data as they may read it. */
  variables?: Record<string, any> | null;
  tasks: {
    id: string; name: string; kind: string; status: string; nodeId: string; createdAt: string; completedAt?: string; dueAt?: string; slaStatus: string;
    outcome?: string; outcomeLabel?: string | null; comment?: string; assigneeName?: string; completedByName?: string; onBehalfOfName?: string;
  }[];
  history: TimelineEntry[];
  signatures: CaseSignature[];
  attachments: Attachment[];
  printedBy?: string | null;
  printedAt: string;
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
    | "complete" | "claim" | "unclaim" | "forward" | "cc" | "delegate" | "returnPrevious" | "returnInitiator" | "returnStep"
    | "requestInfo" | "cancelInfo" | "saveDraft" | "comment" | "attach" | "reassign" | "paraf" | "sign" | "recall",
    boolean
  >;
  makerChecker?: string | null;
  /** Why the person, who would manage the case, does not: an open step of it is about them (until it is done). */
  managedByOthers?: string | null;
  canAct: boolean;
  /** The SLA-breach risk of the open task (null when it is not open or cannot be read). */
  risk?: TaskRiskTag | null;
  /** The seal of the case data the holder reads on this page (their unsent draft aside; HMAC-SHA-256 keyed by the server,
   *  so it gives nothing away to people who read a value masked): initials and signatures carry it. */
  seal?: string | null;
  /** How a signature is confirmed: the one-time code of the person's two-step sign-in, else their password. */
  signWith?: "password" | "code" | null;
  /** Earlier completed steps of the case's path the task may be returned to, newest first. */
  returnSteps?: { nodeId: string; name: string; byName?: string | null; completedAt: string }[];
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
  /** subject: an open step of the case is about the person, so they manage neither it nor its permissions until it is done. */
  rights: { view: boolean; monitor: boolean; manage: boolean; participant: boolean; managePermissions: boolean; subject?: boolean };
  /** Why (subject): shown on the case page. */
  managedByOthers?: string | null;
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
  /** The minutes («صورتجلسه») of the case's committee steps. */
  minutes?: { id: string; nodeId: string; title: string; approved: boolean; outcome: string; reason: string; decidedAt: string }[];
}

/** A committee's minutes: the rule, every member's vote and comment, and the decision (GET /instances/{id}/minutes/{mid}). */
export interface CommitteeMinutes {
  id: string;
  nodeId: string;
  title: string;
  approved: boolean;
  outcome: string;
  reason: string;
  startedAt?: string | null;
  decidedAt: string;
  rules: {
    members: number; needed: number; quorum?: number | null; chair?: string | null; chairName?: string | null; chairMustApprove: boolean;
    vetoOutcome?: string | null; vetoLabel?: string | null; approveLabel?: string | null; rejectLabel?: string | null;
  };
  votes: {
    index: number; memberName: string; chair: boolean; outcome?: string | null; outcomeLabel?: string | null; comment?: string | null; at?: string | null;
    byName?: string | null; onBehalfOfName?: string | null;
    /** false: a second vote of the same person (one person, one vote), shown but not counted. */
    counted?: boolean | null;
  }[];
  instance: { id: string; number?: string | null; title?: string | null; processName: string };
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
    api.get<{
      roles: any[]; decisions: any[]; processes: any[]; unitKinds: { kind: string }[]; connections?: ConnectionRef[];
      skills?: { id: string; code: string; name: string; category?: string | null }[];
    }>("/processes/reference", { workspaceId }),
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
