// Types and calls of a record's collaboration (server: Modules/Forms/CollabEndpoints.cs + Services/Collaboration.cs) and of
// its comments and history as the activity stream reads them (Modules/Forms/FormEndpoints.cs).
import { api } from "@/app/api";
import type { MentionPerson } from "./mentions";

/** former: was in a «مسئول» field and has since been taken out of it (told only to people who may read the history) */
export type WatchReason = "manual" | "commenter" | "responsible" | "former" | "creator" | "owner";

export const WATCH_REASON_LABELS: Record<WatchReason, string> = {
  manual: "دنبال‌کننده",
  commenter: "نظر داده",
  responsible: "مسئول",
  former: "پیش‌تر مسئول",
  creator: "ثبت‌کننده",
  owner: "مالک",
};

export interface WatcherInfo {
  userId: string;
  name: string;
  reasons: WatchReason[];
  me: boolean;
}

export interface Watchers {
  /** the person watches (explicitly or automatically) */
  watching: boolean;
  /** why, as far as they may know */
  reasons: WatchReason[];
  canWatch: boolean;
  /** watchers listed: the first ones by name of those who can read the record */
  count: number;
  /** there may be more watchers than the list holds */
  more?: boolean;
  watchers: WatcherInfo[];
}

export interface MentionSuggestion {
  id: string;
  username: string;
  name: string;
}

export type LinkKind = "relates" | "blocks" | "blocked_by" | "duplicates" | "duplicated_by" | "parent" | "child";

/** Kinds as the person creating a link reads them: «این رکورد … رکورد انتخاب‌شده». */
export const LINK_KINDS: { value: LinkKind; label: string; sentence: string }[] = [
  { value: "relates", label: "مرتبط با", sentence: "با رکورد انتخاب‌شده مرتبط است" },
  { value: "blocks", label: "مسدودکنندهٔ", sentence: "رکورد انتخاب‌شده را مسدود می‌کند" },
  { value: "blocked_by", label: "مسدودشده با", sentence: "با رکورد انتخاب‌شده مسدود شده است" },
  { value: "duplicates", label: "تکراریِ", sentence: "تکراریِ رکورد انتخاب‌شده است" },
  { value: "duplicated_by", label: "تکرارشده در", sentence: "در رکورد انتخاب‌شده تکرار شده است" },
  { value: "parent", label: "والدِ", sentence: "والدِ رکورد انتخاب‌شده است" },
  { value: "child", label: "زیرمجموعهٔ", sentence: "زیرمجموعهٔ رکورد انتخاب‌شده است" },
];

export const linkLabel = (kind: string) => LINK_KINDS.find((k) => k.value === kind)?.label ?? kind;

/** The other record of a link — present only when the person can read it. */
export interface LinkedRecord {
  id: string;
  formId: string;
  formTitle: string;
  number?: string | null;
  title?: string | null;
  status: string;
  deleted: boolean;
}

export interface LinkItem {
  id: string;
  kind: LinkKind;
  label: string;
  createdAt: string;
  createdByName?: string | null;
  removedAt?: string | null;
  removedByName?: string | null;
  /** the other record exists but the person may not read it: shown as «رکورد محرمانه», nothing else */
  confidential: boolean;
  record: LinkedRecord | null;
}

export interface Links {
  canEdit: boolean;
  items: LinkItem[];
}

export interface CommentItem {
  id: string;
  authorId: string;
  authorName?: string | null;
  body: string;
  createdAt: string;
  mine: boolean;
  mentions?: MentionPerson[];
}

export interface HistoryChange {
  label: string;
  type?: string | null;
  from: unknown;
  to: unknown;
  masked: boolean;
}

export interface HistoryEntry {
  id: number;
  version: number;
  action: "create" | "update" | "status" | "delete" | "restore";
  changes: Record<string, HistoryChange>;
  changedBy?: string | null;
  changedByName?: string | null;
  changedAt: string;
}

const base = (formId: string, recordId: string) => `/forms/${formId}/records/${recordId}`;

export const collabApi = {
  watchers: (formId: string, recordId: string) => api.get<Watchers>(`${base(formId, recordId)}/watchers`),
  watch: (formId: string, recordId: string) => api.post(`${base(formId, recordId)}/watch`),
  unwatch: (formId: string, recordId: string) => api.del(`${base(formId, recordId)}/watch`),
  mentions: (formId: string, recordId: string, q: string) => api.get<MentionSuggestion[]>(`${base(formId, recordId)}/mentions`, { q }),
  /** every link, the removed ones too (the activity stream shows both events; the links panel only the current ones) */
  links: (formId: string, recordId: string) => api.get<Links>(`${base(formId, recordId)}/links`, { removed: true }),
  addLink: (formId: string, recordId: string, kind: LinkKind, targetId: string) =>
    api.post<{ id: string }>(`${base(formId, recordId)}/links`, { kind, targetId }),
  removeLink: (formId: string, recordId: string, linkId: string) => api.del(`${base(formId, recordId)}/links/${linkId}`),
  comments: (formId: string, recordId: string) => api.get<CommentItem[]>(`${base(formId, recordId)}/comments`),
  addComment: (formId: string, recordId: string, body: string) => api.post<{ id: string }>(`${base(formId, recordId)}/comments`, { body }),
  removeComment: (formId: string, recordId: string, commentId: string) => api.del(`${base(formId, recordId)}/comments/${commentId}`),
  history: (formId: string, recordId: string) => api.get<HistoryEntry[]>(`${base(formId, recordId)}/history`),
};

/**
 * Query keys. The record page's own keys start with "record" and end with the record id (the automation panel refreshes
 * them all after a run); the automation runs and the case share the keys of their own modules' pages.
 */
export const collabKeys = {
  watchers: (recordId: string) => ["record-watchers", recordId] as const,
  links: (recordId: string) => ["record-links", recordId] as const,
  comments: (recordId: string) => ["record-comments", recordId] as const,
  history: (recordId: string) => ["record-history", recordId] as const,
  runs: (recordId: string) => ["automation-record-runs", recordId] as const,
  manual: (recordId: string) => ["automation-manual", recordId] as const,
  instance: (instanceId: string) => ["instance", instanceId] as const,
};
