"use client";

import { useEffect, useRef, useState } from "react";
import { easeInOut, motionAllowed } from "@/components/fx/motion";

/**
 * The mark of Sinanegar, written as a calligrapher would: the outline of every stroke comes from the original
 * artwork, and inside it the ink spreads along the path a reed pen takes (src/content/logo.json — outlines plus
 * pen strokes with their widths and timing, traced by scripts/logo/build_logo.py). When the writing ends the
 * crisp SVG takes over. Without motion only the SVG is shown.
 */
type Stroke = { t0: number; t1: number; pts: number[] };
type Doc = { w: number; h: number; comps: { d: string; strokes: Stroke[] }[] };

// the canvas is larger than the mark so the pen has room: the offsets match .lw-canvas in fx.css
const OX = 0.06;
const OY = 0.34;
const GROW = 1.4;
const PEN_ANGLE = (-52 * Math.PI) / 180;

function penPath(g: CanvasRenderingContext2D) {
  // nib at the origin, the reed runs along +x
  g.beginPath();
  g.moveTo(0, -6);
  g.lineTo(64, -15);
  g.lineTo(436, -15);
  g.quadraticCurveTo(446, 0, 436, 15);
  g.lineTo(64, 15);
  g.lineTo(0, 7);
  g.closePath();
}

