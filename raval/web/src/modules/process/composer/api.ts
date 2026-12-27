// The composer's API (docs/spec/COMPOSER.md §6): a whole process — forms, steps, who does each — from a Persian description.
import { api } from "@/app/api";

export type CompositionStatus = "queued" | "running" | "questions" | "ready" | "failed" | "committed" | "cancelled";

export interface ComposerIssue { severity: "error" | "warning" | "info"; message: string; ref?: string | null; code?: string | null }
export interface QuestionOption { value: string; label: string; detail?: string | null }
export interface ComposerQuestion {
  id: string; kind: string; text: string; options: QuestionOption[]; allowText: boolean; about?: string | null; required: boolean;
  answer?: string | null; answered?: boolean;
}
export interface ComposedField {
  key: string; label: string; type: string; typeLabel: string; required: boolean; sensitive: boolean; options: string[]; step?: string | null;
  /** What is set on it, in words: limits, a first value, a formula, what it is held to (missing in drafts of an older server). */
  settings?: string[];
  reusedFromForm?: string | null; reusedFromKey?: string | null;
}
export interface ComposedForm {
  ref: string; title: string; role: "case" | "step"; status: "new" | "existing"; key: string; existingFormId?: string | null;
  existingVersion?: number | null; fields: ComposedField[];
}
export interface ComposedStep {
  id: string; nodeId: string; name: string; kind: string; kindLabel: string; parentId?: string | null; branch?: string | null;
  actor?: string | null; actorResolved: boolean; formRef?: string | null; formMode?: string | null;
  editable: string[]; required: string[]; readOnly: string[]; hidden: string[]; due?: string | null; late?: string[] | null; condition?: string | null; expression?: string | null;
  /** The person's own words the step comes from, beside it for whoever checks the draft. */
  said?: string | null;
}
export interface SimilarProcess { id: string; key: string; name: string; score: number; canReplaceDraft: boolean }
export interface Composition {
  name: string; summary?: string | null; category?: string | null; processKey: string; xml: string; forms: ComposedForm[]; steps: ComposedStep[];
  issues: ComposerIssue[]; questions: ComposerQuestion[]; similarProcesses: SimilarProcess[];
  reuse: { existingForms: number; newForms: number; reusedFields: number; newFields: number };
}
export interface StageState { key: string; label: string; state: "done" | "running" | "pending" | "skipped" }
export interface CompositionDetail {
  id: string; status: CompositionStatus; stage?: string | null; stageLabel?: string | null; stages: StageState[]; workspaceId: string;
  name?: string | null; description: string; aiUsed: boolean; notes: string[]; error?: string | null; preview: Composition | null;
  processId?: string | null; formIds?: string[] | null; createdAt: string; updatedAt: string;
}
export interface CompositionItem {
  id: string; name?: string | null; status: CompositionStatus; stage?: string | null; createdAt: string; updatedAt: string; processId?: string | null;
}
export interface CommitResult { processId: string; formIds: string[]; warnings: string[] }

export const STATUS_LABELS: Record<CompositionStatus, { label: string; color: string }> = {
  queued: { label: "در صف", color: "default" },
  running: { label: "در حال ساخت", color: "processing" },
  questions: { label: "منتظر پاسخ شما", color: "gold" },
  ready: { label: "آمادهٔ ساخت", color: "green" },
  failed: { label: "ناموفق", color: "red" },
  committed: { label: "ساخته شد", color: "blue" },
  cancelled: { label: "لغو شد", color: "default" },
};

export const composerApi = {
  start: (body: { workspaceId: string; description: string; name?: string }) => api.post<{ id: string }>("/processes/composer", body),
  list: () => api.get<CompositionItem[]>("/processes/composer"),
  get: (id: string) => api.get<CompositionDetail>(`/processes/composer/${id}`),
  answer: (id: string, answers: { questionId: string; value: string }[], instruction?: string) =>
    api.post<{ ok: boolean }>(`/processes/composer/${id}/answers`, { answers, instruction: instruction || undefined }),
  retry: (id: string) => api.post<{ ok: boolean }>(`/processes/composer/${id}/retry`, {}),
  cancel: (id: string) => api.post<{ ok: boolean }>(`/processes/composer/${id}/cancel`, {}),
  commit: (id: string, body: { name?: string; key?: string; target?: { mode: "new" } | { mode: "existing"; processId: string } }) =>
    api.post<CommitResult>(`/processes/composer/${id}/commit`, body),
};
