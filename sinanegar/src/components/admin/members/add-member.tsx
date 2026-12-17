"use client";

import Link from "next/link";
import { useActionState, useState } from "react";
import { createMember } from "@/app/actions/admin-members";
import { Field, Notice } from "@/components/admin/ui";
import { PasswordSlip } from "@/components/admin/members/slip";
import type { MemberState } from "@/components/admin/orders/words";

/**
 * «افزودن عضو»: for someone who ordered by telephone, or whom the manager wants to give a work to. The answer
 * is the slip with the temporary password, in place of the form.
 */
export function AddMember() {
  // «افزودن عضو دیگر» starts a clean form
  const [round, setRound] = useState(0);
  return <AddForm key={round} again={() => setRound((n) => n + 1)} />;
}

function AddForm({ again }: { again: () => void }) {
  const [state, action, pending] = useActionState<MemberState, FormData>(createMember, null);
  const bad = (f: string) => (state && !state.ok && state.field === f ? state.error : null);
  const typed = state && !state.ok ? state.typed : undefined;

  if (state?.ok && state.password && state.id)
    return (
      <div className="ad-pp-made">
        <PasswordSlip fresh name={state.name ?? ""} phone={state.phone ?? ""} password={state.password} />
        <div className="ad-pp-foot">
          <Link href={`/admin/members/${state.id}`} className="ad-btn">
            بازکردن آثار برای این عضو
          </Link>
          <button type="button" className="ad-btn ad-btn-quiet" onClick={again}>
            افزودن عضو دیگر
          </button>
        </div>
      </div>
    );

  return (
    <form action={action} className="ad-fields ad-pp-form">
      <Field label="نام و نام خانوادگی" required error={bad("name")} half>
        <input className="ad-input" name="name" required minLength={2} maxLength={80} defaultValue={typed?.name} autoComplete="off" autoFocus />
      </Field>
      <Field label="شمارۀ همراه" required error={bad("phone")} hint="عضو با همین شماره وارد می‌شود." half>
        <input className="ad-input ltr" dir="ltr" name="phone" required inputMode="tel" maxLength={30} placeholder="09…" defaultValue={typed?.phone} autoComplete="off" />
      </Field>
      <Field label="ایمیل" error={bad("email")} hint="اختیاری" half>
        <input className="ad-input ltr" dir="ltr" name="email" type="email" maxLength={254} defaultValue={typed?.email} autoComplete="off" />
      </Field>
      {state && !state.ok && !state.field ? <Notice tone="warn" live title={state.error} /> : null}
      <div className="ad-pp-foot">
        <button type="submit" className="ad-btn" disabled={pending} aria-busy={pending || undefined}>
          {pending ? "در حال ساختن…" : "ساختن حساب"}
        </button>
        <Link href="/admin/members" className="ad-btn ad-btn-quiet">
          انصراف
        </Link>
      </div>
    </form>
  );
}
