"use client";

import Link from "next/link";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { clamp01, lerp, onScrollFrame, progressOf, smooth, useMotion } from "@/components/fx/motion";
import { href, num, type Lang } from "@/lib/i18n";
import { Arrow } from "@/components/site/icons";

/**
 * A journey into the page. Two pages of the preface lie open; with motion only the first is shown, pinned, and
 * the scroll carries the reader *into* it: the words — until then ordinary text — are redrawn on a canvas at
 * exactly their places, each at a depth of its own, and the camera moves forward through them. Ordinary words
 * drift past; the key words (the old craft, then the new media) come close one by one, in orange, and pass by
 * the reader's side. At the far end the next page waits, grows, and becomes real text again.
 *
 * The trick that makes the start seamless: a word at depth z is placed at (its flat position × z) and drawn
 * z times larger, so from the starting point every word projects exactly where the page had it.
 */
type Unit = { text: string; key: boolean; fx: number; fy: number; z: number; order: number; lift: number };

const TRAVEL = 3.4; // how deep the camera goes (the page's own depth is 1)
const FRAME_Z = 0.42; // the paper itself: the first thing the reader passes through
const READ = 3.1; // the scale at which a key word is steered beside the reader
const JOINED = new Set(["دیجیتال", "مصنوعی", "libraries", "intelligence."]);

/** a steady pseudo-random number for a word's index, so a re-measure keeps every depth */
function rnd(i: number): number {
  const x = Math.sin(i * 127.1 + 311.7) * 43758.5453;
  return x - Math.floor(x);
}

function catmull(p0: number, p1: number, p2: number, p3: number, t: number): number {
  const t2 = t * t;
  const t3 = t2 * t;
  return 0.5 * (2 * p1 + (p2 - p0) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t2 + (3 * p1 - p0 - 3 * p2 + p3) * t3);
}