export function LogoWriting({
  play = "view",
  duration = 3600,
  white = false,
  again,
  skip = 0,
  onDone,
  className = "",
  alt,
}: {
  /** "now": on mount · "view": when it scrolls into view */
  play?: "now" | "view";
  duration?: number;
  white?: boolean;
  /** label of a «write it again» button (none when omitted) */
  again?: string;
  /** change this number to jump to the finished mark */
  skip?: number;
  onDone?: () => void;
  className?: string;
  alt: string;
}) {
  const box = useRef<HTMLDivElement>(null);
  const canvas = useRef<HTMLCanvasElement>(null);
  const [state, setState] = useState<"wait" | "writing" | "done">("wait");
  const done = useRef(onDone);
  done.current = onDone;
  const api = useRef<{ run: () => void; end: () => void } | null>(null);

  useEffect(() => {
    const el = box.current;
    const cv = canvas.current;
    if (!el || !cv) return;
    if (!motionAllowed()) {
      setState("done");
      done.current?.();
      return;
    }
    let raf = 0;
    let gone = false;
    let io: IntersectionObserver | null = null;
    let finished = false;

    const end = () => {
      if (finished) return;
      finished = true;
      cancelAnimationFrame(raf);
      setState("done");
      done.current?.();
    };
    api.current = { run: () => {}, end };

    import("@/content/logo.json")
      .then((m) => {
        if (gone) return;
        const doc = m.default as Doc;
        const paths = doc.comps.map((c) => new Path2D(c.d));
        const strokes = doc.comps.flatMap((c) => c.strokes).sort((a, b) => a.t0 - b.t0);
        const g = cv.getContext("2d");
        if (!g) return end();
        const color = white ? "#ffffff" : "#141413";

        const at = (s: Stroke, f: number): [number, number] => {
          const n = s.pts.length / 3;
          const j = Math.min(n - 1, Math.max(0, Math.floor(f)));
          const k = Math.min(n - 1, j + 1);
          const u = Math.min(1, Math.max(0, f - j));
          return [s.pts[j * 3] + (s.pts[k * 3] - s.pts[j * 3]) * u, s.pts[j * 3 + 1] + (s.pts[k * 3 + 1] - s.pts[j * 3 + 1]) * u];
        };

        const draw = (t: number) => {
          const dpr = Math.min(2, window.devicePixelRatio || 1);
          const cssW = el.clientWidth * GROW;
          const cssH = el.clientHeight * GROW;
          if (cv.width !== Math.round(cssW * dpr) || cv.height !== Math.round(cssH * dpr)) {
            cv.width = Math.round(cssW * dpr);
            cv.height = Math.round(cssH * dpr);
          }
          const k = (el.clientWidth / doc.w) * dpr;
          g.setTransform(1, 0, 0, 1, 0, 0);
          g.clearRect(0, 0, cv.width, cv.height);
          g.setTransform(k, 0, 0, k, OX * doc.w * k, OY * doc.h * k);
          g.fillStyle = color;

          doc.comps.forEach((c, i) => {
            const last = c.strokes[c.strokes.length - 1];
            if (t >= last.t1) return g.fill(paths[i], "evenodd");
            if (t < c.strokes[0].t0) return;
            g.save();
            g.clip(paths[i], "evenodd");
            g.beginPath();
            for (const s of c.strokes) {
              if (t < s.t0) break;
              const n = s.pts.length / 3;
              const f = easeInOut(Math.min(1, (t - s.t0) / (s.t1 - s.t0))) * (n - 1);
              const full = Math.floor(f);
              for (let j = 0; j <= full; j++) {
                const x = s.pts[j * 3];
                const y = s.pts[j * 3 + 1];
                const r = s.pts[j * 3 + 2] * 1.12 + 2;
                g.moveTo(x + r, y);
                g.arc(x, y, r, 0, Math.PI * 2);
                if (j < full) {
                  const mx = (x + s.pts[j * 3 + 3]) / 2;
                  const my = (y + s.pts[j * 3 + 4]) / 2;
                  g.moveTo(mx + r, my);
                  g.arc(mx, my, r, 0, Math.PI * 2);
                }
              }
              if (full < n - 1) {
                const [x, y] = at(s, f);
                const r = s.pts[full * 3 + 2] * 1.12 + 2;
                g.moveTo(x + r, y);
                g.arc(x, y, r, 0, Math.PI * 2);
              }
            }
            g.fill();
            g.restore();
          });

          // the pen: on the paper during a stroke, lifted in an arc between two strokes
          let pen: [number, number] | null = null;
          let lift = 0;
          let alpha = 1;
          const first = strokes[0];
          const lastS = strokes[strokes.length - 1];
          if (t < first.t0) {
            const u = t / Math.max(first.t0, 0.0001);
            const [x, y] = at(first, 0);
            pen = [x + (1 - u) * 60, y - (1 - u) * 80];
            lift = 1 - u;
            alpha = Math.min(1, u * 3 + 0.2);
          } else if (t >= lastS.t1) {
            const u = Math.min(1, (t - lastS.t1) / Math.max(1 - lastS.t1, 0.0001));
            const [x, y] = at(lastS, lastS.pts.length / 3 - 1);
            pen = [x + u * 90, y - u * 120];
            lift = u;
            alpha = 1 - u;
          } else {
            for (let i = 0; i < strokes.length; i++) {
              const s = strokes[i];
              if (t >= s.t0 && t <= s.t1) {
                pen = at(s, easeInOut((t - s.t0) / (s.t1 - s.t0)) * (s.pts.length / 3 - 1));
                break;
              }
              const next = strokes[i + 1];
              if (next && t > s.t1 && t < next.t0) {
                const u = easeInOut((t - s.t1) / (next.t0 - s.t1));
                const a = at(s, s.pts.length / 3 - 1);
                const b = at(next, 0);
                pen = [a[0] + (b[0] - a[0]) * u, a[1] + (b[1] - a[1]) * u];
                lift = Math.sin(Math.PI * u);
                break;
              }
            }
          }
          if (pen && alpha > 0.01) {
            g.save();
            g.globalAlpha = alpha * 0.16;
            g.fillStyle = "#000";
            g.beginPath();
            g.ellipse(pen[0] + 10 + lift * 26, pen[1] + 12 + lift * 30, 46, 13, PEN_ANGLE, 0, Math.PI * 2);
            g.fill();
            g.globalAlpha = alpha;
            g.translate(pen[0] - lift * 6, pen[1] - lift * 34);
            g.rotate(PEN_ANGLE);
            const grad = g.createLinearGradient(0, -15, 0, 15);
            grad.addColorStop(0, "#f0ece3");
            grad.addColorStop(0.55, "#d6d0c2");
            grad.addColorStop(1, "#a9a292");
            penPath(g);
            g.fillStyle = grad;
            g.fill();
            g.lineWidth = 1.6;
            g.strokeStyle = "#5d584e";
            g.stroke();
            // the inked nib and the orange binding
            g.beginPath();
            g.moveTo(0, -6);
            g.lineTo(40, -11.6);
            g.lineTo(40, 12);
            g.lineTo(0, 7);
            g.closePath();
            g.fillStyle = "#171716";
            g.fill();
            g.fillStyle = "#f26522";
            g.fillRect(150, -15, 13, 30);
            g.restore();
          }
        };

        const run = () => {
          if (gone) return;
          finished = false;
          cancelAnimationFrame(raf);
          setState("writing");
          const t0 = performance.now();
          const tick = (now: number) => {
            const t = Math.min(1, (now - t0) / duration);
            draw(t);
            if (t < 1) raf = requestAnimationFrame(tick);
            else end();
          };
          raf = requestAnimationFrame(tick);
        };
        api.current = { run, end };

        if (play === "now") run();
        else {
          io = new IntersectionObserver(
            (entries) => {
              if (entries.some((e) => e.isIntersecting)) {
                io?.disconnect();
                run();
              }
            },
            { threshold: 0.4 },
          );
          io.observe(el);
        }
      })
      .catch(end);

    return () => {
      gone = true;
      cancelAnimationFrame(raf);
      io?.disconnect();
    };
  }, [play, duration, white]);

  useEffect(() => {
    if (skip > 0) api.current?.end();
  }, [skip]);

  return (
    <div className={className}>
      <div ref={box} className="lw" data-state={state}>
        <img className="lw-still" src={white ? "/brand/logo-white.svg" : "/brand/logo.svg"} alt={alt} width={1000} height={974} />
        <canvas ref={canvas} className="lw-canvas" aria-hidden="true" />
      </div>
      {again ? (
        <div className="mt-6 text-center">
          <button type="button" className="lw-again" onClick={() => api.current?.run()} disabled={state === "writing"}>
            {again}
          </button>
        </div>
      ) : null}
    </div>
  );
}
