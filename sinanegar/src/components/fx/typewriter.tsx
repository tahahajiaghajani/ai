"use client";

import { useCallback, useEffect, useMemo, useRef, useState, type CSSProperties } from "react";
import { typeUnits } from "@/lib/typeset";
import { afterIntro, introGone, motionAllowed } from "@/components/fx/motion";

/**
 * The opening of the site: an old typewriter writes the name and the slogan. The typebars really swing — a fan
 * of bars lies under a fixed print point, the bar of each letter rises, strikes, and at that instant the letter
 * is on the paper; the ribbon hops, the carriage (the paper) steps one letter over, and at the end of a line it
 * returns. The words in `accent` are typed with the orange half of the ribbon.
 * The server sends the finished text; this only plays over it (and never without motion).
 *
 * It plays as soon as the fonts are in — on a first visit, as the white sheet begins to fade. Only a deliberate gesture
 * ends it early — the skip button, a click on the paper, Escape, Enter or the space bar — or the visitor
 * scrolling the machine (almost) out of sight; scrolling past it, turning a phone or resizing the window does not.
 */
const BARS = 41;
const SPREAD = 58;
const REST = -57; // the resting tilt of a bar — the same number as in fx.css
/** below this share of the stage in sight the typing is over: the visitor has moved on */
const SEEN = 0.35;

type Labels = { skip: string; cue: string };

const sleep = (ms: number) => new Promise<void>((r) => setTimeout(r, ms));

/** the share of an element inside the window */
function inSight(el: Element): number {
  const r = el.getBoundingClientRect();
  if (!r.height) return 0;
  return Math.max(0, Math.min(r.bottom, window.innerHeight) - Math.max(r.top, 0)) / r.height;
}

