// Small shared pieces of the documents pages: status tags, file icons, metadata values, the folder tree data.
import type { ReactNode } from "react";
import { Tag, Tooltip } from "antd";
import {
  FileExcelOutlined, FileImageOutlined, FileMarkdownOutlined, FileOutlined, FilePdfOutlined, FilePptOutlined, FileTextOutlined,
  FileWordOutlined, FileZipOutlined, FolderOutlined, LockOutlined,
} from "@ant-design/icons";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import type { ColumnDef, DocStatus, Folder, IndexStatus } from "./types";

export const STATUS_LABEL: Record<DocStatus, string> = {
  draft: "پیش‌نویس",
  pending_approval: "در انتظار تأیید",
  published: "منتشرشده",
  rejected: "ردشده",
};

const STATUS_COLOR: Record<DocStatus, string | undefined> = { draft: undefined, pending_approval: "gold", published: "green", rejected: "red" };

export function StatusTag({ status }: { status: DocStatus }) {
  return <Tag color={STATUS_COLOR[status]}>{STATUS_LABEL[status] ?? status}</Tag>;
}

export function IndexTag({ status, error }: { status: IndexStatus; error?: string | null }) {
  switch (status) {
    case "pending":
    case "indexing":
      return <Tag color="processing">در حال نمایه‌سازی</Tag>;
    case "failed":
      return <Tooltip title={error}><Tag color="error">خطای نمایه</Tag></Tooltip>;
    case "skipped":
      return <Tooltip title={error}><Tag>نمایه نشد</Tag></Tooltip>;
    default:
      return error ? <Tooltip title={error}><Tag color="warning">نمایه ناقص</Tag></Tooltip> : null;
  }
}

export function CheckoutTag({ name }: { name?: string | null }) {
  if (!name) return null;
  return <Tooltip title={`قفل برای ویرایش: ${name}`}><Tag icon={<LockOutlined />} color="purple">{name}</Tag></Tooltip>;
}

export function FileIcon({ extension, folder }: { extension?: string | null; folder?: boolean }) {
  if (folder) return <FolderOutlined style={{ color: "#d4a017" }} />;
  const ext = (extension ?? "").toLowerCase();
  if (ext === ".pdf") return <FilePdfOutlined style={{ color: "#c0392b" }} />;
  if (ext === ".docx" || ext === ".doc") return <FileWordOutlined style={{ color: "#2b579a" }} />;
  if (ext === ".xlsx" || ext === ".xls" || ext === ".csv") return <FileExcelOutlined style={{ color: "#217346" }} />;
  if (ext === ".pptx" || ext === ".ppt") return <FilePptOutlined style={{ color: "#d24726" }} />;
  if (ext === ".md") return <FileMarkdownOutlined />;
  if (ext === ".zip") return <FileZipOutlined />;
  if ([".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".svg", ".tif", ".tiff"].includes(ext)) return <FileImageOutlined style={{ color: "#8e44ad" }} />;
  if ([".txt", ".html", ".htm", ".json", ".xml", ".log"].includes(ext)) return <FileTextOutlined />;
  return <FileOutlined />;
}

/** A metadata value for lists and the document page (people show their name, options their label). */
export function metaText(col: ColumnDef, v: any): ReactNode {
  if (v === null || v === undefined || v === "") return "";
  switch (col.type) {
    case "number":
    case "currency":
    case "percent":
    case "rating":
    case "slider":
      return faNum(v) + (col.type === "percent" ? "٪" : col.type === "currency" ? " ریال" : "");
    case "date":
      return formatJalali(v);
    case "datetime":
      return formatJalali(v, true);
    case "checkbox":
    case "switch":
      return v ? "بله" : "خیر";
    case "select":
    case "radio":
      return col.options?.find((o) => o.value === v)?.label ?? String(v);
    case "multiselect":
    case "checkboxes":
      return (Array.isArray(v) ? v : [v]).map((x) => col.options?.find((o) => o.value === x)?.label ?? x).join("، ");
    case "user":
    case "group":
    case "orgUnit":
      return typeof v === "object" ? v.name || v.id : String(v);
    case "users":
      return (Array.isArray(v) ? v : [v]).map((x) => (typeof x === "object" ? x.name || x.id : x)).join("، ");
    default:
      return String(v);
  }
}

export interface FolderNode {
  key: string;
  title: string;
  folder?: Folder;
  children: FolderNode[];
  isLeaf?: boolean;
}

export const ROOT = "root";

/** Flat folders → tree under a root node («همهٔ اسناد»). */
export function folderTree(folders: Folder[], rootTitle: string): FolderNode[] {
  const nodes = new Map<string, FolderNode>();
  for (const f of folders) nodes.set(f.id, { key: f.id, title: f.name, folder: f, children: [] });
  const root: FolderNode = { key: ROOT, title: rootTitle, children: [] };
  for (const f of folders) {
    const node = nodes.get(f.id)!;
    const parent = f.parentId ? nodes.get(f.parentId) : undefined;
    (parent ?? root).children.push(node);
  }
  const sort = (n: FolderNode) => {
    n.children.sort((a, b) => a.title.localeCompare(b.title, "fa"));
    n.children.forEach(sort);
  };
  sort(root);
  return [root];
}

/** Built-in fields of a document for condition builders (row filters, list filters). */
export function documentFields(columns: ColumnDef[]) {
  const typeOf = (t: string) =>
    ["number", "currency", "percent", "rating", "slider"].includes(t) ? "number"
      : ["date", "datetime"].includes(t) ? "date"
        : ["checkbox", "switch"].includes(t) ? "bool"
          : ["user", "users"].includes(t) ? "user"
            : t === "orgUnit" ? "unit"
              : ["select", "radio", "multiselect", "checkboxes"].includes(t) ? "select" : "text";
  return [
    { key: "name", label: "نام فایل", type: "text" },
    { key: "title", label: "عنوان", type: "text" },
    { key: "createdBy", label: "ایجادکننده", type: "user" },
    { key: "createdAt", label: "تاریخ ایجاد", type: "date" },
    { key: "updatedAt", label: "آخرین تغییر", type: "date" },
    { key: "tags", label: "برچسب‌ها", type: "text" },
    { key: "extension", label: "پسوند فایل", type: "text" },
    ...columns.map((c) => ({ key: c.key, label: c.label, type: typeOf(c.type), options: c.options ?? undefined })),
  ];
}
