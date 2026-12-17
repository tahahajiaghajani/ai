"use client";

import { useActionState } from "react";
import { removeRequest, saveRequest } from "@/app/actions/admin-requests";
import { REQUEST_STATUSES, type RequestStatus } from "@/lib/types";
import { ConfirmButton, useAnswer } from "@/components/admin/client";
import { Field, Notice, REQUEST_STATUS, TrashIcon } from "@/components/admin/ui";
import type { RequestState } from "@/components/admin/orders/words";

/** The status of a request or message, the manager's own note, and — far from the button that saves — its deletion. */
export function RequestForm({ id, status, note, hasFile }: { id: string; status: RequestStatus; note: string; hasFile: boolean }) {
  const [state, action, pending] = useActionState<RequestState, FormData>(saveRequest, null);
  useAnswer(state);
  return (
    <form action={action} className="ad-fields ad-pp-form">
      <input type="hidden" name="id" value={id} />
      <Field label="وضعیت">
        <select className="ad-input" name="status" defaultValue={status} key={status}>
          {REQUEST_STATUSES.map((s) => (
            <option key={s} value={s}>
              {REQUEST_STATUS[s].label}
            </option>
          ))}
        </select>
      </Field>
      <Field label="یادداشت مدیر" hint="تنها در پنل دیده می‌شود: چه پاسخی دادید، چه قراری گذاشتید.">
        <textarea className="ad-input" name="note" rows={5} maxLength={4000} defaultValue={note} dir="auto" />
      </Field>
      {state && !state.ok ? <Notice tone="warn" live title={state.error} /> : null}
      <div className="ad-pp-foot">
        <button type="submit" className="ad-btn" disabled={pending} aria-busy={pending || undefined}>
          {pending ? "در حال ذخیره…" : "ذخیره"}
        </button>
        <span className="ad-spacer" />
        <ConfirmButton
          label={
            <>
              <TrashIcon />
              پاک‌کردن
            </>
          }
          title="این درخواست پاک شود؟"
          text={hasFile ? "متن درخواست و پروندۀ پیوست آن برای همیشه پاک می‌شود." : "متن این درخواست برای همیشه پاک می‌شود."}
          confirm="پاک شود"
          action={() => removeRequest(id)}
        />
      </div>
    </form>
  );
}
