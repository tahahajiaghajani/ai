"use client";

import { useEffect, useRef, type ReactNode, type RefObject } from "react";
import { useFormStatus } from "react-dom";

/**
 * The quiet defences of a public form (see lib/guard.ts): a field people never see and the time the form took to
 * fill in. Put <Guard /> inside the <form>; the action reads both with `guarded(form)`. The time is stamped by a
 * script; a form sent without JavaScript carries none and is judged by the hidden field alone.
 */
export function Guard() {
  const box = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const form = box.current?.closest("form");
    if (!form) return;
    const started = performance.now();
    const stamp = (e: FormDataEvent) => e.formData.set("elapsed", String(Math.round(performance.now() - started)));
    form.addEventListener("formdata", stamp);
    return () => form.removeEventListener("formdata", stamp);
  }, []);
  return (
    <div ref={box} className="hp" aria-hidden="true">
      <label>
        Website
        <input type="text" name="website" tabIndex={-1} autoComplete="off" defaultValue="" />
      </label>
    </div>
  );
}

/**
 * For the <form> of a sheet with an action: after a refusal the cursor goes to the refused field, so the
 * correction starts where the mistake is; a refusal about no field (or about one that cannot take the cursor)
 * leaves it on the sending button, where it was, instead of letting it fall to the top of the page.
 */
export function useRefusal(state: { error?: string; field?: string } | null | undefined): RefObject<HTMLFormElement | null> {
  const form = useRef<HTMLFormElement>(null);
  useEffect(() => {
    if (!state?.error) return;
    const field = state.field ? form.current?.querySelector<HTMLElement>(`[name="${state.field}"]:not([type="hidden"])`) : null;
    (field ?? form.current?.querySelector<HTMLElement>('button[type="submit"]'))?.focus();
  }, [state]);
  return form;
}

/**
 * A labelled control. `children` is the control itself (an <input className="input">, a <textarea>, a <select>);
 * `mark` is the word shown for an optional field, `error` the message under a refused one.
 */
export function Field({ label, required = false, mark, hint, error, className = "", children }: { label: string; required?: boolean; mark?: string; hint?: ReactNode; error?: string | null; className?: string; children: ReactNode }) {
  return (
    <label className={`field ${className}`} data-bad={error ? "" : undefined}>
      <span>
        {label}
        {required ? <em aria-hidden="true"> *</em> : mark ? <i> ({mark})</i> : null}
      </span>
      {children}
      {error ? (
        <small className="bad" role="alert">
          {error}
        </small>
      ) : hint ? (
        <small>{hint}</small>
      ) : null}
    </label>
  );
}

/** the sending button of a form with an action: it waits, and says so, while the action runs */
export function Submit({ children, busy, className = "btn", disabled = false }: { children: ReactNode; busy: string; className?: string; disabled?: boolean }) {
  const { pending } = useFormStatus();
  return (
    <button type="submit" className={className} disabled={pending || disabled} aria-busy={pending || undefined}>
      {pending ? busy : children}
    </button>
  );
}

/** the message of a refused form, announced to screen readers */
export function FormError({ message }: { message?: string | null }) {
  return message ? (
    <p className="form-error" role="alert">
      {message}
    </p>
  ) : null;
}