export function Typewriter({ lines, accent, cornerA, cornerB, labels }: { lines: string[]; accent?: string; cornerA: string; cornerB: string; labels: Labels }) {
  const root = useRef<HTMLElement>(null);
  const paper = useRef<HTMLDivElement>(null);
  const text = useRef<HTMLHeadingElement>(null);
  const machine = useRef<HTMLDivElement>(null);
  const ribbon = useRef<HTMLSpanElement>(null);
  const token = useRef(0);
  const [state, setState] = useState<"idle" | "typing" | "done">("idle");

  const typed = useMemo(
    () =>
      lines.map((line) => {
        const at = accent ? line.indexOf(accent) : -1;
        let pos = 0;
        return typeUnits(line).map((u) => {
          const start = pos;
          pos += u.raw.length;
          return { ...u, o: at >= 0 && start >= at && start < at + (accent?.length ?? 0) };
        });
      }),
    [lines, accent],
  );

  const bars = useMemo(
    () =>
      Array.from({ length: BARS }, (_, i) => {
        const a = -SPREAD + (2 * SPREAD * i) / (BARS - 1);
        const r = (a * Math.PI) / 180;
        return { a: a.toFixed(3), sx: Math.sin(r).toFixed(5), cx: Math.cos(r).toFixed(5) };
      }),
    [],
  );

  const strike = useCallback((index: number, orange = false) => {
    const el = root.current?.querySelectorAll<HTMLElement>(".tw-bar")[index];
    if (!el) return;
    const a = -Number(bars[index].a);
    const rest = `rotateZ(${a}deg) rotateX(${REST}deg)`;
    const hit = `rotateZ(${a}deg) rotateX(0deg)`;
    el.style.zIndex = "4";
    const anim = el.animate(
      [
        { transform: rest, easing: "cubic-bezier(.6,0,.9,.5)" },
        { transform: hit, offset: 0.27, easing: "linear" },
        { transform: hit, offset: 0.4, easing: "cubic-bezier(.2,.6,.4,1)" },
        { transform: rest },
      ],
      { duration: 205 },
    );
    anim.onfinish = () => {
      el.style.zIndex = "";
    };
    const rb = ribbon.current;
    if (rb) {
      rb.classList.toggle("orange", orange);
      rb.classList.add("up");
      setTimeout(() => rb.classList.remove("up"), 75);
    }
  }, [bars]);

  const barOf = (c: string) => ((c.codePointAt(0) ?? 0) * 13 + 5) % BARS;

  const finish = useCallback((animated: boolean) => {
    token.current += 1;
    const el = root.current;
    if (!el) return;
    el.querySelectorAll(".tw-u").forEach((u) => u.classList.add("on"));
    if (paper.current) {
      paper.current.style.transition = animated ? "transform 1s cubic-bezier(.22,.8,.2,1)" : "none";
      paper.current.style.transform = "none";
    }
    setState("done");
  }, []);

  const play = useCallback(async () => {
    const el = root.current;
    const pp = paper.current;
    const mc = machine.current;
    const stage = el?.querySelector<HTMLElement>(".tw-stage");
    if (!el || !pp || !mc || !stage) return;
    const my = ++token.current;
    const alive = () => token.current === my;
    const units = Array.from(el.querySelectorAll<HTMLElement>(".tw-u"));
    units.forEach((u) => u.classList.remove("on"));
    setState("typing");

    // where every keystroke lands on the resting paper. The print point is the middle of the stage, where the
    // machine stands; on a narrow screen the carriage carries a long line past the edge, as a real one does.
    let pos: { x: number; y: number; line: Element | null }[] = [];
    let px = 0;
    let py = 0;
    let size = "";
    let at = 0;
    const measure = () => {
      pp.style.transition = "none";
      pp.style.transform = "none";
      const sr = stage.getBoundingClientRect();
      size = `${sr.width}x${sr.height}`;
      pos = units.map((u) => {
        const r = u.getBoundingClientRect();
        const lr = (u.parentElement as HTMLElement).getBoundingClientRect();
        return { x: r.left + r.width / 2 - sr.left, y: lr.top + lr.height / 2 - sr.top, line: u.parentElement };
      });
      px = sr.width / 2;
      py = mc.offsetTop;
    };
    const move = (i: number, ms: number, ease = "cubic-bezier(.3,.7,.3,1)") => {
      // once the typing is over (skipped, say, during the pause of a space) the finished page stays where it is
      if (!alive()) return;
      at = i;
      pp.style.transition = ms ? `transform ${ms}ms ${ease}` : "none";
      pp.style.transform = `translate3d(${px - pos[i].x}px, ${py - pos[i].y}px, 0)`;
    };
    // a turned phone or a resized window moves the letters: measure them again and type on
    const refit = () => {
      if (!alive()) return;
      const sr = stage.getBoundingClientRect();
      if (`${sr.width}x${sr.height}` === size) return;
      measure();
      move(at, 0);
    };

    measure();
    window.addEventListener("resize", refit);
    try {
      // feed the paper in
      move(0, 460, "cubic-bezier(.22,.8,.2,1)");
      await sleep(520);

      for (let i = 0; i < units.length; i++) {
        if (!alive()) return;
        const u = units[i];
        const c = u.dataset.c || "";
        if (u.dataset.s !== undefined) {
          await sleep(50 + Math.random() * 30);
        } else {
          strike(barOf(c), u.classList.contains("o"));
          await sleep(55);
          if (!alive()) return;
          u.style.setProperty("--ink", (0.84 + Math.random() * 0.16).toFixed(2));
          u.classList.add("on");
          text.current?.animate([{ transform: "translateY(0)" }, { transform: "translateY(1.5px)" }, { transform: "translateY(0)" }], { duration: 90 });
        }
        if (i + 1 >= units.length) break;
        if (pos[i + 1].line !== pos[i].line) {
          // end of the line: a breath, then the carriage returns and the platen turns one line
          await sleep(360);
          if (!alive()) return;
          move(i + 1, 440, "cubic-bezier(.5,0,.2,1)");
          await sleep(600);
        } else {
          move(i + 1, 60);
          await sleep(24 + Math.random() * 34 + (/[،,؛;.:]/.test(c) ? 200 : 0));
        }
      }
      await sleep(520);
      if (alive()) finish(true);
    } finally {
      window.removeEventListener("resize", refit);
    }
  }, [finish, strike]);

  // start: once the fonts are in and — on the first visit — as the sheet over the written logo starts to fade
  useEffect(() => {
    if (!motionAllowed()) {
      setState("done");
      return;
    }
    let gone = false;
    let timer = 0;
    let wait = () => {};
    const begin = () => {
      wait = afterIntro(() => {
        void document.fonts.ready.then(() => {
          window.clearTimeout(timer);
          timer = window.setTimeout(start, 60);
        });
      }, true);
    };
    const start = () => {
      const el = root.current;
      if (gone || !el) return;
      // the sheet came back (the page was taken over late): wait for it again
      if (!introGone(true)) return begin();
      // stillness asked for while it waited, or a visitor who has already scrolled past: the page is simply written
      if (!motionAllowed() || inSight(el.querySelector(".tw-stage") ?? el) < SEEN) finish(false);
      else void play();
    };
    begin();
    const still = () => !motionAllowed() && finish(false);
    window.addEventListener("sn:motion", still);
    return () => {
      gone = true;
      token.current += 1;
      wait();
      window.clearTimeout(timer);
      window.removeEventListener("sn:motion", still);
    };
  }, [finish, play]);

  // while typing: a deliberate gesture shows the finished page, and so does leaving the machine behind
  useEffect(() => {
    if (state !== "typing") return;
    const el = root.current;
    const stage = el?.querySelector(".tw-stage");
    if (!el || !stage) return;
    const done = () => finish(true);
    // not a key held down, nor one meant for the white sheet still fading above it (html[data-intro] until it lifts)
    const key = (e: KeyboardEvent) =>
      !e.repeat && !document.documentElement.dataset.intro && ["Escape", "Enter", " "].includes(e.key) && done();
    const io = new IntersectionObserver((entries) => entries.some((e) => e.intersectionRatio < SEEN) && finish(false), { threshold: [SEEN] });
    io.observe(stage);
    el.addEventListener("click", done);
    window.addEventListener("keydown", key);
    return () => {
      io.disconnect();
      el.removeEventListener("click", done);
      window.removeEventListener("keydown", key);
    };
  }, [state, finish]);

  // afterwards the machine still answers the visitor's own keyboard
  useEffect(() => {
    if (state !== "done") return;
    const key = (e: KeyboardEvent) => {
      if (e.key.length !== 1 || e.key === " " || e.ctrlKey || e.metaKey || e.altKey || !motionAllowed()) return;
      const t = e.target as HTMLElement | null;
      if (t && (t.isContentEditable || /^(input|textarea|select)$/i.test(t.tagName))) return;
      const r = root.current?.getBoundingClientRect();
      if (!r || r.bottom < 200) return;
      strike(barOf(e.key));
    };
    window.addEventListener("keydown", key);
    return () => window.removeEventListener("keydown", key);
  }, [state, strike]);

  return (
    <section ref={root} className="tw" data-state={state}>
      <div className="tw-stage">
        <span className="tw-corner a t-type">{cornerA}</span>
        <span className="tw-corner b t-type">{cornerB}</span>
        <div className="tw-paper" ref={paper}>
          <h1 className="tw-text" ref={text}>
            <span className="sr">{lines.join(" ")}</span>
            {typed.map((units, i) => (
              <span className="tw-line" key={i} aria-hidden="true">
                {units.map((u, j) => (
                  <span key={j} className={u.o ? "tw-u o" : "tw-u"} data-c={u.raw} data-s={u.space ? "" : undefined}>
                    {u.t}
                  </span>
                ))}
              </span>
            ))}
          </h1>
        </div>
        <div className="tw-machine" ref={machine} aria-hidden="true">
          <div className="tw-scale" />
          <svg className="tw-seg" viewBox="-1.14 -0.12 2.28 1.26" fill="none">
            <path d="M -0.8746 0.4848 A 1 1 0 0 0 0.8746 0.4848" stroke="var(--color-ink)" strokeWidth="0.05" strokeLinecap="round" />
            <path d="M -0.9358 0.5187 A 1.07 1.07 0 0 0 0.9358 0.5187" stroke="var(--color-ash)" strokeWidth="0.008" />
          </svg>
          <div className="tw-basket">
            {bars.map((b, i) => (
              <i key={i} className="tw-bar" style={{ "--a": b.a, "--sx": b.sx, "--cx": b.cx } as CSSProperties}>
                <b />
              </i>
            ))}
          </div>
          <div className="tw-guide">
            <span className="tw-ribbon" ref={ribbon} />
          </div>
        </div>
        <div className="tw-cue t-type">
          <span>{labels.cue}</span>
        </div>
        {state === "typing" ? (
          <div className="tw-tools">
            <button type="button" onClick={() => finish(true)}>
              {labels.skip}
            </button>
          </div>
        ) : null}
      </div>
    </section>
  );
}
