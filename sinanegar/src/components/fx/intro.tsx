"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { LogoWriting } from "@/components/fx/logo-writing";

/**
 * The first home-page view of a session opens on a white sheet on which the mark is written; then the sheet
 * lifts and the typewriter begins (it waits for html[data-intro] to go, see afterIntro in motion.ts). The boot
 * script decides before the first paint, so there is no flash; any click, key or scroll skips the writing, the
 * page behind the sheet never moves, and a timer ends it if the artwork cannot load.
 */
export function Intro({ label, alt }: { label: string; alt: string }) {
  const [on, setOn] = useState(false);
  const [out, setOut] = useState(false);
  const [skip, setSkip] = useState(0);
  const ended = useRef(false);

  const leave = useCallback((pause: number) => {
    if (ended.current) return;
    ended.current = true;
    window.setTimeout(() => {
      setOut(true);
      window.setTimeout(() => {
        // whatever happened behind the sheet, the page opens at its top, where the typewriter waits
        if (window.scrollY) window.scrollTo(0, 0);
        delete document.documentElement.dataset.intro;
        try {
          sessionStorage.setItem("sn-intro", "1");
        } catch {}
      }, 520);
    }, pause);
  }, []);

  useEffect(() => {
    if (!document.documentElement.dataset.intro) return;
    setOn(true);
    const hurry = () => {
      if (!ended.current) setSkip((s) => s + 1);
    };
    const failsafe = window.setTimeout(() => leave(0), 8000);
    window.addEventListener("keydown", hurry);
    window.addEventListener("wheel", hurry, { passive: true });
    window.addEventListener("touchmove", hurry, { passive: true });
    return () => {
      window.clearTimeout(failsafe);
      window.removeEventListener("keydown", hurry);
      window.removeEventListener("wheel", hurry);
      window.removeEventListener("touchmove", hurry);
    };
  }, [leave]);

  return (
    <div className={`intro${out ? " out" : ""}`} aria-hidden="true" onClick={() => setSkip((s) => s + 1)}>
      {on ? <LogoWriting play="now" duration={2900} skip={skip} onDone={() => leave(skip > 0 ? 80 : 480)} alt={alt} /> : null}
      <span className="intro-skip">{label}</span>
    </div>
  );
}
