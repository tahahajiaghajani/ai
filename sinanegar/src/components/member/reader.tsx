"use client";

import { useEffect, useLayoutEffect, useRef, useSyncExternalStore } from "react";
import { onScrollFrame } from "@/components/fx/motion";

/**
 * The two small helpers of the reading page. The text itself is server-rendered and needs neither: without
 * JavaScript the line simply stays unseen and the size buttons are not drawn (member.css).
 */

/** a thin line under the header: how much of the text (#read-text) has come into view */
export function ReadProgress() {
  const line = useRef<HTMLSpanElement>(null);
  useEffect(
    () =>
      onScrollFrame(() => {
        const text = document.getElementById("read-text");
        if (!text || !line.current) return;
        const r = text.getBoundingClientRect();
        const p = r.height > 0 ? Math.min(1, Math.max(0, (window.innerHeight - r.top) / r.height)) : 0;
        line.current.style.inlineSize = `${(p * 100).toFixed(2)}%`;
      }),
    [],
  );
  return (
    <div className="read-progress" aria-hidden="true">
      <span ref={line} />
    </div>
  );
}

/**
 * The size of the reading text: five steps, the reader's choice kept in this browser. It is a variable on the
 * root element (member.css multiplies the text's size by it), written by three hands: a line of script in the
 * server's HTML, so a page that is opened afresh is already in the reader's size at its first paint; the
 * component when it arrives by a link; and the buttons.
 */
const SIZES = [0.88, 1, 1.14, 1.3, 1.48];
const NORMAL = 1;
const KEY = "sn-read-size";
const BOOT = `try{var s=${JSON.stringify(SIZES)}[localStorage.getItem(${JSON.stringify(KEY)})];if(s)document.documentElement.style.setProperty("--read-scale",s)}catch(e){}`;

const watchers = new Set<() => void>();
/** this visit's choice, for a browser that keeps nothing */
let chosen: number | null = null;

function watch(fn: () => void) {
  watchers.add(fn);
  return () => {
    watchers.delete(fn);
  };
}
function stored(): number {
  if (chosen != null) return chosen;
  try {
    const raw = localStorage.getItem(KEY);
    const n = raw == null ? -1 : Number(raw);
    if (Number.isInteger(n) && n >= 0 && n < SIZES.length) return n;
  } catch {}
  return NORMAL;
}
const apply = (n: number) => document.documentElement.style.setProperty("--read-scale", String(SIZES[n]));
function choose(n: number) {
  chosen = n;
  try {
    localStorage.setItem(KEY, String(n));
  } catch {}
  apply(n);
  watchers.forEach((fn) => fn());
}
const never = () => () => {};

/** smaller / larger type for the text */
export function ReadTools({ letter, labels }: { letter: string; labels: { size: string; smaller: string; larger: string } }) {
  const step = useSyncExternalStore(watch, stored, () => NORMAL);
  /** true in the server's HTML and while React takes it over: a script React makes in the browser never runs */
  const fromServer = useSyncExternalStore(never, () => false, () => true);
  useLayoutEffect(() => apply(stored()), []);
  return (
    <>
      {fromServer ? <script dangerouslySetInnerHTML={{ __html: BOOT }} /> : null}
      <div className="read-tools" role="group" aria-label={labels.size}>
        <button type="button" onClick={() => choose(step - 1)} disabled={step === 0} aria-label={labels.smaller} title={labels.smaller}>
          <span aria-hidden="true">{letter}</span>
        </button>
        <button type="button" onClick={() => choose(step + 1)} disabled={step === SIZES.length - 1} aria-label={labels.larger} title={labels.larger}>
          <span aria-hidden="true">{letter}</span>
        </button>
      </div>
    </>
  );
}
