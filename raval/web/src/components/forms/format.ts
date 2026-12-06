// Values of form fields as text for people (tables, history, print): Jalali dates, option labels, names,
// Persian digits. Server twin: Modules/Forms/Model/ValueText.cs.
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { STATUS_LABELS, type FieldComponent } from "./schema";

const optionLabel = (f: FieldComponent | undefined, v: unknown) => f?.options?.find((o) => o.value === String(v))?.label ?? String(v);

export function formatValue(f: FieldComponent | undefined, v: unknown): string {
  if (v === null || v === undefined || v === "" || (Array.isArray(v) && v.length === 0)) return "";
  if (typeof v === "string" && v.startsWith("••")) return v;
  switch (f?.type) {
    case "select": case "radio": return optionLabel(f, v);
    case "multiselect": case "checkboxes": return Array.isArray(v) ? v.map((x) => optionLabel(f, x)).join("، ") : String(v);
    case "checkbox": case "switch": return v === true ? "بله" : v === false ? "خیر" : String(v);
    case "date": return formatJalali(String(v));
    case "datetime": return formatJalali(String(v), true);
    case "number": case "rating": case "slider": return typeof v === "number" ? faNum(v, f.decimals) : String(v);
    case "currency": return typeof v === "number" ? `${faNum(v)} ریال` : String(v);
    case "percent": return typeof v === "number" ? `${faNum(v, f.decimals)}٪` : String(v);
    case "user": case "group": case "orgUnit": case "file": case "image": case "signature":
      return typeof v === "object" && !Array.isArray(v) ? String((v as any).name ?? (v as any).label ?? "") : String(v);
    case "users": case "files": return Array.isArray(v) ? v.map((x: any) => x?.name ?? "").join("، ") : String(v);
    case "lookup": {
      const one = (x: unknown) => (x && typeof x === "object" ? String((x as any).label ?? (x as any).value ?? "") : String(x ?? ""));
      return Array.isArray(v) ? v.map(one).join("، ") : one(v);
    }
    case "grid": return Array.isArray(v) ? `${faNum(v.length)} ردیف` : "";
    default:
      if (typeof v === "number") return faNum(v);
      if (typeof v === "object") return Array.isArray(v) ? v.map((x) => formatValue(undefined, x)).join("، ") : String((v as any).label ?? (v as any).name ?? JSON.stringify(v));
      return String(v);
  }
}

/** System columns of records ($number, $createdAt …) as text. */
export function formatSystem(key: string, record: Record<string, any>): string {
  switch (key) {
    case "$number": return record.number ?? "";
    case "$title": return record.title ?? "";
    case "$status": return STATUS_LABELS[record.status] ?? record.status ?? "";
    case "$createdAt": return formatJalali(record.createdAt, true);
    case "$updatedAt": return formatJalali(record.updatedAt, true);
    case "$resolvedAt": return record.resolvedAt ? formatJalali(record.resolvedAt, true) : "";
    case "$createdBy": return record.createdByName ?? "";
    case "$updatedBy": return record.updatedByName ?? "";
    case "$owner": return record.ownerName ?? "";
    default: return "";
  }
}
