"use client";

import { useEffect, useRef, useState } from "react";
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

const SIZES = [0.88, 1, 1.14, 1.3, 1.48];
const KEY = "sn-read-size";

/** smaller / larger type for the text, remembered in this browser */
export function ReadTools({ letter, labels }: { letter: string; labels: { size: string; smaller: string; larger: string } }) {
  const [step, setStep] = useState(1);
  useEffect(() => {
    try {
      const raw = localStorage.getItem(KEY);
      const n = raw == null ? -1 : Number(raw);
      if (Number.isInteger(n) && n >= 0 && n < SIZES.length) setStep(n);
    } catch {}
  }, []);
  useEffect(() => {
    document.getElementById("read-text")?.style.setProperty("--read-scale", String(SIZES[step]));
  }, [step]);
  const set = (n: number) => {
    setStep(n);
    try {
      localStorage.setItem(KEY, String(n));
    } catch {}
  };
  return (
    <div className="read-tools" role="group" aria-label={labels.size}>
      <button type="button" onClick={() => set(step - 1)} disabled={step === 0} aria-label={labels.smaller} title={labels.smaller}>
        <span aria-hidden="true">{letter}</span>
      </button>
      <button type="button" onClick={() => set(step + 1)} disabled={step === SIZES.length - 1} aria-label={labels.larger} title={labels.larger}>
        <span aria-hidden="true">{letter}</span>
      </button>
    </div>
  );
}
