"use client";

import { useEffect, useRef, useState, type CSSProperties, type ReactNode } from "react";
import { flushSync } from "react-dom";
import { clamp01, easeInOut, onScrollFrame, useMotion } from "@/components/fx/motion";
import { num, type Lang } from "@/lib/i18n";

/**
 * A bound book whose leaves turn with the scroll.
 *
 * The pages themselves are ordinary elements in reading order (.bk-page): without motion they lie side by side
 * like loose proofs. With motion the section is pinned and becomes a book — an open spread on wide windows
 * (leaf i carries page 2i on its front and 2i+1 on its back), one page per leaf on phones. Pages at rest are the
 * real elements; only the leaf that is in the air is a 3D copy, cut into strips hinged on one another so the
 * paper bends as it turns (.bk-leaf, fx.css). On a phone it is one stiff sheet that turns away at the spine: the
 * joints of the strips drew fine vertical lines on some phone screens.
 *
 * On first sight the cover opens by itself and a few leaves riffle past; after that every stretch of scroll
 * turns one leaf, forwards or back, with a still moment on every spread. The leaf follows the scroll softly
 * (FOLLOW), so a turn takes its time even when the wheel moves in jumps.
 */
const STRIPS = 10;
/** how far the spine side of a leaf trails behind its free edge, as a share of one turn */
const LAG = 0.2;
/** the still share at both ends of every stretch of scroll */
const DWELL = 0.17;
const OPEN_MS = 1150;
const RIFFLE = 6;
/** on a phone, the least time one leaf takes to turn, however far a flick of the thumb carries the page */
const TURN_MS = 850;
/** the share of the way to the scroll still left after a frame (1/60 s): open book, phone */
const FOLLOW = { spread: 0.9, single: 0.78 };

type Mode = "static" | "spread" | "single";

const ease = (x: number) => {
  const t = clamp01(x);
  return t * t * (3 - 2 * t);
};

function Strips({ j, count, front, back }: { j: number; count: number; front: ReactNode; back: ReactNode }) {
  return (
    <div className="bk-strip" style={{ "--j": j } as CSSProperties} data-last={j + 1 < count ? undefined : ""}>
      <div className="bk-face front">
        <div className="bk-copy">{front}</div>
      </div>
      <div className="bk-face back">
        <div className="bk-copy">{back}</div>
      </div>
      {j + 1 < count ? <Strips j={j + 1} count={count} front={front} back={back} /> : null}
    </div>
  );
}

