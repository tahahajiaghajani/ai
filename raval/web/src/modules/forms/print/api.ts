// Prints of records (server: Modules/Forms/Print): a record as a PDF the server draws by one of its form's print templates,
// kept with the record and audited, with a verification QR anyone can check at /verify/{token}.

import { api, apiError, overNetwork } from "@/app/api";
import { downloadPost } from "@/modules/reports/api";

export type PrintBlockType = "heading" | "text" | "fields" | "repeat" | "divider" | "signatures";

/** A block of a print template (server: PrintBlock in Print/PrintLayout.cs). */
export interface PrintBlock {
  type: PrintBlockType;
  /** heading and text — and a repeated block's paragraph per row — with {{key}} placeholders */
  text?: string;
  /** fields and repeat: a heading above the block */
  title?: string;
  /** fields: the fields shown, in this order (none: every field the reader may see, in the form's order) */
  fields?: string[];
  /** repeat: the grid whose rows the block repeats over */
  field?: string;
  /** repeat without text: the grid's columns in its table (none: all) */
  columns?: string[];
  /** signatures: the boxes' titles (one to four) */
  labels?: string[];
}

/** A template's layout (forms.print_templates.body). */
export interface PrintBody {
  orientation: "portrait" | "landscape";
  blocks: PrintBlock[];
}

export interface PrintTemplate {
  id: string;
  name: string;
  isDefault: boolean;
  body: PrintBody;
  updatedAt: string;
}

export interface PrintTemplateInput {
  name: string;
  body: PrintBody;
  isDefault: boolean;
}

/** A print kept with a record; its file only for whoever may see all it shows (of an earlier version: who may read the
 * record's history). */
export interface RecordPrint {
  id: string;
  templateName?: string | null;
  recordVersion: number;
  /** the record is still the version printed */
  current: boolean;
  printedAt: string;
  printedByName?: string | null;
  canDownload: boolean;
  blobId?: string | null;
}

/** What a print's QR tells anyone holding it: never a value of the record. */
export interface Verification {
  valid: boolean;
  organization?: string;
  form?: string;
  number?: string | null;
  printedAt?: string;
  printedAtText?: string;
  recordVersion?: number;
  /** the record is still the version printed; null: not known (printed under another master key) */
  unchanged?: boolean | null;
  deleted?: boolean;
}

/** The values of the record and of the print every text may name (server: PrintLayout.SystemKeys). */
export const PRINT_SYSTEM: { key: string; label: string }[] = [
  { key: "$number", label: "شماره" },
  { key: "$title", label: "عنوان" },
  { key: "$status", label: "وضعیت" },
  { key: "$createdAt", label: "زمان ثبت" },
  { key: "$updatedAt", label: "آخرین تغییر" },
  { key: "$submittedAt", label: "زمان ارسال" },
  { key: "$createdBy", label: "ثبت‌کننده" },
  { key: "$updatedBy", label: "آخرین ویرایشگر" },
  { key: "$owner", label: "مالک" },
  { key: "$form", label: "نام فرم" },
  { key: "$org", label: "نام سازمان" },
  { key: "$today", label: "تاریخ چاپ" },
  { key: "$printedBy", label: "چاپ‌کننده" },
  { key: "$version", label: "نسخهٔ رکورد" },
];

/** The number of a row in a repeated block's text. */
export const PRINT_INDEX = "$index";

export const BLOCK_LABELS: Record<PrintBlockType, string> = {
  heading: "عنوان",
  text: "متن",
  fields: "فیلدها",
  repeat: "تکرار برای ردیف‌های جدول",
  divider: "خط جداکننده",
  signatures: "جای امضا",
};

export const printKeys = {
  templates: (formId: string) => ["print-templates", formId] as const,
  prints: (recordId: string) => ["record-prints", recordId] as const,
};

export const printApi = {
  templates: (formId: string) => api.get<PrintTemplate[]>(`/forms/${formId}/print-templates`),
  create: (formId: string, t: PrintTemplateInput) => api.post<{ id: string }>(`/forms/${formId}/print-templates`, t),
  update: (formId: string, id: string, t: PrintTemplateInput) => api.put<{ id: string }>(`/forms/${formId}/print-templates/${id}`, t),
  remove: (formId: string, id: string) => api.del(`/forms/${formId}/print-templates/${id}`),
  /** the template being designed as a PDF, each value its field's label (no record, nothing kept) */
  preview: (formId: string, body: PrintBody) => downloadPost(`/forms/${formId}/print-templates/preview`, { body }, "preview.pdf"),
  /** prints the record (by the template, else the form's default, else every field) and saves the file */
  print: (formId: string, recordId: string, templateId?: string) =>
    downloadPost(`/forms/${formId}/records/${recordId}/print`, { templateId: templateId ?? null }, "print.pdf"),
  prints: (formId: string, recordId: string) => api.get<RecordPrint[]>(`/forms/${formId}/records/${recordId}/prints`),
  /** Checks a print's QR. Sent without the session's cookie: the check is public, and a session that still owes its second
   * step (or a new password) would be turned away. */
  verify: async (token: string): Promise<Verification> => {
    const res = await overNetwork(() => fetch(`/api/verify/${encodeURIComponent(token)}`, { headers: { Accept: "application/json" }, credentials: "omit" }));
    const text = await overNetwork(() => res.text());
    let data: any;
    try {
      data = text ? JSON.parse(text) : undefined;
    } catch {
      data = undefined;
    }
    if (!res.ok) throw apiError(res.status, data);
    return data as Verification;
  },
};

/** The keys a text names ({{key}}), as the server reads them. */
export const placeholders = (text?: string): string[] => [...(text ?? "").matchAll(/\{\{\s*([A-Za-z$][A-Za-z0-9_]*)\s*\}\}/g)].map((m) => m[1]);
