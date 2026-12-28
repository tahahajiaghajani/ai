// Types and small helpers of the documents module (server: Modules/Documents).
import type { FieldType } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";

export type Versioning = "none" | "major" | "major_minor";

export interface ColumnDef {
  key: string;
  label: string;
  type: FieldType;
  required?: boolean;
  options?: { value: string; label: string }[] | null;
  help?: string | null;
  /** the value a new document gets when its upload leaves the column empty (typed like a value of the column) */
  default?: unknown;
  showInList?: boolean;
}

/** A library's classification: confidential and secret libraries never reach a model. */
export type Sensitivity = "public" | "internal" | "confidential" | "secret";

/** Whom a library's AI is off for (a user, a group, a unit with its sub-units, a role). */
export interface AiExclusion {
  type: "user" | "group" | "org_unit" | "role";
  id: string;
  name?: string | null;
}

export interface LibrarySettings {
  versioning: Versioning;
  maxVersions: number;
  requireCheckout: boolean;
  contentApproval: boolean;
  /** answers and summaries from the library's documents (off for a new library; «مدیریت دسترسی» turns it on) */
  aiEnabled: boolean;
  autoSummary: boolean;
  sensitivity: Sensitivity;
  /** sent only to those who manage the library's permissions (left out of a change, it is kept) */
  aiExcluded?: AiExclusion[];
  columns: ColumnDef[];
  allowedExtensions: string[];
}

/** A read grant of the review shown before a library's AI is turned on (GET /libraries/{id}/ai-review). */
export interface AiReviewGrant {
  principalType: "user" | "group" | "org_unit" | "role" | "everyone";
  principalId?: string | null;
  name: string;
  level: string;
  people: number;
  /** the level includes «استفاده از هوش مصنوعی» */
  ai: boolean;
  /** a condition or a row filter limits it */
  conditional: boolean;
  /** everyone, or a group, unit or role of many people */
  large: boolean;
}

export interface AiReview {
  sensitivity: Sensitivity;
  aiEnabled: boolean;
  activeUsers: number;
  readers: number;
  grants: AiReviewGrant[];
  uniqueFolders: number;
  uniqueDocuments: number;
  warnings: string[];
}

export interface Library {
  id: string;
  workspaceId: string;
  securableId: string;
  key: string;
  name: string;
  description?: string | null;
  settings: LibrarySettings;
  createdAt: string;
  permissions: string[];
  /** why the library's AI is not open to this person (off, confidential or secret, off for them); null when it is */
  aiOff?: string | null;
  documents?: number;
  workspace?: { id: string; name: string; key: string };
  uniquePermissions?: boolean;
  stats?: { documents: number; pending: number; indexing: number; failed: number; size: number };
  /** Its workspace is archived: read-only until it is restored (the server offers no rights that change anything). */
  workspaceArchived?: boolean;
}

export interface Folder {
  id: string;
  parentId: string | null;
  name: string;
  securableId: string | null;
  unique: boolean;
}

export type DocStatus = "draft" | "pending_approval" | "published" | "rejected";
export type IndexStatus = "pending" | "indexing" | "indexed" | "failed" | "skipped";

export interface DocItem {
  id: string;
  libraryId: string;
  folderId: string | null;
  name: string;
  title?: string | null;
  extension?: string | null;
  status: DocStatus;
  versionLabel: string;
  metadata: Record<string, any>;
  tags: string[];
  contentType?: string | null;
  size?: number | null;
  indexStatus: IndexStatus;
  checkedOutBy?: string | null;
  checkedOutByName?: string | null;
  checkedOutAt?: string | null;
  createdAt: string;
  createdBy?: string | null;
  createdByName?: string | null;
  updatedAt: string;
  updatedByName?: string | null;
  uniquePermissions?: boolean;
  seesCurrent?: boolean;
  /** the version the person sees (what submit / approve / reject name) */
  visibleVersionId?: string;
  securableId?: string | null;
  /** the person's rights codes on this document, decided per document with the row filters (what its menu offers) */
  permissions?: string[];
  /** set when the person holds «approve» yet may not decide on the pending version: they wrote it (four-eyes rule) */
  makerChecker?: string | null;
}

