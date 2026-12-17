"use client";

import { useEffect } from "react";
import { onScrollFrame } from "@/components/fx/motion";

/**
 * Marks [data-reveal] elements «in» once they enter the window (fx.css draws the entrance). Positions are
 * measured rather than observed: an IntersectionObserver never reports an element whose entrance is a clip-path
 * that hides it whole (the «sheet» and «type» entrances). The page is also watched for elements that arrive
 * later — a list drawn by a client island, the next page after a navigation — so nothing stays hidden.
 */
export function RevealObserver() {
  useEffect(() => {
    let raf = 0;
    const check = () => {
      raf = 0;
      const limit = window.innerHeight * 0.94;
      document.querySelectorAll<HTMLElement>("[data-reveal]:not([data-in])").forEach((el) => {
        const r = el.getBoundingClientRect();
        if (r.top < limit && r.bottom > 0 && (r.width > 0 || r.height > 0)) el.setAttribute("data-in", "");
      });
    };
    const ask = () => {
      if (!raf) raf = requestAnimationFrame(check);
    };
    const off = onScrollFrame(check);
    const seen = new MutationObserver(ask);
    seen.observe(document.body, { childList: true, subtree: true });
    return () => {
      off();
      seen.disconnect();
      cancelAnimationFrame(raf);
    };
  }, []);
  return null;
}
