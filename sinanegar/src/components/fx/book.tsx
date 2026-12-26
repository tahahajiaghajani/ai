"use client";

import { Fragment, startTransition, useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from "react";
import { flushSync } from "react-dom";
import { clamp01, easeInOut, onScrollFrame, useMotion } from "@/components/fx/motion";
import { num, type Lang } from "@/lib/i18n";

/**
 * A bound book whose leaves turn with the scroll.
 *
 * The pages themselves are ordinary elements in reading order (.bk-page): without motion they lie side by side
 * like loose proofs. With motion the section is pinned and becomes a book — an open spread on wide windows
 * (leaf i carries page 2i on its front and 2i+1 on its back), one page per leaf on phones. Pages at rest are the
 * real elements; only the leaf that is in the air is a copy, cut into narrow strips so that it bends like paper:
 * its free edge lifts first, the bend rolls towards the spine, and the edge lands first (wave). Every strip is
 * placed by a transform of its own and the strips are drawn in order from the spine out (lay, .bk-leaf in fx.css):
 * nothing rests on the browser sorting them in depth, which broke the strips into steps and drew fine lines on
 * some phones. The cover is a board and does not bend. A phone shows no facing page: there a leaf passes out of
 * sight at the spine.
 *
 * On first sight the cover opens by itself and a few blank leaves riffle past; after that every stretch of scroll
 * turns one leaf, forwards or back, with a still moment on every spread. The leaf follows the scroll softly
 * (FOLLOW), so a turn takes its time even when the wheel moves in jumps. Its copy is drawn while the book rests,
 * and the pictures of the book are fetched and decoded before it comes into view (warm), so no picture shows its
 * grey ground while a leaf turns.
 */
/** strips of a turning leaf: open book, phone */
const STRIPS = { spread: 14, single: 12 };
/** how far the spine side of a leaf trails behind its free edge, as a share of one turn: the depth of the bend */
const LAG = 0.3;
/** how far past flat (degrees) the free edge of an open book's leaf falls as it comes down: it lands edge first */
const DROOP = 60;
/** a strip reaches this far (px) under the next one, which is drawn over it, so no line shows at their joint, also
 * where the sheet bends steeply (one pixel left a hairline there on some screens) */
const EXT = 2;
/** the still share at both ends of every stretch of scroll */
const DWELL = 0.17;
const OPEN_MS = 1150;
/** the blank leaves of the first riffle, the strips of each, their bend, and their timing (ms) */
const RIFFLE = 6;
const RIFFLE_STRIPS = 6;
const RIFFLE_LAG = 0.35;
const RIFFLE_MS = 460;
const RIFFLE_GAP = 88;
/** on a phone, the least time one leaf takes to turn, however far a flick of the thumb carries the page */
const TURN_MS = 850;
/** the share of the way to the scroll still left after a frame (1/60 s): open book, phone */
const FOLLOW = { spread: 0.9, single: 0.78 };

type Mode = "static" | "spread" | "single";

const ease = (x: number) => {
  const t = clamp01(x);
  return t * t * (3 - 2 * t);
};

/** the share of its turn a sheet has made at s (0 at the spine, 1 at its free edge) when the whole has made τ */
const wave = (s: number, tau: number, lag: number) => ease((tau - (1 - s) * lag) / (1 - lag));

/** sets a shade (fx.css: .bk-shade); one left as it was is not drawn again */
const light = (el: HTMLElement, a: number, b: number) => {
  const s0 = a.toFixed(3);
  const s1 = b.toFixed(3);
  if (el.style.getPropertyValue("--s0") !== s0) el.style.setProperty("--s0", s0);
  if (el.style.getPropertyValue("--s1") !== s1) el.style.setProperty("--s1", s1);
};

const RAD = Math.PI / 180;

/** the shade of a face: the last thing in its copy (Leaf), or a riffle's blank face itself (Sheet) */
const shadeOf = (face: HTMLElement) => (face.firstElementChild?.lastElementChild as HTMLElement | null | undefined) ?? face;

/** where the eye is, for a sheet: how far out from the spine (px, towards the free edge) and how far above it */
type Eye = { u: number; p: number };

/**
 * Bends a sheet to `deg(s)` degrees at s (0 at the spine, 1 at its free edge), never below the page it comes down
 * on: a strip that would pass under it lands on it, and those beyond lie on it flat. The strips, `sw` px wide, each
 * hinged on the end of the one before, are given by their faces in `els`, from the spine out, front then back. Each
 * is turned about its own centre and moved to where the chain puts it. The shade of a face (the .bk-shade in its
 * copy, or the face itself, which then shades itself) runs from the angle at one edge of its strip to the angle at
 * the other, so the light runs on unbroken over the bent sheet. Only the face the eye sees is shaded: the one turned
 * away keeps its shade at nothing, and its strip is not drawn again while it is out of sight. Returns the mean angle
 * and the mean height.
 */
function lay(els: HTMLElement[], sw: number, sgn: number, eye: Eye, deg: (s: number) => number) {
  const n = Math.floor(els.length / 2);
  const d: number[] = [];
  for (let j = 0, z = 0; j < n; j++) {
    let a = deg((j + 0.5) / n);
    const dz = Math.sin(a * RAD) * sw;
    if (z + dz < 0) {
      a = 180 + Math.asin(Math.min(1, z / sw)) / RAD;
      z = 0;
    } else z += dz;
    d.push(a);
  }
  // the angle at every joint, halfway between its two strips (at the two ends, carried on)
  const edge = (j: number) => (j <= 0 ? (n > 1 ? 1.5 * d[0] - 0.5 * d[1] : d[0]) : j >= n ? (n > 1 ? 1.5 * d[n - 1] - 0.5 * d[n - 2] : d[n - 1]) : (d[j - 1] + d[j]) / 2);
  let ha = 0;
  let hz = 0;
  let sum = 0;
  let high = 0;
  let c0 = Math.cos(edge(0) * RAD);
  for (let j = 0; j < n; j++) {
    const a = d[j];
    const c1 = Math.cos(edge(j + 1) * RAD);
    const c = Math.cos(a * RAD);
    const sn = Math.sin(a * RAD);
    const w = j + 1 < n ? sw + EXT : sw;
    const at = `translate3d(${(-sgn * (ha + (c * w) / 2 - j * sw - w / 2)).toFixed(2)}px,0,${(hz + (sn * w) / 2).toFixed(2)}px) rotateY(`;
    const front = `${at}${(sgn * a).toFixed(2)}deg)`;
    const back = `${at}${(sgn * a + 180).toFixed(2)}deg)`;
    const f = els[2 * j];
    const b = els[2 * j + 1];
    f.style.transform = front;
    b.style.transform = back;
    // the front is seen while, in the eye's perspective, the strip's far edge still lies farther out than its near one
    const seen = (ha + c * w - eye.u) / (eye.p - hz - sn * w) > (ha - eye.u) / (eye.p - hz);
    light(shadeOf(f), seen ? 0.36 * (1 - c0) : 0, seen ? 0.36 * (1 - c1) : 0);
    light(shadeOf(b), seen ? 0 : 0.3 * (1 + c0), seen ? 0 : 0.3 * (1 + c1));
    sum += a;
    high += hz + (sn * sw) / 2;
    ha += c * sw;
    hz += sn * sw;
    c0 = c1;
  }
  return { mean: n ? sum / n : 0, high: n ? high / n : 0 };
}

/** a leaf cut into strips: each has a front and a back face, each a window onto its slice of a copy of the page,
 * which carries the strip's shade over that slice (fx.css: .bk-shade) */
function Leaf({ count, front, back }: { count: number; front: ReactNode; back: ReactNode }) {
  return Array.from({ length: count }, (_, j) => {
    const at = { "--j": j } as CSSProperties;
    const last = j + 1 < count ? undefined : "";
    return (
      <Fragment key={j}>
        <div className="bk-face front" style={at} data-last={last}>
          <div className="bk-copy">
            {front}
            <i className="bk-shade" />
          </div>
        </div>
        <div className="bk-face back" style={at} data-last={last}>
          <div className="bk-copy">
            {back}
            <i className="bk-shade" />
          </div>
        </div>
      </Fragment>
    );
  });
}

/** a blank, ruled leaf of the riffle: strips of two faces that shade themselves */
function Sheet({ count }: { count: number }) {
  return Array.from({ length: count }, (_, j) => {
    const at = { "--j": j } as CSSProperties;
    const last = j + 1 < count ? undefined : "";
    return (
      <Fragment key={j}>
        <i className="bk-face front" style={at} data-last={last} />
        <i className="bk-face back" style={at} data-last={last} />
      </Fragment>
    );
  });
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
  /** the leaf whose copy is in the page now (-1: none) */
  const drawn = useRef(-1);

  const n = pages.length;
  const single = mode === "single";
  const strips = single ? STRIPS.single : STRIPS.spread;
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

  // the copy of a page lifts the moment it is drawn: none of its pictures may wait for the window to reach it
  useLayoutEffect(() => {
    drawn.current = mode === "static" ? -1 : turn;
    leaf.current?.querySelectorAll("img").forEach((img) => {
      img.loading = "eager";
    });
  }, [turn, mode]);

  useEffect(() => {
    if (mode === "static") return;
    const el = root.current;
    const bk = book.current;
    const lf = leaf.current;
    if (!el || !bk || !lf) return;
    const pageEls = Array.from(bk.children).filter((c): c is HTMLElement => c instanceof HTMLElement && c.classList.contains("bk-page"));
    const sheets = Array.from(riffle.current?.children ?? []).map((sheet) => ({ el: sheet as HTMLElement, faces: Array.from(sheet.children) as HTMLElement[] }));
    const sgn = lang === "fa" ? 1 : -1;
    const frontOf = (i: number) => (single ? i : 2 * i);
    const backOf = (i: number) => (single ? -1 : 2 * i + 1);
    const s = { opened: 0, opening: false, riffled: false, riffleAt: 0, riffling: false, pos: 1, target: 1, raf: 0, last: 0, ahead: -1, warm: false, shown: [] as number[], folio: "", width: 0, eye: { u: 0, p: 2400 } as Eye };

    // the width of a page, which the strips share, and the eye of the book's perspective (fx.css: .bk-leaf)
    const measure = () => {
      s.width = lf.getBoundingClientRect().width;
      const cs = getComputedStyle(lf);
      const ox = parseFloat(cs.perspectiveOrigin) || 0;
      s.eye = { u: sgn > 0 ? s.width - ox : ox, p: parseFloat(cs.perspective) || 2400 };
    };
    measure();

    /** the book's pictures, fetched and decoded before the book comes into view (and drawn only once decoded:
     * Picture `sync`), so that a page first shown while a leaf turns shows its picture, not its grey ground */
    const warm = () => {
      bk.querySelectorAll<HTMLImageElement>(".bk-page img").forEach((img) => {
        img.loading = "eager";
        img.decode().catch(() => {});
      });
    };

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
        // the leaf the next turn will most likely lift, drawn while the book rests (forwards; from the end, back)
        const next = rest < max ? rest : rest - 1;
        if (next >= 0 && next < leaves && drawn.current !== next && s.ahead !== next) {
          s.ahead = next;
          startTransition(() => setTurn(next));
        }
      } else {
        const b = k >= 1 ? backOf(k - 1) : -1;
        if (b >= 0 && b < n) list.push(b);
        if (k + 1 < leaves) list.push(frontOf(k + 1));
        s.ahead = -1;
        if (drawn.current !== k) flushSync(() => setTurn(k));
        // a board does not bend: the cover, and the back cover a closing book turns last
        const lag = k === 0 || (max === leaves && k === leaves - 1) ? 0 : LAG;
        // a phone's leaf has no facing page to land on: it is gone once its spine side stands upright (fx.css cuts
        // the leaf at the spine), and its turn of the stretch is the way up to there
        const tau = single ? (t * (1 + lag)) / 2 : t;
        const droop = single || !lag ? 0 : DROOP;
        const { mean } = lay(Array.from(lf.children) as HTMLElement[], s.width / strips, sgn, s.eye, (x) => (180 + droop * x) * wave(x, tau, lag));
        const m2 = Math.sin(Math.min(180, mean) * 2 * RAD);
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

    /** a few blank leaves flick past, once, when the cover has opened; each bends as it goes, the first on top
     * while they are in the air and the last on top as they land (the highest is drawn over the others) */
    const flick = (now: number) => {
      const at = now - s.riffleAt;
      const lifted: { high: number; el: HTMLElement }[] = [];
      let left = false;
      sheets.forEach((sheet, i) => {
        const u = (at - 40 - i * RIFFLE_GAP) / RIFFLE_MS;
        if (u <= 0 || u >= 1) {
          sheet.el.removeAttribute("data-on");
          left ||= u <= 0;
          return;
        }
        left = true;
        const tilt = 4 + i * 1.5;
        const { high } = lay(sheet.faces, s.width / RIFFLE_STRIPS, sgn, s.eye, (x) => tilt + (180 - 2 * tilt) * wave(x, u, RIFFLE_LAG));
        sheet.el.setAttribute("data-on", "");
        lifted.push({ high, el: sheet.el });
      });
      lifted
        .sort((a, b) => a.high - b.high)
        .forEach(({ el: sheet }, z) => {
          if (sheet.style.zIndex !== String(z + 1)) sheet.style.zIndex = String(z + 1);
        });
      return left;
    };

    // a leaf (or a riffle) in the air is laid again for a new width in the very frame of the change: laid for the
    // old one, its strips would stand apart for a frame
    const ro = new ResizeObserver(() => {
      measure();
      if (lf.hasAttribute("data-on")) paint(s.opened < 1 ? s.opened : s.pos);
      if (s.riffling) flick(performance.now());
    });
    ro.observe(lf);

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
          if (!s.riffled) {
            s.riffled = true;
            s.riffling = true;
            s.riffleAt = now;
          }
        }
      } else {
        const step = (s.target - s.pos) * (1 - Math.pow(single ? FOLLOW.single : FOLLOW.spread, dt / 16.7));
        const most = single ? dt / TURN_MS : Infinity;
        s.pos += Math.max(-most, Math.min(most, step));
        if (Math.abs(s.target - s.pos) < 0.0009) s.pos = s.target;
        pos = s.pos;
      }
      paint(pos);
      if (s.riffling) s.riffling = flick(now);
      if (s.opening || s.riffling || (s.opened >= 1 && s.pos !== s.target)) s.raf = requestAnimationFrame(tick);
    };
    const kick = () => {
      if (s.raf) return;
      s.last = performance.now();
      s.raf = requestAnimationFrame(tick);
    };

    const stop = onScrollFrame(() => {
      const r = el.getBoundingClientRect();
      const vh = window.innerHeight;
      if (!s.warm && r.top < vh * 3 && r.bottom > -vh * 2) {
        s.warm = true;
        warm();
      }
      const span = r.height - vh;
      const at = (span > 0 ? clamp01(-r.top / span) : 0) * flips;
      const k = Math.min(flips - 1, Math.floor(at));
      // between the still moments the leaf moves evenly with the scroll: its own turn eases in and out (wave)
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
      ro.disconnect();
      cancelAnimationFrame(s.raf);
      bk.removeEventListener("focusin", onFocus);
      show([]);
      lf.removeAttribute("data-on");
      for (const sheet of sheets) sheet.el.removeAttribute("data-on");
      bk.style.removeProperty("--shift");
    };
  }, [mode, single, strips, leaves, max, flips, n, lang]);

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
            {live ? <Leaf count={strips} front={front} back={back} /> : null}
          </div>
          <div ref={riffle} className="bk-riffle" aria-hidden="true">
            {live
              ? Array.from({ length: RIFFLE }, (_, i) => (
                  <div key={i} className="bk-sheet" style={{ "--strips": RIFFLE_STRIPS } as CSSProperties}>
                    <Sheet count={RIFFLE_STRIPS} />
                  </div>
                ))
              : null}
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
