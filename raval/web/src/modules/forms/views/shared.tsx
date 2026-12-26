// Pieces the board, calendar and timeline share: moves (PATCH) with the server's Persian messages, the card's body.
import { useCallback, useLayoutEffect, useRef, type RefObject } from "react";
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
 * What became of a move. done: the server's answer; latest says no later move of the record waits for it, so the layout
 * shows it (a later one's answer replaces it otherwise). refused: the person read why and the layout loads again (the
 * caller puts the card back). dropped: never sent, as an earlier move of the record was refused or took it out of what
 * the person may read (that move's caller has put the layout right).
 */
export type MoveOutcome = { kind: "done"; result: PatchResult; latest: boolean } | { kind: "refused" } | { kind: "dropped" };

/**
 * Moves of a layout: PATCH /forms/{id}/records/{rid} with the version of the record the person moved. Moves of one record
 * run one after another, each with the newest version an answer gave, so a second drag before the first answer is no
 * conflict with oneself. A refused move shows why and loads the layout again; a done one marks the other lists of the
 * form stale.
 */
export function useMove(formId: string) {
  const { message } = App.useApp();
  const qc = useQueryClient();
  const queues = useRef(new Map<string, { tail: Promise<boolean>; waiting: number }>());
  const versions = useRef(new Map<string, number>());
  return useCallback((record: LayoutRecord, set: Record<string, unknown>): Promise<MoveOutcome> => {
    if (Object.keys(set).length === 0) return Promise.resolve({ kind: "dropped" });
    const queue = queues.current.get(record.id) ?? { tail: Promise.resolve(true), waiting: 0 };
    queues.current.set(record.id, queue);
    queue.waiting += 1;
    const outcome = queue.tail.then(async (go): Promise<MoveOutcome> => {
      try {
        if (!go) return { kind: "dropped" };
        const expectedVersion = Math.max(record.version, versions.current.get(record.id) ?? 0);
        try {
          const r = await api.patch<PatchResult>(`/forms/${formId}/records/${record.id}`, { set, expectedVersion });
          if (typeof r.version === "number") versions.current.set(record.id, r.version);
          qc.invalidateQueries({ queryKey: ["records", formId], refetchType: "none" });
          qc.invalidateQueries({ queryKey: ["record", record.id] });
          qc.invalidateQueries({ queryKey: ["record-history", record.id] });
          return { kind: "done", result: r, latest: !r.readable || queue.waiting === 1 };
        } catch (e) {
          message.error(moveError(e));
          qc.invalidateQueries({ queryKey: ["records", formId] });
          return { kind: "refused" };
        }
      } finally {
        queue.waiting -= 1;
        if (queue.waiting === 0 && queues.current.get(record.id) === queue) queues.current.delete(record.id);
      }
    });
    queue.tail = outcome.then((o) => o.kind === "done" && o.result.readable);
    return outcome;
  }, [formId, message, qc]);
}

/**
 * The focus of a record moved from the keyboard (or its menu): its element mounts afresh where it now is, so the focus is
 * put back on it there — then the next Alt+arrow moves it on. keep(id) before each change that moves it (the move, the
 * server's answer, a refused move put back); the element is the first one under root whose data-id is the record's.
 * Nothing happens when the focus has gone to something else meanwhile, unless forced (a menu of the record had it).
 */
export function useKeepFocus(root: RefObject<HTMLElement | null>) {
  const pending = useRef<string | null>(null);
  useLayoutEffect(() => {
    const id = pending.current;
    if (!id) return;
    pending.current = null;
    const el = [...(root.current?.querySelectorAll<HTMLElement>("[data-id]") ?? [])].find((x) => x.dataset.id === id);
    if (el && document.activeElement !== el) el.focus();
  });
  return useCallback((id: string, force = false) => {
    let active = document.activeElement as HTMLElement | null;
    const lost = !active || active === document.body || !active.isConnected;
    while (active && active.dataset?.id !== id) active = active.parentElement;
    if (force || lost || active) pending.current = id;
  }, []);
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
  $owner: "مالک", $orgUnit: "واحد ثبت‌کننده", $updatedBy: "آخرین ویرایشگر", $resolvedAt: "تاریخ انجام",
};

/** Labels of fields and system fields. */
export const labelOf = (key: string, fields: FieldMap) => fields.get(key)?.label ?? SYSTEM_LABELS[key] ?? key;
