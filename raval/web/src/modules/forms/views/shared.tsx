// Pieces the board, calendar and timeline share: moves (PATCH) with the server's Persian messages, the card's body.
import { App } from "antd";
import { useQueryClient } from "@tanstack/react-query";
import { api, ApiError } from "@/app/api";
import { fieldText, recordTitle, type FieldMap } from "./records";
import type { LayoutRecord, PatchResult } from "./types";
import "./views.css";

/** Why a move did not happen: the form's own messages (a field it needs, one it keeps), else the server's message. */
export function moveError(e: unknown): string {
  if (e instanceof ApiError) {
    if (e.status === 409) return "این رکورد را شخص دیگری در این فاصله تغییر داده است؛ نما دوباره بارگذاری شد.";
    const details = e.errors ? [...new Set(Object.values(e.errors).flat())] : [];
    return details.length ? `جابه‌جا نشد: ${details.join(" ")}` : e.message;
  }
  return e instanceof Error ? e.message : "جابه‌جایی انجام نشد.";
}

/**
 * Moves of a layout: PATCH /forms/{id}/records/{rid} with the version the person saw. A refused move shows why and loads
 * the layout again (the caller puts the card back first); a done one marks the other lists of the form stale.
 */
export function useMove(formId: string) {
  const { message } = App.useApp();
  const qc = useQueryClient();
  return async (record: LayoutRecord, set: Record<string, unknown>): Promise<PatchResult | null> => {
    if (Object.keys(set).length === 0) return null;
    try {
      const r = await api.patch<PatchResult>(`/forms/${formId}/records/${record.id}`, { set, expectedVersion: record.version });
      qc.invalidateQueries({ queryKey: ["records", formId], refetchType: "none" });
      qc.invalidateQueries({ queryKey: ["record", record.id] });
      qc.invalidateQueries({ queryKey: ["record-history", record.id] });
      return r;
    } catch (e) {
      message.error(moveError(e));
      qc.invalidateQueries({ queryKey: ["records", formId] });
      return null;
    }
  };
}

/** The face of a card: title, number, the chosen fields (values as the person may read them). */
export function CardBody({ record, titleField, cardFields, fields }: { record: LayoutRecord; titleField?: string | null; cardFields?: string[]; fields: FieldMap }) {
  const label = (key: string) => fields.get(key)?.label ?? SYSTEM_LABELS[key] ?? key;
  return (
    <>
      <div className="rv-card-title">{recordTitle(record, titleField, fields)}</div>
      {record.number && <bdi dir="ltr" className="rv-card-number num">{record.number}</bdi>}
      {(cardFields ?? []).map((key) => {
        const text = fieldText(key, record, fields);
        return text ? (
          <div key={key} className="rv-card-field">
            <span className="muted">{label(key)}: </span>
            <span className={record.masked?.includes(key) ? "ltr muted" : undefined}>{text.length > 60 ? text.slice(0, 60) + "…" : text}</span>
          </div>
        ) : null;
      })}
    </>
  );
}

const SYSTEM_LABELS: Record<string, string> = {
  $number: "شماره", $title: "عنوان", $status: "وضعیت", $createdAt: "تاریخ ثبت", $updatedAt: "آخرین تغییر", $createdBy: "ثبت‌کننده",
  $owner: "مالک", $orgUnit: "واحد ثبت‌کننده", $updatedBy: "آخرین ویرایشگر",
};

/** Labels of fields and system fields. */
export const labelOf = (key: string, fields: FieldMap) => fields.get(key)?.label ?? SYSTEM_LABELS[key] ?? key;
