"use client";

import Link from "next/link";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { clamp01, lerp, onScrollFrame, progressOf, smooth, useMotion } from "@/components/fx/motion";
import { href, num, type Lang } from "@/lib/i18n";
import { Arrow } from "@/components/site/icons";

/**
 * A journey into the page. Two pages of the preface lie open; with motion only the first is shown, pinned, and
 * the scroll carries the reader *into* it: the words — until then ordinary text — are redrawn on a canvas at
 * exactly their places, each at a depth of its own, and the reader moves straight ahead through them. Ordinary
 * words drift past, quietly; the key words (the old craft, then the new media) turn orange, step out of their
 * lines into four lanes — one in each quarter of the window, each word in the corner opposite the one before it —
 * and come close one at a time, at a size to be read. At the far end the next page waits, grows, and becomes real
 * text again.
 *
 * The trick that makes the start seamless: a word at depth z is placed at (its flat position × z) and drawn
 * z times larger, so from the starting point every word projects exactly where the page had it.
 *
 * The flight follows the scroll, lightly eased: in the middle of the road it may trail it by a little (SLACK), at
 * its two ends not at all — the next page has landed when the scroll says so, and going back the first page is in
 * its place before the scene lets the window go.
 */
type Unit = {
  text: string;
  /** its words (more than one for a key phrase), each with its place across from the middle of the unit: on the page
   * a line set justified may space them wider than a plain space would */
  parts: { text: string; off: number }[];
  key: boolean;
  fx: number;
  fy: number;
  z: number;
  /** a key word's way from its place in the line to its lane, the depth reached when it is there, and the
   * scale at which it would touch the edge of the window (it fades as it passes it) */
  dx: number;
  dy: number;
  until: number;
  out: number;
};

const TRAVEL = 4.4; // how deep the reader goes (the page's own depth is 1)
const NEXT = 0.7; // how far beyond the end of the road the next page waits
const FRAME_Z = 0.42; // the paper itself: the first thing the reader passes through
const KEYS_FROM = 1; // the depths of the first key word and of the last (which fades just before the next page)
const KEYS_TO = 5;
const READ = 3; // the scale at which a key word is read, at its side of the road
const EASE_IN = 0.12; // the share of the flight spent gathering speed at its start…
const EASE_OUT = 0.07; // …and losing it at its end, where the next page lands
const FROM = 0.03; // the flight takes the scroll from FROM to FROM + SPAN; before it the page is still, after it
const SPAN = 0.85; // the next page rests
const SLACK = 0.05; // the most the flight trails the scroll (a share of it), none at the ends of the flight
const FOLLOW = 0.8; // the share of the distance to the scroll still left after a frame (1/60 s)
const JOINED = new Set(["دیجیتال", "مصنوعی", "libraries", "intelligence."]);

/** a steady pseudo-random number for a word's index, so a re-measure keeps every depth */
function rnd(i: number): number {
  const x = Math.sin(i * 127.1 + 311.7) * 43758.5453;
  return x - Math.floor(x);
}

/** how deep the reader is at a point of the flight (0…1): an even speed, gathered softly and softly lost */
function depthAt(t: number): number {
  const f =
    t < EASE_IN
      ? (t * t) / (2 * EASE_IN)
      : t > 1 - EASE_OUT
        ? 1 - EASE_IN / 2 - EASE_OUT / 2 - (1 - t) ** 2 / (2 * EASE_OUT)
        : t - EASE_IN / 2;
  return (TRAVEL * f) / (1 - (EASE_IN + EASE_OUT) / 2);
}

/** the words of the paragraphs, each in a span the journey can measure. A key word that goes on from the key word
 * before it is marked so (data-join): the two travel as one phrase when a line holds them both (Journey: measure),
 * and the line may still break between them, so it is never left short and stretched wide */
function Words({ paragraphs, keys }: { paragraphs: string[]; keys: string[] }) {
  let next = 0;
  return (
    <>
      {paragraphs.map((p, pi) => {
        const out: ReactNode[] = [];
        const words = p.split(" ");
        let after = false;
        for (let i = 0; i < words.length; i++) {
          const w = words[i];
          const key = next < keys.length && w === keys[next];
          if (key) next++;
          out.push(
            <span key={i} className={key ? "jr-w jr-k" : "jr-w"} data-join={key && after && JOINED.has(w) ? "" : undefined}>
              {w}
            </span>,
          );
          after = key;
          // a space between words only: one left after the last word makes the browser justify the closing line too
          if (i < words.length - 1) out.push(" ");
        }
        return <p key={pi}>{out}</p>;
      })}
    </>
  );
}

