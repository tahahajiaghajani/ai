"use client";

import { useActionState } from "react";
import { removeMember, resetMemberPassword, saveMember, setMemberBlocked } from "@/app/actions/admin-members";
import { ConfirmButton, useAnswer } from "@/components/admin/client";
import { Field, Notice, TrashIcon } from "@/components/admin/ui";
import { PasswordSlip } from "@/components/admin/members/slip";
import type { MemberState } from "@/components/admin/orders/words";

type M = { id: string; name: string; phone: string; email: string; note: string; status: "active" | "blocked" };

/** name, mobile, e-mail and the manager's own note about a member */
export function MemberForm({ m }: { m: M }) {
  const [state, action, pending] = useActionState<MemberState, FormData>(saveMember, null);
  useAnswer(state);
  const bad = (f: string) => (state && !state.ok && state.field === f ? state.error : null);
  const typed = state && !state.ok ? state.typed : undefined;
  return (
    <form action={action} className="ad-fields ad-pp-form">
      <input type="hidden" name="id" value={m.id} />
      <Field label="نام و نام خانوادگی" required error={bad("name")}>
        <input className="ad-input" name="name" required minLength={2} maxLength={80} defaultValue={typed?.name ?? m.name} autoComplete="off" />
      </Field>
      <Field label="شمارۀ همراه" required error={bad("phone")} hint="نام کاربری عضو همین شماره است.">
        <input className="ad-input ltr" dir="ltr" name="phone" required inputMode="tel" maxLength={30} defaultValue={typed?.phone ?? m.phone} autoComplete="off" />
      </Field>
      <Field label="ایمیل" error={bad("email")}>
        <input className="ad-input ltr" dir="ltr" name="email" type="email" maxLength={254} defaultValue={typed?.email ?? m.email} autoComplete="off" />
      </Field>
      <Field label="یادداشت مدیر" hint="تنها در پنل دیده می‌شود.">
        <textarea className="ad-input" name="note" rows={3} maxLength={2000} defaultValue={typed?.note ?? m.note} dir="auto" />
      </Field>
      {state && !state.ok && !state.field ? <Notice tone="warn" live title={state.error} /> : null}
      <div className="ad-pp-foot">
        <button type="submit" className="ad-btn" disabled={pending} aria-busy={pending || undefined}>
          {pending ? "در حال ذخیره…" : "ذخیره"}
        </button>
      </div>
    </form>
  );
}

/** what is done to an account rather than written in it: a new password, closing and opening it, deleting it */
export function MemberTools({ m }: { m: M }) {
  const [reset, resetAction, resetting] = useActionState<MemberState, FormData>(resetMemberPassword, null);
  const [block, blockAction, blocking] = useActionState<MemberState, FormData>(setMemberBlocked, null);
  useAnswer(block);
  const blocked = m.status === "blocked";
  return (
    <div className="ad-pp-tools">
      <form
        action={resetAction}
        onSubmit={(e) => {
          if (!window.confirm("گذرواژۀ کنونی این عضو از کار می‌افتد و عضو از همۀ دستگاه‌ها بیرون می‌رود. گذرواژۀ تازه ساخته شود؟")) e.preventDefault();
        }}
      >
        <input type="hidden" name="id" value={m.id} />
        <div>
          <b>گذرواژۀ تازه</b>
          <p>برای عضوی که گذرواژه‌اش را گم کرده است: گذرواژه‌ای موقت ساخته می‌شود و یک بار نمایش داده می‌شود.</p>
        </div>
        <button type="submit" className="ad-btn ad-btn-line ad-btn-small" disabled={resetting} aria-busy={resetting || undefined}>
          {resetting ? "در حال ساختن…" : "ساختن گذرواژۀ تازه"}
        </button>
        {reset?.ok && reset.password ? <PasswordSlip name={m.name} phone={m.phone} password={reset.password} /> : null}
        {reset && !reset.ok ? <Notice tone="warn" live title={reset.error} /> : null}
      </form>

      <form action={blockAction}>
        <input type="hidden" name="id" value={m.id} />
        <input type="hidden" name="blocked" value={blocked ? "0" : "1"} />
        <div>
          <b>{blocked ? "بازکردن حساب" : "بستن حساب"}</b>
          <p>{blocked ? "عضو دوباره می‌تواند وارد شود؛ آثاری که برایش باز بوده سر جای خود است." : "عضو بی‌درنگ از سایت بیرون می‌رود و تا بازشدن حساب نمی‌تواند وارد شود. آثار بازشده‌اش نگه داشته می‌شود."}</p>
        </div>
        <button type="submit" className="ad-btn ad-btn-line ad-btn-small" disabled={blocking} aria-busy={blocking || undefined}>
          {blocked ? "بازکردن حساب" : "بستن حساب"}
        </button>
      </form>

      <div>
        <div>
          <b>پاک‌کردن عضو</b>
          <p>حساب و آنچه برایش باز شده پاک می‌شود؛ سفارش‌هایش بدون پیوند به عضو می‌ماند.</p>
        </div>
        <ConfirmButton
          className="ad-btn ad-btn-danger ad-btn-small"
          label={
            <>
              <TrashIcon />
              پاک‌کردن
            </>
          }
          title={`«${m.name}» پاک شود؟`}
          text="حساب این عضو و دسترسی او به همۀ آثار برای همیشه پاک می‌شود. این کار بازگشت ندارد."
          confirm="پاک شود"
          action={() => removeMember(m.id)}
        />
      </div>
    </div>
  );
}
