"use client";

import { unstable_rethrow } from "next/navigation";
import { useCallback, useEffect, useRef, useState, useSyncExternalStore, useTransition, type ReactNode } from "react";
import type { Result } from "@/lib/types";

/**
 * The interactive pieces every panel page shares: toast() · useAction (a Server Action from a button) ·
 * ConfirmButton (asks first) · Switch (saves at a click) · useAnswer + SaveBar (the foot of a form) · useUnsaved
 * + mayLeave (unsaved work is asked about before it is left) · Flash (a word after a redirect).
 * Plain pieces — Page, Tabs, Block, Details, Pill, Notice, Empty, NoDb, Field — are in components/admin/ui.tsx;
 * ImageInput, ImagesInput and FileInput in components/admin/upload.tsx.
 */

// ───────── toast ─────────

type Toast = { id: number; text: string; tone: "ok" | "bad" };
const NONE: Toast[] = [];
let toasts: Toast[] = NONE;
let seq = 0;
const listeners = new Set<() => void>();
const emit = () => listeners.forEach((fn) => fn());
const watch = (fn: () => void) => {
  listeners.add(fn);
  return () => {
    listeners.delete(fn);
  };
};

/**
 * A passing word at the foot of the screen, from anywhere in the panel: toast("ذخیره شد.") or
 * toast("انجام نشد.", "bad"). The shell mounts the <Toaster /> that shows (and announces) it.
 */
export function toast(text: string, tone: "ok" | "bad" = "ok") {
  const id = ++seq;
  toasts = [...toasts.slice(-2), { id, text, tone }];
  emit();
  window.setTimeout(
    () => {
      toasts = toasts.filter((t) => t.id !== id);
      emit();
    },
    tone === "bad" ? 7000 : 3200,
  );
}

export function Toaster() {
  const list = useSyncExternalStore(watch, () => toasts, () => NONE);
  return (
    <div className="ad-toasts" role="status" aria-live="polite">
      {list.map((t) => (
        <div key={t.id} className="ad-toast" data-tone={t.tone}>
          {t.text}
        </div>
      ))}
    </div>
  );
}

// ───────── running an action from a button ─────────

const FAILED = "انجام نشد. اتصال اینترنت را بررسی کنید و دوباره بیازمایید.";

/**
 * Runs a Server Action that answers a Result:
 *   const [run, pending] = useAction();
 *   <button className="ad-btn" disabled={pending} onClick={() => run(() => setOrderStatus(id, "sent"), "وضعیت ثبت شد.")}>
 * A refusal (or a network failure) becomes a toast; a success shows `done`, or the Result's own message.
 * `then` runs after a success (close a dialog, clear a field).
 */
export function useAction(): [(fn: () => Promise<Result | void>, done?: string, then?: () => void) => void, boolean] {
  const [pending, start] = useTransition();
  const run = useCallback((fn: () => Promise<Result | void>, done?: string, then?: () => void) => {
    start(async () => {
      try {
        const res = await fn();
        if (res && !res.ok) return toast(res.error, "bad");
        const said = done ?? (res ? res.message : undefined);
        if (said) toast(said);
        then?.();
      } catch (e) {
        // a redirect() inside the action travels as an exception: let the router have it
        unstable_rethrow(e);
        toast(FAILED, "bad");
      }
    });
  }, []);
  return [run, pending];
}

// ───────── a button that asks first ─────────

/**
 * For anything that cannot be undone:
 *   <ConfirmButton label="پاک‌کردن" title="این سفارش پاک شود؟" text="این کار بازگشت ندارد." confirm="پاک شود"
 *     action={() => deleteOrder(id)} />
 * `action` answers a Result (or redirects). className defaults to the quiet danger button.
 */
export function ConfirmButton({ label, title, text, confirm = "بله، انجام شود", cancel = "انصراف", action, done, className = "ad-btn ad-btn-danger", disabled = false }: { label: ReactNode; title: string; text?: ReactNode; confirm?: string; cancel?: string; action: () => Promise<Result | void>; done?: string; className?: string; disabled?: boolean }) {
  const box = useRef<HTMLDialogElement>(null);
  const [run, pending] = useAction();
  return (
    <>
      <button type="button" className={className} disabled={disabled || pending} aria-busy={pending || undefined} onClick={() => box.current?.showModal()}>
        {label}
      </button>
      <dialog ref={box} className="ad-dialog" aria-label={title}>
        <h2>{title}</h2>
        <p>{text}</p>
        <div className="ad-dialog-foot">
          {/* the harmless choice comes first and takes the focus */}
          <button type="button" className="ad-btn ad-btn-line" autoFocus onClick={() => box.current?.close()}>
            {cancel}
          </button>
          <button
            type="button"
            className="ad-btn"
            onClick={() => {
              box.current?.close();
              run(action, done);
            }}
          >
            {confirm}
          </button>
        </div>
      </dialog>
    </>
  );
}

