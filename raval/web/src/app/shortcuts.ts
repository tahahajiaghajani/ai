// Keyboard shortcuts of pages: Ctrl+S saves, as the page's «ذخیره» does, with what the field being edited settles to.
import { useEffect, useLayoutEffect, useRef } from "react";

/**
 * Asked of the element that has focus before a shortcut saves: a field that settles as on being left without losing the
 * focus does so and cancels the event — a date input (components/JalaliDateInput): its calendar closes, text it refuses
 * gives back the date the person began with, focus stays in its input.
 */
export const SETTLE_EVENT = "raval:settle";

/**
 * Settles the field the person is in, as leaving it would, and keeps them in it. A date input settles in place
 * (SETTLE_EVENT); any other input, text area or select is left — one that writes on blur writes (the designers' names and
 * keys) — and given the focus back at once, its text and caret as they were: what is typed next goes on in it, as before
 * the shortcut (left on the page, keys went nowhere, and «/» put them in the header's search). Returns that field, to be
 * given the focus back again should the save leave it too (the process designer's commits what is typed by leaving it).
 */
export function settleField(): HTMLElement | null {
  const el = document.activeElement;
  if (!(el instanceof HTMLElement) || el === document.body) return null;
  const ask = new Event(SETTLE_EVENT, { bubbles: true, cancelable: true });
  el.dispatchEvent(ask);
  if (ask.defaultPrevented || !el.matches("input, textarea, select")) return null;
  el.blur();
  if (el.isConnected) el.focus({ preventScroll: true });
  return el;
}

/** Ctrl+S (⌘S), by the key or by its place (the Persian layout's «س»); not with Alt: AltGr is Ctrl+Alt (Polish «ś»). */
const isSave = (e: KeyboardEvent) =>
  (e.ctrlKey || e.metaKey) && !e.altKey && (e.code === "KeyS" || e.key?.toLowerCase() === "s");

/**
 * Ctrl+S (⌘S) saves, as the page's «ذخیره» does, also on the Persian layout. A shortcut moves no focus, so the field being
 * edited is settled first (settleField), and the save runs once the page holds what that changed: on the next task, with
 * the latest save the page has rendered — not the one in hand when the key came, whose state is from before (a form
 * designer's default date typed on the way to text the field refuses, saved as the draft's).
 *
 * One save at a time, as the button's: a key held down saves once, and Ctrl+S pressed while a save is on its way saves
 * once more after it, with what it got (a form's new revision) — two at once carried the same revision, and the second
 * was refused as someone else's save. A save refused (one that answers false) is not followed by another.
 */
export function useSaveShortcut(save: () => unknown) {
  const latest = useRef(save);
  useLayoutEffect(() => {
    latest.current = save;
  });
  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | undefined;      // a save asked for, on the next task
    let running = false;                                       // a save on its way
    let again = false;                                         // Ctrl+S while it was
    let back: HTMLElement | null = null;                       // the field to give the focus back to
    let gone = false;
    const finish = (ok: boolean) => {
      running = false;
      if (again && ok && !gone) timer = setTimeout(run);
      else back = null;
      again = false;
    };
    const run = () => {
      timer = undefined;
      running = true;
      let done: unknown;
      try {
        done = latest.current();
      } catch (e) {
        done = Promise.reject(e);
      } finally {
        if (back?.isConnected && (!document.activeElement || document.activeElement === document.body)) back.focus({ preventScroll: true });
        back = null;
      }
      Promise.resolve(done).then((ok) => finish(ok !== false), (e) => { finish(false); throw e; });
    };
    const onKey = (e: KeyboardEvent) => {
      if (!isSave(e)) return;
      e.preventDefault();                                      // never the browser's own «save page»
      if (e.repeat) return;
      back = settleField() ?? back;
      if (running) again = true;
      else if (timer === undefined) timer = setTimeout(run);   // one asked for already reads the page as it will be
    };
    window.addEventListener("keydown", onKey);
    return () => {
      gone = true;
      window.removeEventListener("keydown", onKey);
      clearTimeout(timer);                                     // the page has gone: nothing of it to save
    };
  }, []);
}
