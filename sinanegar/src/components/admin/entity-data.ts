import type { AdminRow } from "@/lib/entities";
import { faNum } from "@/lib/i18n";
import { isoToJalali } from "@/lib/jalali";
import { fileOf, picOf, type Media } from "@/lib/media";
import { fieldsOf, type Entity } from "@/lib/schema";
import { SPEC_KEYS, type FileRef, type Pic } from "@/lib/types";
import type { FormValues } from "@/components/admin/types";

/**
 * A row of a collection as the generic form holds it in the browser (server side: it turns stored media into
 * pictures and files with their addresses). With no row — a new entry — every field starts empty, a select on
 * its first option (or on the `preset` of the tab the manager came from), and «در سایت نمایش داده شود» on.
 */
export function formValues(e: Entity, row: AdminRow | null, media: Record<string, Media>, preset: Record<string, string> = {}): FormValues {
  const pic = (id: unknown): Pic | null => {
    const m = typeof id === "string" ? media[id] : undefined;
    return (m && picOf(m)) || null;
  };
  const file = (id: unknown): FileRef | null => {
    const m = typeof id === "string" ? media[id] : undefined;
    return (m && fileOf(m)) || null;
  };
  const out: FormValues = {};
  for (const f of fieldsOf(e)) {
    const v = row?.[f.name];
    switch (f.type) {
      case "bool":
        out[f.name] = row ? v === true : f.name === "published";
        break;
      case "select":
        out[f.name] = typeof v === "string" && v ? v : f.options?.some(([k]) => k === preset[f.name]) ? preset[f.name] : (f.options?.[0]?.[0] ?? "");
        break;
      case "int":
        out[f.name] = v === null || v === undefined ? "" : String(v);
        break;
      case "image":
        out[f.name] = pic(v);
        break;
      case "images":
        out[f.name] = (Array.isArray(v) ? v : []).map(pic).filter((p): p is Pic => !!p);
        break;
      case "file":
        out[f.name] = file(v);
        break;
      case "date": {
        const j = typeof v === "string" ? isoToJalali(v) : null;
        out[f.name] = j ? [faNum(j[0]), String(j[1]), faNum(j[2])] : ["", "", ""];
        break;
      }
      case "tags":
        out[f.name] = (Array.isArray(v) ? v : []).join("، ");
        break;
      case "specs": {
        const s = v && typeof v === "object" ? (v as Record<string, unknown>) : {};
        out[f.name] = Object.fromEntries(SPEC_KEYS.map((k) => [k, typeof s[k] === "string" ? (s[k] as string) : ""]));
        break;
      }
      default:
        out[f.name] = typeof v === "string" ? v : "";
    }
  }
  return out;
}