export function Book({ lang, pages, hint, label }: { lang: Lang; pages: ReactNode[]; hint: string; label: string }) {
  const motion = useMotion();
  const [mode, setMode] = useState<Mode>("static");
  const [turn, setTurn] = useState(0);
  const root = useRef<HTMLElement>(null);
  const book = useRef<HTMLDivElement>(null);
  const leaf = useRef<HTMLDivElement>(null);
  const shadowU = useRef<HTMLDivElement>(null);
  const shadowR = useRef<HTMLDivElement>(null);
  const riffle = useRef<HTMLDivElement>(null);
  const hud = useRef<HTMLDivElement>(null);
  const folio = useRef<HTMLSpanElement>(null);

  const n = pages.length;
  const single = mode === "single";
  const strips = single ? 1 : STRIPS;
  const leaves = single ? n : Math.ceil(n / 2);
  // the last position the scroll reaches: the last page lying open (with an even count, the book closed again)
  const max = single ? n - 1 : n % 2 ? leaves - 1 : leaves;
  const flips = Math.max(1, max - 1);

  useEffect(() => {
    if (!motion) {
      setMode("static");
      return;
    }
    const pick = () => {
      const w = window.innerWidth;
      const h = window.innerHeight;
      setMode(h < 500 ? "static" : w >= 900 && h >= 600 ? "spread" : "single");
    };
    pick();
    window.addEventListener("resize", pick);
    return () => window.removeEventListener("resize", pick);
  }, [motion]);

  useEffect(() => {
    if (mode === "static") return;
    const el = root.current;
    const bk = book.current;
    const lf = leaf.current;
    if (!el || !bk || !lf) return;
    const pageEls = Array.from(bk.children).filter((c): c is HTMLElement => c instanceof HTMLElement && c.classList.contains("bk-page"));
    const sgn = lang === "fa" ? 1 : -1;
    const frontOf = (i: number) => (single ? i : 2 * i);
    const backOf = (i: number) => (single ? -1 : 2 * i + 1);
    const s = { opened: 0, opening: false, riffled: false, pos: 1, target: 1, raf: 0, last: 0, turn: -1, shown: [] as number[], folio: "" };

    const show = (list: number[]) => {
      for (const i of s.shown) if (!list.includes(i)) pageEls[i]?.removeAttribute("data-show");
      for (const i of list) if (!s.shown.includes(i)) pageEls[i]?.setAttribute("data-show", "");
      s.shown = list;
    };

    const paint = (raw: number) => {
      const p = Math.min(max, Math.max(0, raw));
      const k = Math.min(leaves - 1, Math.floor(p));
      const t = p - k;
      const rest = t < 0.0006 ? k : t > 0.9994 ? k + 1 : -1;
      const list: number[] = [];
      let su = 0;
      let sr = 0;
      if (rest >= 0) {
        const b = rest >= 1 ? backOf(rest - 1) : -1;
        if (b >= 0 && b < n) list.push(b);
        if (rest < leaves) list.push(frontOf(rest));
        lf.removeAttribute("data-on");
      } else {
        const b = k >= 1 ? backOf(k - 1) : -1;
        if (b >= 0 && b < n) list.push(b);
        if (k + 1 < leaves) list.push(frontOf(k + 1));
        if (s.turn !== k) {
          s.turn = k;
          flushSync(() => setTurn(k));
        }
        // the free edge leads and the spine side follows, so the sheet bends. A phone's stiff sheet turns whole, and
        // with no facing page it is gone once it stands upright (the leaf is clipped to the page, fx.css): its turn
        // of the stretch is the way up to there
        const edge = single ? 90 * ease(t) : 180 * ease(t / (1 - LAG));
        const spine = single ? edge : 180 * ease((t - LAG) / (1 - LAG));
        const mean = (edge + spine) / 2;
        lf.style.setProperty("--a0", `${spine.toFixed(2)}deg`);
        lf.style.setProperty("--d", single ? "0deg" : `${((edge - spine) / (STRIPS - 1)).toFixed(2)}deg`);
        const m2 = Math.sin((mean * Math.PI) / 90);
        su = Math.max(0, m2);
        sr = Math.max(0, -m2);
        lf.setAttribute("data-on", "");
      }
      show(list);
      shadowU.current?.style.setProperty("--lift", su.toFixed(3));
      shadowR.current?.style.setProperty("--lift", sr.toFixed(3));
      const closing = !single && max === leaves ? clamp01(p - (leaves - 1)) : 0;
      bk.style.setProperty("--shift", (1 - easeInOut(clamp01(p)) - easeInOut(closing)).toFixed(4));
      hud.current?.style.setProperty("--p", (p / max).toFixed(4));
      const f = `${num(lang, Math.min(max, Math.round(p)))} / ${num(lang, max)}`;
      if (f !== s.folio && folio.current) {
        s.folio = f;
        folio.current.textContent = f;
      }
    };

    /** a few blank leaves flick past, once, when the cover has opened */
    const flick = () => {
      if (s.riffled) return;
      s.riffled = true;
      const sheets = riffle.current?.querySelectorAll("i");
      sheets?.forEach((sheet, i) => {
        const tilt = 4 + i * 1.5;
        sheet.animate(
          [
            { transform: `rotateY(${sgn * tilt}deg)`, visibility: "visible" },
            { transform: `rotateY(${sgn * (180 - tilt)}deg)`, visibility: "visible" },
          ],
          { duration: 460, delay: 40 + i * 88, easing: "cubic-bezier(.5,.05,.35,1)" },
        );
      });
    };

    const tick = (now: number) => {
      s.raf = 0;
      const dt = Math.min(64, Math.max(1, now - s.last));
      s.last = now;
      let pos: number;
      if (s.opened < 1) {
        if (s.opening) s.opened = Math.min(1, s.opened + dt / OPEN_MS);
        pos = s.opened;
        if (s.opened >= 1) {
          s.opening = false;
          s.pos = 1;
          flick();
        }
      } else {
        const step = (s.target - s.pos) * (1 - Math.pow(single ? FOLLOW.single : FOLLOW.spread, dt / 16.7));
        const most = single ? dt / TURN_MS : Infinity;
        s.pos += Math.max(-most, Math.min(most, step));
        if (Math.abs(s.target - s.pos) < 0.0009) s.pos = s.target;
        pos = s.pos;
      }
      paint(pos);
      if (s.opening || (s.opened >= 1 && s.pos !== s.target)) s.raf = requestAnimationFrame(tick);
    };
    const kick = () => {
      if (s.raf) return;
      s.last = performance.now();
      s.raf = requestAnimationFrame(tick);
    };

    const stop = onScrollFrame(() => {
      const r = el.getBoundingClientRect();
      const vh = window.innerHeight;
      const span = r.height - vh;
      const at = (span > 0 ? clamp01(-r.top / span) : 0) * flips;
      const k = Math.min(flips - 1, Math.floor(at));
      // between the still moments the leaf moves evenly with the scroll: its own turn eases in and out (paint)
      s.target = Math.min(max, 1 + k + clamp01((at - k - DWELL) / (1 - 2 * DWELL)));
      if (s.opened < 1 && !s.opening) {
        if (r.bottom < 0) {
          // passed while out of sight: coming back from below finds the book open at its last page
          s.opened = 1;
          s.riffled = true;
          s.pos = s.target;
        } else if (r.top < vh * 0.16 && r.bottom > vh * 0.5) s.opening = true;
      }
      kick();
    });

    // a link inside a page that is not open (keyboard): turn to that page
    const onFocus = (e: FocusEvent) => {
      const page = e.target instanceof Element ? e.target.closest<HTMLElement>(".bk-page") : null;
      if (!page || page.hasAttribute("data-show")) return;
      const i = pageEls.indexOf(page);
      if (i < 0) return;
      const rest = single ? i : Math.ceil(i / 2);
      if (s.opened < 1) {
        s.opened = 1;
        s.opening = false;
        s.riffled = true;
      }
      const r = el.getBoundingClientRect();
      window.scrollTo({ top: window.scrollY + r.top + clamp01((rest - 1) / flips) * (r.height - window.innerHeight) + 2 });
    };
    bk.addEventListener("focusin", onFocus);

    return () => {
      stop();
      cancelAnimationFrame(s.raf);
      bk.removeEventListener("focusin", onFocus);
      show([]);
      lf.removeAttribute("data-on");
      bk.style.removeProperty("--shift");
    };
  }, [mode, single, leaves, max, flips, n, lang]);

  const live = mode !== "static";
  const blank = <div className="pg pg-blank" />;
  const front = pages[single ? turn : 2 * turn] ?? blank;
  const back = single ? blank : (pages[2 * turn + 1] ?? blank);

  return (
    <section
      ref={root}
      className="bk"
      dir={lang === "fa" ? "rtl" : "ltr"}
      data-mode={live ? mode : undefined}
      style={{ "--flips": flips, "--strips": strips } as CSSProperties}
      aria-label={label}
    >
      <div className="bk-pin">
        <div ref={book} className="bk-book">
          <div className="bk-edges" aria-hidden="true" />
          {pages.map((p, i) => (
            <div key={i} className="bk-page" data-face={i % 2 ? "back" : "front"}>
              {p}
            </div>
          ))}
          <div ref={shadowU} className="bk-shadow u" aria-hidden="true" />
          <div ref={shadowR} className="bk-shadow r" aria-hidden="true" />
          <div ref={leaf} className="bk-leaf" aria-hidden="true" inert>
            {live ? <Strips j={0} count={strips} front={front} back={back} /> : null}
          </div>
          <div ref={riffle} className="bk-riffle" aria-hidden="true">
            {Array.from({ length: RIFFLE }, (_, i) => (
              <i key={i} />
            ))}
          </div>
        </div>
        <div ref={hud} className="bk-hud" aria-hidden="true">
          <span>{hint}</span>
          <span className="bar" />
          <span ref={folio} />
        </div>
      </div>
    </section>
  );
}
