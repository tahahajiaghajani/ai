"use client";

import { useActionState } from "react";
import { openOrderWorks, saveOrder } from "@/app/actions/admin-orders";
import { ORDER_STATUSES, type OrderStatus } from "@/lib/types";
import { useAnswer } from "@/components/admin/client";
import { Field, Notice, ORDER_STATUS } from "@/components/admin/ui";
import type { OrderState } from "@/components/admin/orders/words";

/** The status of an order and the manager's own note: one small form, one button. */
export function OrderForm({ id, status, note }: { id: string; status: OrderStatus; note: string }) {
  const [state, action, pending] = useActionState<OrderState, FormData>(saveOrder, null);
  useAnswer(state);
  return (
    <form action={action} className="ad-fields ad-pp-form">
      <input type="hidden" name="id" value={id} />
      <Field label="وضعیت سفارش" hint={status === "cancelled" ? "بازگرداندن سفارشِ لغوشده، موجودیِ شمرده‌شده را دوباره کم می‌کند." : "با لغو سفارش، موجودیِ شمرده‌شدۀ کتاب‌ها به فروشگاه برمی‌گردد."}>
        <select className="ad-input" name="status" defaultValue={status} key={status}>
          {ORDER_STATUSES.map((s) => (
            <option key={s} value={s}>
              {ORDER_STATUS[s].label}
            </option>
          ))}
        </select>
      </Field>
      <Field label="یادداشت مدیر" hint="تنها در پنل دیده می‌شود؛ مشتری آن را نمی‌بیند.">
        <textarea className="ad-input" name="note" rows={4} maxLength={4000} defaultValue={note} dir="auto" />
      </Field>
      {state && !state.ok ? <Notice tone="warn" live title={state.error} /> : null}
      <div className="ad-pp-foot">
        <button type="submit" className="ad-btn" disabled={pending} aria-busy={pending || undefined}>
          {pending ? "در حال ذخیره…" : "ذخیره"}
        </button>
      </div>
    </form>
  );
}

/**
 * «بازکردن آثار دیجیتال این سفارش برای عضو»: one button; the answer says how many works were opened and stays
 * on the page (the lines above it are redrawn with their new state).
 */
export function OpenWorks({ id, closed, member }: { id: string; closed: number; member: string }) {
  const [state, action, pending] = useActionState<OrderState, FormData>(openOrderWorks, null);
  const n = (v: number) => v.toLocaleString("fa-IR");
  return (
    <form action={action} className="ad-pp-open">
      <input type="hidden" name="id" value={id} />
      {closed > 0 ? (
        <>
          <p>
            {n(closed)} اثر دیجیتالِ این سفارش هنوز برای «{member}» باز نیست. پس از دریافت وجه، با یک دکمه همه را در «کتابخانۀ من»ِ او بگذارید.
          </p>
          <button type="submit" className="ad-btn" disabled={pending} aria-busy={pending || undefined}>
            {pending ? "در حال بازکردن…" : "بازکردن آثار دیجیتال این سفارش برای عضو"}
          </button>
        </>
      ) : !state ? (
        <p>همۀ آثار دیجیتال این سفارش برای «{member}» باز است.</p>
      ) : null}
      {state ? (
        state.ok ? (
          <Notice tone="ok" live title={state.opened ? `${n(state.opened)} اثر برای «${member}» باز شد.` : "این آثار پیش‌تر برای عضو باز بوده است."}>
            {state.opened ? "از همین حالا در «کتابخانۀ من»ِ او دیده می‌شود." : undefined}
          </Notice>
        ) : (
          <Notice tone="warn" live title={state.error} />
        )
      ) : null}
    </form>
  );
}