// ───────── a one-click switch ─────────

/**
 * A switch that saves as it is flipped (a list row's «در سایت», a setting):
 *   <Switch checked={row.published} label="نمایش «…» در سایت" action={(on) => setEntityFlag("items", row.id, "published", on)} />
 * It flips at once, follows the server's answer, and flips back (with a toast) when the action refuses.
 */
export function Switch({ checked, label, action, disabled = false }: { checked: boolean; label: string; action: (on: boolean) => Promise<Result | void>; disabled?: boolean }) {
  const [on, setOn] = useState(checked);
  const [pending, start] = useTransition();
  // the page was redrawn with what the database now holds
  useEffect(() => setOn(checked), [checked]);

  const flip = () => {
    if (pending) return;
    const next = !on;
    setOn(next);
    start(async () => {
      try {
        const res = await action(next);
        if (res && !res.ok) {
          setOn(!next);
          toast(res.error, "bad");
        }
      } catch (e) {
        unstable_rethrow(e);
        setOn(!next);
        toast(FAILED, "bad");
      }
    });
  };
  return <button type="button" role="switch" className="ad-switch" aria-checked={on} aria-label={label} title={label} aria-busy={pending || undefined} disabled={disabled} onClick={flip} />;
}

// ───────── unsaved work ─────────

let unsaved = 0;
/** when the manager last agreed to leave (or opened something outside the page): the browser's own question is not put on top */
let agreed = 0;

/**
 * Keeps unsaved work from being lost by a slip: while `dirty` is true, closing the tab asks first, and so does
 * any link of the panel that leads elsewhere (the shell asks mayLeave() before it lets a link through).
 *   const dirty = stamp(values) !== saved;   useUnsaved(dirty);
 */
export function useUnsaved(dirty: boolean) {
  useEffect(() => {
    if (!dirty) return;
    unsaved += 1;
    const leave = (ev: BeforeUnloadEvent) => {
      if (Date.now() - agreed > 2000) ev.preventDefault();
    };
    window.addEventListener("beforeunload", leave);
    return () => {
      unsaved -= 1;
      window.removeEventListener("beforeunload", leave);
    };
  }, [dirty]);
}

/** true when nothing on the page is unsaved, or the manager agrees to leave it behind */
export function mayLeave(): boolean {
  if (unsaved <= 0) return true;
  if (!window.confirm("تغییرهای این صفحه ذخیره نشده است. بدون ذخیره می‌روید؟")) return false;
  agreed = Date.now();
  return true;
}

/** a link to the telephone or the mail takes nothing away, though the browser announces it as leaving: no question then */
export function staying() {
  agreed = Date.now();
}

// ───────── the foot of a form ─────────

/**
 * Says what a form's action answered — the state of useActionState, a Result or null: a passing word when it
 * went through, a longer one when it was refused.   useAnswer(state);
 * (A refusal that names a field is also shown at the field: <Field error={state.field === "name" ? state.error : null}>.)
 */
export function useAnswer(state: Result | null | undefined, done?: string) {
  useEffect(() => {
    if (!state) return;
    if (state.ok) toast(done ?? state.message ?? "ذخیره شد.");
    else toast(state.error, "bad");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [state]);
}

/**
 * The bar that stays at the foot of a form: the button that saves, a quiet word about the state, and — far from
 * the rest — whatever cannot be undone (children).
 *   const [state, action, pending] = useActionState(saveContact, null);
 *   useAnswer(state);
 *   <form action={action}> … <SaveBar pending={pending} /> </form>
 * `note` is the quiet word («تغییرهای ذخیره‌نشده»); tone "ok" or "dirty" puts a dot before it.
 */
export function SaveBar({ pending, label = "ذخیره", busy = "در حال ذخیره…", disabled = false, note, tone, children }: { pending: boolean; label?: string; busy?: string; disabled?: boolean; note?: ReactNode; tone?: "ok" | "dirty"; children?: ReactNode }) {
  return (
    <div className="ad-savebar">
      <button type="submit" className="ad-btn" disabled={pending || disabled} aria-busy={pending || undefined}>
        {pending ? busy : label}
      </button>
      <span className="ad-state" data-tone={note ? tone : undefined} role="status">
        {note}
      </span>
      {children ? (
        <>
          <span className="ad-spacer" />
          {children}
        </>
      ) : null}
    </div>
  );
}

// ───────── a word after a redirect ─────────

/**
 * Says a word once when the page was opened with ?<param>=1 (an action redirected here) and takes the mark out
 * of the address, so a reload does not say it again:  <Flash param="deleted" text="پاک شد." />
 */
export function Flash({ param, text }: { param: string; text: string }) {
  useEffect(() => {
    const url = new URL(window.location.href);
    if (url.searchParams.get(param) !== "1") return;
    url.searchParams.delete(param);
    window.history.replaceState(null, "", url.pathname + url.search);
    toast(text);
  }, [param, text]);
  return null;
}
