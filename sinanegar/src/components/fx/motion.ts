"use client";

import { useSyncExternalStore } from "react";

/** Motion is on unless the visitor (footer switch) or the system asked for stillness: html[data-motion="off"]. */
const EVENT = "sn:motion";

export function motionAllowed(): boolean {
  return typeof document !== "undefined" && document.documentElement.dataset.motion !== "off";
}

export function setMotion(on: boolean) {
  const h = document.documentElement;
  if (on) delete h.dataset.motion;
  else h.dataset.motion = "off";
  try {
    localStorage.setItem("sn-motion", on ? "on" : "off");
  } catch {}
  window.dispatchEvent(new Event(EVENT));
}

function subscribe(fn: () => void) {
  window.addEventListener(EVENT, fn);
  return () => window.removeEventListener(EVENT, fn);
}

/** false on the server and before hydration settles: effects start from the still, readable page */
export function useMotion(): boolean {
  return useSyncExternalStore(subscribe, motionAllowed, () => false);
}

/** the white sheet of a first visit (html[data-intro], see intro.tsx) is gone — or, `early`, fading away ("out") */
export function introGone(early = false): boolean {
  const v = document.documentElement.dataset.intro;
  return !v || (early && v === "out");
}

/**
 * Runs `fn` once the white sheet of a first visit is gone (`early`: once it starts to fade) — at once when there
 * is none. It watches the flag itself, so it fires however the sheet went: written to the end, skipped, or taken
 * away by the boot failsafe. Returns a function that cancels the wait.
 */
export function afterIntro(fn: () => void, early = false): () => void {
  if (introGone(early)) {
    fn();
    return () => {};
  }
  const mo = new MutationObserver(() => {
    if (!introGone(early)) return;
    mo.disconnect();
    fn();
  });
  mo.observe(document.documentElement, { attributes: true, attributeFilter: ["data-intro"] });
  return () => mo.disconnect();
}

// ───────── one scroll loop for every pinned scene ─────────
type Fn = () => void;
const subs = new Set<Fn>();
let raf = 0;

function frame() {
  raf = 0;
  subs.forEach((f) => f());
}
function ask() {
  if (!raf) raf = requestAnimationFrame(frame);
}

/** `fn` runs once per animation frame in which the page scrolled or resized (and once right away) */
export function onScrollFrame(fn: Fn): () => void {
  if (!subs.size) {
    window.addEventListener("scroll", ask, { passive: true });
    window.addEventListener("resize", ask);
  }
  subs.add(fn);
  ask();
  return () => {
    subs.delete(fn);
    if (!subs.size) {
      window.removeEventListener("scroll", ask);
      window.removeEventListener("resize", ask);
    }
  };
}

/** 0 when the top of a tall section meets the top of the window, 1 when its bottom meets the bottom */
export function progressOf(el: HTMLElement): number {
  const r = el.getBoundingClientRect();
  const span = r.height - window.innerHeight;
  if (span <= 0) return r.top <= 0 ? 1 : 0;
  return Math.min(1, Math.max(0, -r.top / span));
}

export const clamp01 = (v: number) => Math.min(1, Math.max(0, v));
export const lerp = (a: number, b: number, t: number) => a + (b - a) * t;
/** 0 below `a`, 1 above `b`, smooth in between */
export function smooth(a: number, b: number, v: number): number {
  const t = clamp01((v - a) / (b - a));
  return t * t * (3 - 2 * t);
}
export const easeInOut = (t: number) => (t < 0.5 ? 2 * t * t : 1 - Math.pow(-2 * t + 2, 2) / 2);
