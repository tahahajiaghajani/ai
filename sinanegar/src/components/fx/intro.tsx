"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { LogoWriting } from "@/components/fx/logo-writing";

/** the sheet is gone for this session: the page under it is free (its scrolling, the typewriter: see afterIntro) */
function lift() {
  delete document.documentElement.dataset.intro;
  try {
    sessionStorage.setItem("sn-intro", "1");
  } catch {}
}

/**
 * The first home-page view of a session opens on a white sheet on which the mark is written; then the sheet
 * lifts and the typewriter begins (it starts as html[data-intro] turns "out", see afterIntro in motion.ts). The boot
 * script decides before the first paint, so there is no flash; any click, key or scroll skips the writing, the
 * page behind the sheet never moves, and a timer ends it if the artwork cannot load.
 */
export function Intro({ label, alt }: { label: string; alt: string }) {
  const [on, setOn] = useState(false);
  const [out, setOut] = useState(false);
  const [skip, setSkip] = useState(0);
  const ended = useRef(false);
  const live = useRef(false);

  const leave = useCallback((pause: number) => {
    if (ended.current) return;
    ended.current = true;
    window.setTimeout(() => {
      setOut(true);
      // whatever happened behind the sheet, the page opens at its top, where the typewriter waits — unless the
      // address itself names a place further down (a shared link to a chapter)
      if (window.scrollY && !window.location.hash) window.scrollTo(0, 0);
      // the sheet fades: the typewriter may begin under it, so its first letter falls as the sheet goes
      const h = document.documentElement;
      if (h.dataset.intro) h.dataset.intro = "out";
      window.setTimeout(lift, 520);
    }, pause);
  }, []);

  useEffect(() => {
    if (!document.documentElement.dataset.intro) return;
    live.current = true;
    setOn(true);
    const hurry = () => {
      if (!ended.current) setSkip((s) => s + 1);
    };
    const failsafe = window.setTimeout(() => leave(0), 8000);
    window.addEventListener("keydown", hurry);
    window.addEventListener("wheel", hurry, { passive: true });
    window.addEventListener("touchmove", hurry, { passive: true });
    return () => {
      live.current = false;
      window.clearTimeout(failsafe);
      window.removeEventListener("keydown", hurry);
      window.removeEventListener("wheel", hurry);
      window.removeEventListener("touchmove", hurry);
      // taken away before it ended (a link followed from behind it, by a screen reader say), it must not keep the
      // next page shut. An effect that only ran again (development) is live once more by then
      window.setTimeout(() => {
        if (live.current || ended.current) return;
        ended.current = true;
        lift();
      });
    };
  }, [leave]);

  return (
    <div className={`intro${out ? " out" : ""}`} aria-hidden="true" onClick={() => setSkip((s) => s + 1)}>
      {on ? <LogoWriting play="now" duration={2900} skip={skip} onDone={() => leave(skip > 0 ? 80 : 480)} alt={alt} /> : null}
      <span className="intro-skip">{label}</span>
    </div>
  );
}
