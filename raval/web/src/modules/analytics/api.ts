// Types and calls of the analytics API (server: Modules/Analytics).
import { api } from "@/app/api";

export interface ProcessItem { id: string; key: string; name: string; currentVersion?: number }

export interface MiningNode { id: string; name: string; type: string; count: number; cases: number; meanHours?: number; medianHours?: number; p90Hours?: number; meanWaitHours?: number; reworkCases: number }
export interface MiningEdge { source: string; target: string; count: number; cases: number; meanHours?: number; medianHours?: number }
/** A case a path or a step stands for (its page: /instances/{id}). */
export interface CaseRef { id: string; number?: string | null }
/** A path; `examples`: its latest cases (at most ten). */
export interface Variant { rank: number; activities: string[]; labels: string[]; cases: number; share: number; meanHours?: number; medianHours?: number; examples?: CaseRef[] }
/** A step that holds cases up; `slowest`: the cases it held longest (at most ten). */
export interface Bottleneck { id: string; name: string; cases: number; meanWaitHours?: number; meanProcessingHours?: number; p90Hours?: number; timeShare: number; reason: string; slowest?: CaseRef[] }
export interface Handover { from: string; to: string; fromName: string; toName: string; count: number }

export interface Mining {
  process: { id: string; name: string; key: string };
  period: { from: string; to: string; label: string };
  truncated: boolean;
  versions: number;
  summary: { cases: number; completed: number; active: number; events: number; meanHours?: number; medianHours?: number; p90Hours?: number; from?: string; to?: string };
  nodes: MiningNode[];
  edges: MiningEdge[];
  variants: Variant[];
  rework: { cases: number; share: number; activities: { id: string; name: string; cases: number; extra: number }[]; selfLoops: MiningEdge[] };
  bottlenecks: Bottleneck[];
  conformance?: { available: boolean; fitness: number; conformingCases: number; cases: number; deviations: { source: string; target: string; count: number; cases: number }[]; notInModel: string[]; neverExecuted: string[] } | null;
  slowUnits: { activity: string; activityName: string; unit: string; unitName: string; count: number; meanHours: number; ratio: number }[];
  peopleHandovers: Handover[];
  unitHandovers: Handover[];
}

export interface ForecastPoint { key: string; label: string; value: number; lower80: number; upper80: number; lower95: number; upper95: number }
export interface Forecast {
  metric: string;
  metricLabel: string;
  grain: string;
  model: string;
  modelCode: string;
  parameters: { alpha: number; beta: number; gamma: number; phi: number; season: number };
  rmse: number;
  mape?: number | null;
  history: { key: string; label: string; value: number; fitted?: number | null }[];
  forecast: ForecastPoint[];
  /** The whole horizon's total and its intervals (not the sum of the steps' bounds). */
  total: { value: number; lower80: number; upper80: number; lower95: number; upper95: number };
  summary: string;
}

export interface TaskRisk {
  taskId: string;
  level: "breached" | "high" | "medium" | "low" | "none";
  levelLabel: string;
  risk?: number | null;
  elapsedHours: number;
  budgetHours?: number | null;
  expectedRemainingHours?: number | null;
  expectedFinish?: string | null;
  dueAt?: string | null;
  basis: string;
  samples?: number | null;
  processName?: string;
  step?: string;
  assigneeId?: string;
  /** the case: its id and number */
  instanceId: string;
  number?: string | null;
  /** who holds the task (none for a task waiting in a queue) */
  holderName?: string | null;
}

export interface Workload {
  people: { assigneeId: string; open: number; overdue: number; avgAgeHours?: number; completed30: number; medianHours30?: number; name?: string; unitId?: string; unitName?: string }[];
  units: { unitId: string; name: string; open: number; overdue: number; people: number; completed30: number }[];
  queues: { kind: string; id: string; name: string; open: number }[];
  balance: { openTasks: number; people: number; median: number; max: number; cv: number; imbalanced: boolean };
}

export interface Anomaly { metric: string; metricLabel: string; day: string; dayLabel: string; value: number; baseline: number; z: number; direction: "up" | "down"; severity: "warning" | "critical"; text: string }

export interface Insight {
  id: string;
  kind: string;
  scope: { processId?: string; processName?: string; formId?: string; dataset?: string; formName?: string };
  title: string;
  body?: string;
  data?: any;
  severity: "info" | "warning" | "critical";
  createdAt: string;
  validUntil?: string;
}

export const analyticsApi = {
  processes: () => api.get<ProcessItem[]>("/analytics/processes"),
  mining: (id: string, preset: string) => api.get<Mining>(`/analytics/processes/${id}/mining`, { preset }),
  forecast: (metric: string, grain: string, processId?: string, horizon?: number) => api.get<Forecast>("/analytics/forecast", { metric, grain, processId, horizon }),
  openRisks: (processId?: string, limit = 200) => api.get<TaskRisk[]>("/analytics/sla-risk/open", { processId, limit }),
  slaRisk: (taskIds: string[]) => api.get<TaskRisk[]>("/analytics/sla-risk", { taskIds: taskIds.join(",") }),
  workload: (processId?: string) => api.get<Workload>("/analytics/workload", { processId }),
  anomalies: (processId?: string, days = 30) => api.get<Anomaly[]>("/analytics/anomalies", { processId, days }),
  insights: (limit = 20, processId?: string) => api.get<Insight[]>("/analytics/insights", { limit, processId }),
  dismiss: (id: string) => api.post(`/analytics/insights/${id}/dismiss`),
  runInsights: () => api.post("/analytics/insights/run"),
};
