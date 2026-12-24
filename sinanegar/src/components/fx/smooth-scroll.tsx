"use client";

import { useEffect } from "react";
import { usePathname } from "next/navigation";
import { afterIntro, useMotion } from "@/components/fx/motion";

/** after the white sheet of a first visit, the wheel scrolls again once it has been still this long… */
const QUIET = 220;
/** …or after this, at the latest */
const MOST = 1400;

/**
 * Eased wheel scrolling on desktops (Lenis), so the scroll-driven scenes glide instead of stepping; touch screens
 * keep their native scrolling. A new page always opens at its top. While the white sheet of a first visit is up
 * (html[data-intro]) the wheel does not scroll: the page behind it stays where the typewriter will begin. Nor
 * does the end of the gesture that lifted it — a trackpad's flick glides on for a second or more.
 */
export function SmoothScroll() {
  const motion = useMotion();
  const pathname = usePathname();

  useEffect(() => {
    if (!motion || !window.matchMedia("(hover: hover) and (pointer: fine)").matches) return;
    let stop = () => {};
    let gone = false;
    import("lenis").then(({ default: Lenis }) => {
      if (gone) return;
      const lenis = new Lenis({ autoRaf: true, lerp: 0.115, wheelMultiplier: 0.95, anchors: true });
      (window as unknown as { __lenis?: unknown }).__lenis = lenis;
      let wait = () => {};
      if (document.documentElement.dataset.intro) {
        lenis.stop();
        let heard = 0;
        let timer = 0;
        const hear = () => {
          heard = performance.now();
        };
        window.addEventListener("wheel", hear, { passive: true });
        const cancel = afterIntro(() => {
          const from = performance.now();
          const go = () => {
            const now = performance.now();
            const left = Math.min(QUIET - (now - heard), MOST - (now - from));
            if (left > 0) {
              timer = window.setTimeout(go, left + 10);
              return;
            }
            window.removeEventListener("wheel", hear);
            lenis.start();
          };
          go();
        });
        wait = () => {
          cancel();
          window.clearTimeout(timer);
          window.removeEventListener("wheel", hear);
        };
      }
      stop = () => {
        wait();
        lenis.destroy();
        delete (window as unknown as { __lenis?: unknown }).__lenis;
      };
    });
    return () => {
      gone = true;
      stop();
    };
  }, [motion]);

  useEffect(() => {
    if (window.location.hash) return;
    const lenis = (window as unknown as { __lenis?: { scrollTo: (y: number, o: object) => void } }).__lenis;
    if (lenis) lenis.scrollTo(0, { immediate: true, force: true });
    else window.scrollTo(0, 0);
  }, [pathname]);

  return null;
}
