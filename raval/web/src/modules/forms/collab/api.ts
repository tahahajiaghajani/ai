// Types and calls of a record's collaboration (server: Modules/Forms/CollabEndpoints.cs + Services/Collaboration.cs) and of
// its comments and history as the activity stream reads them (Modules/Forms/FormEndpoints.cs).
import { api, errorMessage, type UploadedFile } from "@/app/api";
import type { MentionGroup, MentionPerson } from "./mentions";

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
  /** whether the person may take the link away here: they edit this record (Links.canEdit), they read the other end
   *  (never a confidential link, whatever its record is), and the other end is no record of a case an open step of
   *  which is about them — its managers link that record (step_subject) */
  canRemove: boolean;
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
  /** markdown (markdown.ts) */
  body: string;
  createdAt: string;
  mine: boolean;
  /** internal: read only by people who read the record through its permissions, never by someone who only submitted it */
  visibility?: "public" | "internal";
  /** when its author last changed the text */
  editedAt?: string | null;
  /** earlier texts kept (commentEdits) */
  edits?: number;
  /** to its author only: until when the text may still be changed (the settings' edit window) */
  editableUntil?: string | null;
  mentions?: MentionPerson[];
  groupMentions?: MentionGroup[];
  /** the files it carries (they go with it) */
  attachments?: CommentFile[];
}

/** A file of a comment: the file itself is at api.fileUrl(blobId). */
export interface CommentFile {
  id: string;
  blobId: string;
  name: string;
  size: number;
  contentType: string;
}

/** A file attached to the record without a file field, or to one of the comments the person reads. */
export interface AttachmentItem extends CommentFile {
  /** the comment it belongs to (removed only with it) */
  commentId?: string | null;
  /** of an internal comment */
  internal: boolean;
  addedBy?: string | null;
  addedByName?: string | null;
  addedAt: string;
  mine: boolean;
  /** a file of the record: its attacher (while they may attach) or someone who may edit the record */
  canRemove: boolean;
}

/** A text an edit replaced: it read so from writtenAt until replacedAt. */
export interface CommentEdit {
  id: number;
  body: string;
  writtenAt: string;
  replacedAt: string;
  replacedByName?: string | null;
}

/** A group or org unit to name with @«name» (detail: the unit a unit belongs to). */
export interface GroupSuggestion {
  type: "group" | "org_unit";
  id: string;
  name: string;
  detail?: string | null;
}

/** What the comment box sends: the text, whether it is internal (a new comment only), the groups and units picked from
 * the suggestions for its @«name»s, and the files it carries (uploaded ids; a new comment only). */
export interface CommentDraft {
  body: string;
  internal?: boolean;
  mentions?: { type: GroupSuggestion["type"]; id: string }[];
  attachments?: string[];
}

const commentBody = (d: CommentDraft) => ({
  body: d.body,
  ...(d.internal ? { visibility: "internal" } : {}),
  ...(d.mentions?.length ? { mentions: d.mentions } : {}),
  ...(d.attachments?.length ? { attachments: d.attachments } : {}),
});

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
  /** attach / detach: files attached to the record or removed (the change «$attachments», of type files); upgrade: moved to
   *  the current version of the form with no edit of its own (the change «$formVersion»: { from, to }) */
  action: "create" | "update" | "status" | "delete" | "restore" | "attach" | "detach" | "upgrade";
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
  /** people who can read the record — with `internal`, its internal comments */
  mentions: (formId: string, recordId: string, q: string, internal = false) =>
    api.get<MentionSuggestion[]>(`${base(formId, recordId)}/mentions`, { q, internal: internal || undefined }),
  mentionGroups: (formId: string, recordId: string, q: string) => api.get<GroupSuggestion[]>(`${base(formId, recordId)}/mention-groups`, { q }),
  /** every link, the removed ones too (the activity stream shows both events; the links panel only the current ones) */
  links: (formId: string, recordId: string) => api.get<Links>(`${base(formId, recordId)}/links`, { removed: true }),
  addLink: (formId: string, recordId: string, kind: LinkKind, targetId: string) =>
    api.post<{ id: string }>(`${base(formId, recordId)}/links`, { kind, targetId }),
  removeLink: (formId: string, recordId: string, linkId: string) => api.del(`${base(formId, recordId)}/links/${linkId}`),
  comments: (formId: string, recordId: string) => api.get<CommentItem[]>(`${base(formId, recordId)}/comments`),
  addComment: (formId: string, recordId: string, draft: CommentDraft) => api.post<{ id: string }>(`${base(formId, recordId)}/comments`, commentBody(draft)),
  /** its author, within the edit window; the visibility of a comment never changes */
  editComment: (formId: string, recordId: string, commentId: string, draft: Omit<CommentDraft, "internal">) =>
    api.put(`${base(formId, recordId)}/comments/${commentId}`, commentBody(draft)),
  commentEdits: (formId: string, recordId: string, commentId: string) => api.get<CommentEdit[]>(`${base(formId, recordId)}/comments/${commentId}/edits`),
  removeComment: (formId: string, recordId: string, commentId: string) => api.del(`${base(formId, recordId)}/comments/${commentId}`),
  history: (formId: string, recordId: string) => api.get<HistoryEntry[]>(`${base(formId, recordId)}/history`),
  /** the record's files without a file field and those of the comments the person reads */
  attachments: (formId: string, recordId: string) => api.get<AttachmentItem[]>(`${base(formId, recordId)}/attachments`),
  /** files uploaded through api.upload, attached to the record */
  attach: (formId: string, recordId: string, blobIds: string[]) => api.post<{ attached: number }>(`${base(formId, recordId)}/attachments`, { blobIds }),
  detach: (formId: string, recordId: string, attachmentId: string) => api.del(`${base(formId, recordId)}/attachments/${attachmentId}`),
};

/**
 * Uploads files one per request, so a file the server refuses (a blocked type, too large, infected) does not take the
 * others with it: the files uploaded, and for each one refused its name and the server's reason.
 */
export async function uploadFiles(files: File[]): Promise<{ uploaded: UploadedFile[]; refused: { name: string; reason: string }[] }> {
  const results = await Promise.allSettled(files.map((f) => api.upload([f])));
  const uploaded: UploadedFile[] = [];
  const refused: { name: string; reason: string }[] = [];
  results.forEach((r, i) => {
    if (r.status === "fulfilled") uploaded.push(...r.value);
    else refused.push({ name: files[i].name, reason: errorMessage(r.reason) });
  });
  return { uploaded, refused };
}

/**
 * Query keys. The record page's own keys start with "record" and end with the record id (the automation panel refreshes
 * them all after a run); the automation runs and the case share the keys of their own modules' pages.
 */
export const collabKeys = {
  watchers: (recordId: string) => ["record-watchers", recordId] as const,
  links: (recordId: string) => ["record-links", recordId] as const,
  comments: (recordId: string) => ["record-comments", recordId] as const,
  history: (recordId: string) => ["record-history", recordId] as const,
  attachments: (recordId: string) => ["record-attachments", recordId] as const,
  runs: (recordId: string) => ["automation-record-runs", recordId] as const,
  manual: (recordId: string) => ["automation-manual", recordId] as const,
  instance: (instanceId: string) => ["instance", instanceId] as const,
};
