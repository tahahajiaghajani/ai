"use client";

import { useEffect, useLayoutEffect, useRef, useState, useTransition } from "react";
import type { Result } from "@/lib/action";

type Toast = { id: number; ok: boolean; text: string };

export function toast(ok: boolean, text: string) {
  window.dispatchEvent(new CustomEvent("celin:toast", { detail: { ok, text } }));
}

/** The toaster's distance from the foot of the screen (bottom-5). */
const FOOT_GAP = 20;

/**
 * Whether the messages go to the top of the screen: while a modal dialog is open and the room under its box is too
 * small for them (a phone, where the box reaches almost to the foot), they would sit on its buttons.
 */
function overDialogFoot(el: HTMLElement): boolean {
  const dialog = document.querySelector("dialog:modal");
  if (!dialog) return false;
  const box = (dialog.firstElementChild ?? dialog).getBoundingClientRect();
  return window.innerHeight - box.bottom < el.offsetHeight + FOOT_GAP;
}

/**
 * The panel's messages, at the foot of the screen — or at its top while a modal dialog leaves no room for them under
 * its box (overDialogFoot), so they never cover the dialog's buttons. A manual popover, open from the start (an empty
 * strip that lets clicks through), so its live region is there before any message and screen readers read each one;
 * shown again when a message arrives while a modal dialog is open, so it is drawn in the top layer above that dialog
 * (and its blurred backdrop) instead of under it.
 */
export function Toaster() {
  const [items, setItems] = useState<Toast[]>([]);
  const [top, setTop] = useState(false);
  const ref = useRef<HTMLDivElement>(null);
  const shown = useRef(0);
  // before the browser paints, so a message never shows for a moment on the dialog's buttons
  useLayoutEffect(() => {
    const el = ref.current;
    const added = items.length > 0 && items[items.length - 1].id !== shown.current;
    shown.current = items.length ? items[items.length - 1].id : 0;
    if (!el || typeof el.showPopover !== "function") return;
    try {
      // shown again, it goes above whatever entered the top layer since (a dialog opened after it); with no dialog open it
      // is left as it is, so its live region stays put
      if (added && el.matches(":popover-open") && document.querySelector("dialog:modal")) el.hidePopover();
      if (!el.matches(":popover-open")) el.showPopover();
    } catch {
      // detached, or popovers not supported after all: the messages still show, as a fixed block
    }
    if (added) setTop(overDialogFoot(el));
  }, [items]);
  useEffect(() => {
    let n = 0;
    const on = (e: Event) => {
      const { ok, text } = (e as CustomEvent<{ ok: boolean; text: string }>).detail;
      const id = ++n;
      setItems((x) => [...x, { id, ok, text }]);
      setTimeout(() => setItems((x) => x.filter((t) => t.id !== id)), ok ? 3200 : 7000);
    };
    window.addEventListener("celin:toast", on);
    return () => window.removeEventListener("celin:toast", on);
  }, []);
  return (
    // the popover's own browser styles (inset 0, margin auto, a border, a canvas ground) are set back to the panel's;
    // closed (until its first effect opens it), the browser hides it (no display class outside :popover-open)
    <div
      ref={ref}
      popover="manual"
      aria-live="polite"
      className={`pointer-events-none fixed inset-x-0 ${top ? "top-2 bottom-auto" : "top-auto bottom-5"} z-[100] m-0 h-auto w-auto max-w-none overflow-visible border-0 bg-transparent p-0 px-4 text-ink [&:popover-open]:flex [&:popover-open]:flex-col [&:popover-open]:items-center [&:popover-open]:gap-2`}
    >
      {items.map((t) => (
        <div key={t.id} className={`pointer-events-auto mx-auto flex w-fit max-w-lg animate-fade-in items-start gap-2.5 border bg-white px-5 py-3 text-sm shadow-[0_10px_40px_rgb(20_17_15/0.14)] ${t.ok ? "border-line" : "border-danger/40"}`}>
          <span className={`mt-1 size-1.5 shrink-0 rounded-full ${t.ok ? "bg-success" : "bg-danger"}`} />
          <span>{t.text}</span>
        </div>
      ))}
    </div>
  );
}

/**
 * Runs a Server Action with pending state and a toast. `silent`: no toast for a success; `inline`: none for an error
 * either (the caller shows it, e.g. in its dialog). onError also gets the failed answer itself (undefined when the
 * server could not be reached).
 */
export function useAction() {
  const [pending, start] = useTransition();
  const run = <R extends Result>(
    fn: () => Promise<R>,
    opts: { silent?: boolean; inline?: boolean; onOk?: (r: Extract<R, { ok: true }>) => void; onError?: (error: string, r?: Extract<R, { ok: false }>) => void } = {},
  ) =>
    start(async () => {
      try {
        const r = await fn();
        if (r.ok) {
          if (!opts.silent) toast(true, r.message ?? "انجام شد.");
          opts.onOk?.(r as Extract<R, { ok: true }>);
        } else {
          if (!opts.inline) toast(false, r.error);
          opts.onError?.(r.error, r as Extract<R, { ok: false }>);
        }
      } catch (e) {
        const msg = e instanceof Error && e.message ? "ارتباط با سرور برقرار نشد؛ دوباره امتحان کنید." : "خطا";
        if (!opts.inline) toast(false, msg);
        opts.onError?.(msg);
      }
    });
  return { pending, run };
}