/** the words of the paragraphs, each in a span the journey can measure; key words keep their group together */
function Words({ paragraphs, keys }: { paragraphs: string[]; keys: string[] }) {
  let next = 0;
  return (
    <>
      {paragraphs.map((p, pi) => {
        const out: ReactNode[] = [];
        const words = p.split(" ");
        for (let i = 0; i < words.length; i++) {
          let w = words[i];
          let key = false;
          if (next < keys.length && w === keys[next]) {
            key = true;
            next++;
            while (next < keys.length && JOINED.has(keys[next]) && words[i + 1] === keys[next]) {
              w += ` ${words[++i]}`;
              next++;
            }
          }
          out.push(
            <span key={i} className={key ? "jr-w jr-k" : "jr-w"}>
              {w}
            </span>,
          );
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
    let way: { c: number; x: number; y: number }[] = [];
    let font = { size: 20, family: "serif", weight: "400", ascent: 0.8 };
    let W = 0;
    let H = 0;
    let dpr = 1;
    let ready = false;
    let gone = false;
    let lastP = -1;

    const measure = () => {
      const pr = pn.getBoundingClientRect();
      W = pr.width;
      H = pr.height;
      dpr = Math.min(2, window.devicePixelRatio || 1);
      cv.width = Math.round(W * dpr);
      cv.height = Math.round(H * dpr);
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
      const spans = Array.from(a.querySelectorAll<HTMLElement>(".jr-w"));
      const cx = W / 2;
      const cy = H / 2;
      let nKey = 0;
      const total = spans.filter((s) => s.classList.contains("jr-k")).length;
      units = spans.map((s, i) => {
        const r = s.getBoundingClientRect();
        const key = s.classList.contains("jr-k");
        // key words are strung along the road in reading order; the others fill the depth around them
        // (roughly in reading order too, so the first lines are passed first and the road never runs empty)
        const z = key ? 0.95 + (total > 1 ? (nKey++ / (total - 1)) * 2.2 : 0) : 0.55 + 2.75 * clamp01(0.62 * (i / Math.max(1, spans.length - 1)) + 0.38 * rnd(i));
        return {
          text: s.textContent || "",
          key,
          fx: r.left - pr.left + r.width / 2 - cx,
          // the baseline: an inline box is as tall as the font's own ascent + descent
          fy: r.top - pr.top + r.height * font.ascent - cy,
          z,
          order: i,
          // neighbouring key words of one line drift apart as the flight begins, so they do not cover each other
          lift: key ? ((nKey % 3) - 1) * font.size * 1.7 : 0,
        };
      });
      a.style.transform = keepA;
      // the road: the camera is steered so that every key word, when it is large enough to read, passes at the
      // reader's side — on the side of the page it came from, but well inside the window
      const keysOnly = units.filter((u) => u.key);
      const sideX = Math.min(W * 0.24, 330);
      const sideY = H * 0.17;
      way = [{ c: 0, x: 0, y: 0 }];
      keysOnly.forEach((u, k) => {
        const ox = Math.sign(u.fx || 1) * Math.min(Math.abs(u.fx) * 1.1 + 50, sideX);
        const oy = Math.max(-sideY, Math.min(sideY, u.fy * 0.8)) + (k % 2 ? 1 : -1) * H * 0.045;
        way.push({ c: u.z * (1 - 1 / READ), x: u.fx * u.z - (ox * u.z) / READ, y: u.fy * u.z - (oy * u.z) / READ });
      });
      way.push({ c: TRAVEL, x: 0, y: 0 });
      units.sort((p, q) => q.z - p.z);
      ready = true;
    };

    const camera = (c: number): [number, number] => {
      let i = 0;
      while (i < way.length - 2 && c > way[i + 1].c) i++;
      const p1 = way[i];
      const p2 = way[i + 1];
      const p0 = way[Math.max(0, i - 1)];
      const p3 = way[Math.min(way.length - 1, i + 2)];
      const t = clamp01((c - p1.c) / Math.max(0.0001, p2.c - p1.c));
      // straight ahead while the paper itself is being passed, then the steering sets in
      const gate = smooth(0.12, 0.6, c);
      return [catmull(p0.x, p1.x, p2.x, p3.x, t) * gate, catmull(p0.y, p1.y, p2.y, p3.y, t) * gate];
    };

    const draw = (p: number) => {
      if (!ready) return;
      const moving = p > 0.012;
      el.toggleAttribute("data-moving", moving);
      g.setTransform(1, 0, 0, 1, 0, 0);
      g.clearRect(0, 0, cv.width, cv.height);
      // the first stretch is still; then a steady flight with soft ends; the last stretch rests on the next page
      const t = clamp01((p - 0.03) / 0.85);
      const c = TRAVEL * (0.45 * t + 0.55 * t * t * (3 - 2 * t));
      const [camX, camY] = camera(c);

      // the paper of the first page: it comes at the reader and is passed
      const fz = FRAME_Z - c;
      if (fz > 0.03) {
        const s = FRAME_Z / fz;
        a.style.transform = `translate3d(${(-camX / fz).toFixed(1)}px, ${(-camY / fz).toFixed(1)}px, 0) scale(${s.toFixed(4)})`;
        a.style.opacity = String(1 - smooth(1.5, 2.7, s));
        a.style.visibility = "";
      } else {
        a.style.opacity = "0";
        a.style.visibility = "hidden";
      }

      // the next page, waiting at the end of the road
      const bz = TRAVEL + 1 - c;
      const sb = 1 / bz;
      b.style.transform = `translate3d(${(-camX / bz).toFixed(1)}px, ${(-camY / bz).toFixed(1)}px, 0) scale(${sb.toFixed(4)})`;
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
      const apart = smooth(0.05, 0.7, c);
      for (const u of units) {
        const dz = u.z - c;
        if (dz <= 0.03) continue;
        const s = u.z / dz;
        const size = font.size * s;
        if (size > 520) continue;
        const x = cx + (u.fx * u.z - camX) / dz;
        const y = cy + ((u.fy + u.lift * apart) * u.z - camY) / dz;
        if (x < -W * 0.6 || x > W * 1.6 || y < -H * 0.4 || y > H * 1.5) continue;
        // far words stand in the haze of the paper; a word about to pass thins out
        const near = u.key ? 1 - smooth(4.4, 8, s) : 1 - smooth(2.4, 4.8, s);
        const haze = lerp(1, 1 - 0.8 * smooth(0.9, 3, dz), fog);
        const alpha = near * (u.key ? Math.max(haze, lerp(1, 0.55, fog)) : haze);
        if (alpha < 0.012) continue;
        g.globalAlpha = alpha;
        g.font = `${u.key && s > 1.2 ? 600 : font.weight} ${size.toFixed(1)}px ${font.family}`;
        if (u.key) {
          const k = tint;
          g.fillStyle = `rgb(${Math.round(lerp(21, 242, k))} ${Math.round(lerp(21, 101, k))} ${Math.round(lerp(20, 34, k))})`;
        } else g.fillStyle = "#151514";
        g.fillText(u.text, x, y);
      }
      g.globalAlpha = 1;
    };

    const frame = () => {
      const p = progressOf(el);
      if (p === lastP && ready) return;
      lastP = p;
      draw(p);
    };

    let stop = () => {};
    const start = () => {
      if (gone) return;
      measure();
      lastP = -1;
      stop = onScrollFrame(frame);
    };
    // the canvas must write with the page's own face: wait for the fonts
    (document.fonts?.ready ?? Promise.resolve()).then(start, start);

    const ro = new ResizeObserver(() => {
      if (!ready) return;
      measure();
      lastP = -1;
      frame();
    });
    ro.observe(pn);

    return () => {
      gone = true;
      stop();
      ro.disconnect();
      el.removeAttribute("data-moving");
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
