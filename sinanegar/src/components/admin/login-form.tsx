"use client";

import { useActionState, useEffect, useRef, useState } from "react";
import { signIn } from "@/app/actions/admin";
import { Field } from "@/components/admin/ui";
import type { SignInState } from "@/components/admin/types";

const START: SignInState = {};

/** The one field of the door. It posts to the signIn action (and still does without JavaScript). */
export function LoginForm() {
  const [state, action, pending] = useActionState(signIn, START);
  const [shown, setShown] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  // a refused password: the field is emptied by the form, so the hands go straight back to it
  useEffect(() => {
    if (state.error) input.current?.focus();
  }, [state]);
  return (
    <form action={action}>
      {/* a name for the browser's password manager to file the password under */}
      <input type="text" name="username" autoComplete="username" defaultValue="sinanegar" hidden readOnly />
      <Field label="گذرواژۀ مدیریت" error={state.error}>
        <input ref={input} className="ad-input" type={shown ? "text" : "password"} name="password" dir="ltr" autoComplete="current-password" autoFocus required aria-invalid={state.error ? true : undefined} />
      </Field>
      <label className="ad-check">
        <input type="checkbox" checked={shown} onChange={(e) => setShown(e.target.checked)} />
        <span>نمایش گذرواژه</span>
      </label>
      <button type="submit" className="ad-btn" disabled={pending} aria-busy={pending || undefined}>
        {pending ? "در حال ورود…" : "ورود به پنل"}
      </button>
    </form>
  );
}