export interface VersionInfo {
  id: string;
  label: string;
  status: DocStatus;
  fileName?: string | null;
  contentType?: string | null;
  size: number;
  comment?: string | null;
  createdAt: string;
  createdByName?: string | null;
  indexStatus: IndexStatus;
  indexError?: string | null;
  pages?: number | null;
  approvalComment?: string | null;
  approvedAt?: string | null;
  approvedByName?: string | null;
  chunks?: number;
  embedded?: number;
}

export interface DocDetail extends DocItem {
  visibleVersionId: string;
  currentVersionId?: string;
  publishedVersionId?: string | null;
  version: VersionInfo;
  indexError?: string | null;
  summary?: string | null;
  summaryAt?: string | null;
  /** A summary being made: queued or running, and how many of the document's parts it has read (a long document's;
   * null before its first step). */
  summarizing?: { status: "queued" | "running"; done: number | null; total: number | null } | null;
  library: { id: string; name: string; workspaceId: string; securableId: string; settings: LibrarySettings; aiOff?: string | null; workspaceArchived?: boolean };
  folderPath: { id: string; name: string }[];
  permissions: string[];
  effectiveSecurableId: string;
  preview: "pdf" | "image" | "text" | "content";
  /** the original file (PDF, image) is shown only with «خروجی و چاپ»: the extracted text instead */
  previewRestricted?: boolean;
}

/** A row of a document's activity (GET /documents/{id}/activity): the parts a change touched, never their values. */
export interface ActivityRow {
  id: number;
  at: string;
  actorId?: string | null;
  actorName?: string | null;
  action: string;
  version?: string | null;
  comment?: string | null;
  changed?: string[] | null;
}

export interface VersionRow extends VersionInfo {
  major: number;
  minor: number;
  isCurrent: boolean;
  isPublished: boolean;
  restoredFromLabel?: string | null;
}

export interface UploadItem {
  name: string;
  outcome: "created" | "versioned" | "error";
  documentId?: string | null;
  version?: string | null;
  status?: DocStatus | null;
  error?: string | null;
}

/** One document of a bulk change (PATCH /documents/bulk): saved, or refused with its status and reason. */
export interface BulkResult {
  id: string;
  ok: boolean;
  status?: number | null;
  error?: string | null;
}

export interface Citation {
  n: number;
  documentId: string;
  versionId?: string;
  chunkId?: number;
  title: string;
  library?: string;
  version?: string | null;
  page?: number | null;
  pageEnd?: number | null;
  heading?: string | null;
  snippet: string;
  /** found by matching the answer's sentences to the passages (the model wrote no «[n]» marker) */
  matched?: boolean;
}

export interface ChatMessage {
  id: string;
  role: "user" | "assistant";
  content: string;
  citations?: Citation[] | null;
  mode?: "ai" | "search" | "not_found" | "error" | "cancelled" | null;
  feedback?: number | null;
  createdAt?: string;
  hiddenCitations?: number;
  /** the answer drew on a document the person can no longer read: its text is withheld */
  contentHidden?: boolean;
}

export interface Conversation {
  id: string;
  title?: string | null;
  scope?: { workspaceId?: string | null; libraryIds?: string[] | null; folderId?: string | null; documentId?: string | null };
  createdAt: string;
  updatedAt: string;
  questions?: number;
  messages?: ChatMessage[];
}

export interface RagStatus {
  chat: boolean;
  embed: boolean;
  rerank: boolean;
  embeddingModel?: string | null;
}

/** 1536000 → «۱٫۵ مگابایت» */
export function fileSize(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined) return "";
  if (bytes < 1024) return `${faNum(bytes)} بایت`;
  if (bytes < 1024 * 1024) return `${faNum(bytes / 1024, 1)} کیلوبایت`;
  if (bytes < 1024 * 1024 * 1024) return `${faNum(bytes / 1024 / 1024, 1)} مگابایت`;
  return `${faNum(bytes / 1024 / 1024 / 1024, 1)} گیگابایت`;
}

export const can = (permissions: string[] | undefined, code: string) => !!permissions?.includes(code);

/** The column types a library may use (same names as the form schema). */
export const COLUMN_TYPES: FieldType[] = [
  "text", "textarea", "number", "currency", "percent", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card",
  "postalCode", "date", "datetime", "time", "select", "multiselect", "radio", "checkbox", "checkboxes", "switch", "rating",
  "user", "users", "group", "orgUnit",
];
