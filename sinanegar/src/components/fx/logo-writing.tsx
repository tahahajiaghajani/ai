"use client";

import { useEffect, useRef, useState } from "react";
import { easeInOut, motionAllowed } from "@/components/fx/motion";

/**
 * The mark of Sinanegar, written as a calligrapher would: the outline of every stroke comes from the original
 * artwork, and inside it the ink spreads along the path a reed pen takes (src/content/logo.json — outlines plus
 * pen strokes with their widths and timing, traced by scripts/logo/build_logo.py). The pen itself is never
 * drawn: only the writing appears. When it ends the crisp SVG takes over. Without motion only the SVG is shown.
 */
type Stroke = { t0: number; t1: number; pts: number[] };
type Doc = { w: number; h: number; comps: { d: string; strokes: Stroke[] }[] };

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
          // the canvas covers the mark's own box (.lw-canvas in fx.css)
          const dpr = Math.min(2, window.devicePixelRatio || 1);
          const cssW = el.clientWidth;
          const cssH = el.clientHeight;
          if (cv.width !== Math.round(cssW * dpr) || cv.height !== Math.round(cssH * dpr)) {
            cv.width = Math.round(cssW * dpr);
            cv.height = Math.round(cssH * dpr);
          }
          const k = (el.clientWidth / doc.w) * dpr;
          g.setTransform(1, 0, 0, 1, 0, 0);
          g.clearRect(0, 0, cv.width, cv.height);
          g.setTransform(k, 0, 0, k, 0, 0);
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
