// Keyboard shortcuts of pages: Ctrl+S saves, as the page's «ذخیره» does, with what the field being edited settles to.
import { useEffect, useLayoutEffect, useRef } from "react";

/**
 * Leaves the field the person is in, as a press elsewhere on the page would: whatever the field does when it is left is
 * done — one that writes on blur writes (the designers' names and keys), a date input settles (text it refuses brings back
 * the value the person began with, its calendar closes). Focus goes to the page.
 */
export function leaveField() {
  const el = document.activeElement;
  if (el instanceof HTMLElement && (el.matches("input, textarea, select") || el.closest(".raval-calendar"))) el.blur();
}

/**
 * Ctrl+S (⌘S) saves, as the page's «ذخیره» does — by the key's place too, so also on the Persian layout («س»). A shortcut
 * moves no focus, so the field being edited is left first, and the save runs once the page holds what leaving it changed:
 * on the next task, with the latest save the page has rendered — not the one in hand when the key came, whose state is
 * from before (a form designer's default date typed on the way to text the field refuses, saved as the draft's).
 */
export function useSaveShortcut(save: () => unknown) {
  const latest = useRef(save);
  useLayoutEffect(() => {
    latest.current = save;
  });
  useEffect(() => {
    let later: ReturnType<typeof setTimeout> | undefined;
    const onKey = (e: KeyboardEvent) => {
      if (!(e.ctrlKey || e.metaKey) || (e.code !== "KeyS" && e.key?.toLowerCase() !== "s")) return;
      e.preventDefault();
      leaveField();
      later = setTimeout(() => latest.current());
    };
    window.addEventListener("keydown", onKey);
    return () => {
      window.removeEventListener("keydown", onKey);
      clearTimeout(later);                                       // the page has gone: nothing of it to save
    };
  }, []);
}