export function Journey({
  lang,
  title,
  running,
  first,
  second,
  keys,
  hint,
  actions,
}: {
  lang: Lang;
  title: string;
  /** the running head of both pages */
  running: string;
  first: string[];
  second: string[];
  /** the key words of the first page, in the order they appear in it */
  keys: string[];
  hint: string;
  actions: { label: string; path: string; line?: boolean }[];
}) {
  const motion = useMotion();
  const [live, setLive] = useState(false);
  const root = useRef<HTMLElement>(null);
  const pin = useRef<HTMLDivElement>(null);
  const canvas = useRef<HTMLCanvasElement>(null);
  const pageA = useRef<HTMLElement>(null);
  const pageB = useRef<HTMLElement>(null);

  useEffect(() => {
    if (!motion) {
      setLive(false);
      return;
    }
    const pick = () => setLive(window.innerHeight >= 500);
    pick();
    window.addEventListener("resize", pick);
    return () => window.removeEventListener("resize", pick);
  }, [motion]);

  useEffect(() => {
    if (!live) return;
    const el = root.current;
    const pn = pin.current;
    const cv = canvas.current;
    const a = pageA.current;
    const b = pageB.current;
    if (!el || !pn || !cv || !a || !b) return;
    const g = cv.getContext("2d");
    if (!g) return;
    const rtl = lang === "fa";

    let units: Unit[] = [];
    let font = { size: 20, family: "serif", weight: "400", ascent: 0.8 };
    let ink = [0, 0, 0];
    let accent = [0, 0, 0];
    let W = 0;
    let H = 0;
    let dpr = 1;
    let ready = false;
    let gone = false;

    /** a colour of the page's palette as [r, g, b], read through the canvas, which normalises any CSS colour */
    const tone = (css: string): number[] => {
      g.fillStyle = "transparent";
      g.fillStyle = css.trim();
      const v = String(g.fillStyle);
      if (v[0] === "#") return [1, 3, 5].map((i) => parseInt(v.slice(i, i + 2), 16));
      return (v.match(/[\d.]+/g) ?? []).slice(0, 3).map(Number);
    };

    /** the print of both pages at the largest size, at most their own, at which each page holds all it carries in
     * the window: a short or a narrow one may not have room for all of it (fx.css: --fit) */
    const fit = () => {
      el.style.removeProperty("--fit");
      // a page holds it all when its last line, the folio (set at its foot by its auto margin), ends inside its
      // padding: its scrollHeight would let the print run over the padding to the very border. Layout values, which
      // the transforms of the flight leave alone
      const holds = () =>
        [a, b].every((p) => {
          const last = p.lastElementChild;
          if (!(last instanceof HTMLElement)) return true;
          return last.offsetTop + last.offsetHeight <= p.clientHeight - (parseFloat(getComputedStyle(p).paddingBlockEnd) || 0) + 1;
        });
      if (holds()) return;
      let lo = 0.5;
      let hi = 1;
      for (let i = 0; i < 7; i++) {
        const mid = (lo + hi) / 2;
        el.style.setProperty("--fit", mid.toFixed(3));
        if (holds()) lo = mid;
        else hi = mid;
      }
      el.style.setProperty("--fit", lo.toFixed(3));
    };
    fit();

    const measure = () => {
      fit();
      const pr = pn.getBoundingClientRect();
      W = pr.width;
      H = pr.height;
      dpr = Math.min(2, window.devicePixelRatio || 1);
      cv.width = Math.round(W * dpr);
      cv.height = Math.round(H * dpr);
      const palette = getComputedStyle(el);
      ink = tone(palette.getPropertyValue("--color-ink"));
      accent = tone(palette.getPropertyValue("--color-accent"));
      // the page is measured where it lies at rest
      const keepA = a.style.transform;
      a.style.transform = "none";
      const para = a.querySelector<HTMLElement>(".jr-text p");
      if (para) {
        const cs = getComputedStyle(para);
        font = { size: parseFloat(cs.fontSize) || 20, family: cs.fontFamily, weight: cs.fontWeight, ascent: 0.8 };
        g.font = `${font.weight} 100px ${font.family}`;
        const m = g.measureText("ا");
        const asc = m.fontBoundingBoxAscent;
        const desc = m.fontBoundingBoxDescent;
        if (asc + desc > 0) font.ascent = asc / (asc + desc);
      }
      // the words where the page has them; a key word that goes on from the one before it, on the same line, joins it
      const words: { parts: { text: string; mid: number }[]; key: boolean; left: number; right: number; top: number; height: number }[] = [];
      for (const s of a.querySelectorAll<HTMLElement>(".jr-w")) {
        const r = s.getBoundingClientRect();
        const prev = words[words.length - 1];
        const part = { text: s.textContent || "", mid: (r.left + r.right) / 2 };
        if (s.hasAttribute("data-join") && prev?.key && Math.abs(prev.top - r.top) < r.height / 2) {
          prev.parts.push(part);
          prev.left = Math.min(prev.left, r.left);
          prev.right = Math.max(prev.right, r.right);
        } else words.push({ parts: [part], key: s.classList.contains("jr-k"), left: r.left, right: r.right, top: r.top, height: r.height });
      }
      const cx = W / 2;
      const cy = H / 2;
      const edge = Math.max(14, W * 0.04);
      // the lanes: above the road and below it by turns, and across every other word, so that a key word never
      // comes in the way of the one before it or after it; the first comes on the side where the line begins. On
      // a tall, narrow window there is little room across, so the lanes keep farther above and below
      const lane = H * (H > W ? 0.11 : 0.075);
      const first = rtl ? 1 : -1;
      const h = font.size * 1.15;
      let nKey = 0;
      const total = words.filter((w) => w.key).length;
      units = words.map(({ parts: ws, key, left, right, top, height }, i) => {
        const mid = (left + right) / 2;
        const parts = ws.map((w) => ({ text: w.text, off: w.mid - mid }));
        const fx = mid - pr.left - cx;
        // the baseline: an inline box is as tall as the font's own ascent + descent
        const fy = top - pr.top + height * font.ascent - cy;
        if (!key) {
          // the other words fill the depth, roughly in reading order, so the road never runs empty
          const z = 0.55 + 4.3 * clamp01(0.62 * (i / Math.max(1, words.length - 1)) + 0.38 * rnd(i));
          return { text: ws.map((w) => w.text).join(" "), parts, key, fx, fy, z, dx: 0, dy: 0, until: 1, out: 1 };
        }
        // key words are strung along the road in reading order, evenly, so they come at an even pace
        const k = nKey++;
        const z = KEYS_FROM + (total > 1 ? (k / (total - 1)) * (KEYS_TO - KEYS_FROM) : 0);
        const w = Math.max(1, right - left);
        // across, as far to its side as still lets the whole word be read at READ (a long word on a phone keeps
        // to the middle)
        const room = Math.max(0, (W / 2 - edge) / READ - w / 2);
        const ax = (k % 4 === 0 || k % 4 === 3 ? first : -first) * Math.min(room, W * 0.1);
        const ay = (k % 2 ? 1 : -1) * lane;
        const out = Math.max(1.3, Math.min((W / 2 - edge) / (Math.abs(ax) + w / 2), (H / 2 - edge) / (lane + h / 2)));
        // it is in its lane well before it is near: the farther it waits, the more slowly it moves there
        const until = Math.max(0.3, 0.6 * z * (1 - 1 / Math.min(READ, out)));
        return { text: ws.map((w) => w.text).join(" "), parts, key, fx, fy, z, dx: ax - fx, dy: ay - fy, until, out };
      });
      a.style.transform = keepA;
      units.sort((p, q) => q.z - p.z);
      ready = true;
    };

    const draw = (p: number) => {
      if (!ready) return;
      const moving = p > 0.012;
      el.toggleAttribute("data-moving", moving);
      g.setTransform(1, 0, 0, 1, 0, 0);
      g.clearRect(0, 0, cv.width, cv.height);
      const c = depthAt(clamp01((p - FROM) / SPAN));

      // the paper of the first page: it comes at the reader and is passed
      const fz = FRAME_Z - c;
      if (fz > 0.03) {
        const s = FRAME_Z / fz;
        a.style.transform = `scale(${s.toFixed(4)})`;
        a.style.opacity = String(1 - smooth(1.5, 2.7, s));
        a.style.visibility = "";
      } else {
        a.style.opacity = "0";
        a.style.visibility = "hidden";
      }

      // the next page, waiting at the end of the road
      const sb = NEXT / (TRAVEL + NEXT - c);
      b.style.transform = `scale(${sb.toFixed(4)})`;
      b.style.opacity = String(smooth(0.3, 0.66, sb));
      b.toggleAttribute("data-here", sb > 0.985);

      if (!moving) return;
      g.setTransform(dpr, 0, 0, dpr, 0, 0);
      g.direction = rtl ? "rtl" : "ltr";
      g.textAlign = "center";
      g.textBaseline = "alphabetic";
      const cx = W / 2;
      const cy = H / 2;
      const fog = smooth(0, 0.5, c);
      const tint = smooth(0.04, 0.4, c);
      const orange = `rgb(${ink.map((v, i) => Math.round(lerp(v, accent[i] ?? v, tint))).join(" ")})`;
      const black = `rgb(${ink.join(" ")})`;
      for (const u of units) {
        const dz = u.z - c;
        if (dz <= 0.03) continue;
        const s = u.z / dz;
        const size = font.size * s;
        if (size > 520) continue;
        const apart = u.key ? smooth(0.04, u.until, c) : 0;
        const x = cx + (u.fx + u.dx * apart) * s;
        const y = cy + (u.fy + u.dy * apart) * s;
        if (x < -W * 0.6 || x > W * 1.6 || y < -H * 0.4 || y > H * 1.5) continue;
        // far words stand in the haze of the paper; a key word thins out as it reaches the edge of the window, the
        // others (quieter all the way) as they near
        const near = u.key ? 1 - smooth(u.out * 0.92, u.out * 1.2, s) : 1 - smooth(1.7, 3.2, s);
        const haze = lerp(1, 1 - 0.8 * smooth(0.9, 3, dz), fog);
        const alpha = near * (u.key ? Math.max(haze, lerp(1, 0.22, fog)) : haze * lerp(1, 0.5, fog));
        if (alpha < 0.012) continue;
        g.globalAlpha = alpha;
        const bold = u.key && s > 1.2;
        g.font = `${bold ? 600 : font.weight} ${size.toFixed(1)}px ${font.family}`;
        g.fillStyle = u.key ? orange : black;
        // a phrase leaves the page word by word, each where the line set it; once bold (wider), it is set as one
        if (bold || u.parts.length < 2) g.fillText(u.text, x, y);
        else for (const part of u.parts) g.fillText(part.text, x + part.off * s, y);
      }
      g.globalAlpha = 1;
    };

    // the flight (shown) follows the scroll (target); out of sight it simply is where the scroll is
    let target = 0;
    let shown = -1;
    let seen = false;
    let raf = 0;
    let last = 0;
    const tick = (now: number) => {
      raf = 0;
      const dt = Math.min(64, Math.max(1, now - last));
      last = now;
      if (shown < 0 || !seen) shown = target;
      else {
        shown += (target - shown) * (1 - Math.pow(FOLLOW, dt / 16.7));
        // it may trail the scroll in the middle of the road only, so it lands (and, going back, starts from the first
        // page) exactly where the scroll does; the still stretches beyond are no road at all. The leash shortens
        // gently (a quarter of the way still left), so the lag is made up at no more than 1.25 times the scroll's
        // own speed and the landing keeps its ease
        const slack = Math.min(SLACK, Math.max(0, Math.min(target - FROM, FROM + SPAN - target)) / 4);
        shown = Math.min(target + slack, Math.max(target - slack, shown));
        if (Math.abs(target - shown) < 0.0002) shown = target;
      }
      draw(shown);
      if (shown !== target) raf = requestAnimationFrame(tick);
    };
    const frame = () => {
      const r = el.getBoundingClientRect();
      seen = r.bottom > 0 && r.top < window.innerHeight;
      target = progressOf(el);
      if (raf || (target === shown && ready)) return;
      last = performance.now();
      raf = requestAnimationFrame(tick);
    };

    let stop = () => {};
    const start = () => {
      if (gone) return;
      measure();
      shown = -1;
      stop = onScrollFrame(frame);
    };
    // the canvas must write with the page's own face: wait for the fonts
    (document.fonts?.ready ?? Promise.resolve()).then(start, start);

    const ro = new ResizeObserver(() => {
      if (!ready) return;
      measure();
      draw(Math.max(0, shown));
    });
    ro.observe(pn);

    return () => {
      gone = true;
      stop();
      cancelAnimationFrame(raf);
      ro.disconnect();
      el.removeAttribute("data-moving");
      el.style.removeProperty("--fit");
      for (const x of [a, b]) {
        x.style.transform = "";
        x.style.opacity = "";
        x.style.visibility = "";
      }
      b.removeAttribute("data-here");
    };
  }, [live, lang]);

  return (
    <section ref={root} className="jr" data-mode={live ? "live" : undefined} aria-label={title}>
      <div ref={pin} className="jr-pin">
        <canvas ref={canvas} className="jr-canvas" aria-hidden="true" />
        <div className="jr-spread">
          <article ref={pageA} className="jr-page a">
            <div className="pg-head">
              <span>{running}</span>
              <b>{title}</b>
            </div>
            <h2>{title}</h2>
            <div className="jr-text">
              <Words paragraphs={first} keys={keys} />
            </div>
            <div className="pg-folio">{num(lang, 1)}</div>
          </article>
          <article ref={pageB} className="jr-page b">
            <div className="pg-head">
              <span>{running}</span>
              <b>{title}</b>
            </div>
            <div className="jr-text">
              {second.map((p, i) => (
                <p key={i}>{p}</p>
              ))}
            </div>
            <div className="jr-cta">
              {actions.map((x) => (
                <Link key={x.path} href={href(lang, x.path)} className={x.line ? "btn btn-line" : "btn"}>
                  {x.label}
                  {x.line ? null : <Arrow />}
                </Link>
              ))}
            </div>
            <div className="pg-folio">{num(lang, 2)}</div>
          </article>
        </div>
        <p className="jr-hint" aria-hidden="true">
          {hint}
        </p>
      </div>
    </section>
  );
}
