"use client";

import { useEffect } from "react";
import { usePathname } from "next/navigation";
import { useMotion } from "@/components/fx/motion";

/**
 * Eased wheel scrolling on desktops (Lenis), so the scroll-driven scenes glide instead of stepping; touch screens
 * keep their native scrolling. A new page always opens at its top.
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
      stop = () => {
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
