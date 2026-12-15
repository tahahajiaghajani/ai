"use client";

import { useCallback, useEffect, useMemo, useRef, useState, type CSSProperties } from "react";
import { typeUnits } from "@/lib/typeset";
import { motionAllowed } from "@/components/fx/motion";

/**
 * The opening of the site: an old typewriter writes the name and the slogan. The typebars really swing — a fan
 * of bars lies under a fixed print point, the bar of each letter rises, strikes, and at that instant the letter
 * is on the paper; the ribbon hops, the carriage (the paper) steps one letter over, and at the end of a line it
 * rings and returns. The words in `accent` are typed with the orange half of the ribbon.
 * The server sends the finished text; this only plays over it (and never without motion).
 */
const BARS = 41;
const SPREAD = 58;
const REST = -57; // the resting tilt of a bar — the same number as in fx.css

type Labels = { skip: string; replay: string; soundOn: string; soundOff: string; cue: string };

class Sfx {
  private ctx: AudioContext;
  private noise: AudioBuffer;
  constructor() {
    const Ctor = window.AudioContext || (window as unknown as { webkitAudioContext: typeof AudioContext }).webkitAudioContext;
    this.ctx = new Ctor();
    this.noise = this.ctx.createBuffer(1, this.ctx.sampleRate * 0.4, this.ctx.sampleRate);
    const d = this.noise.getChannelData(0);
    for (let i = 0; i < d.length; i++) d[i] = Math.random() * 2 - 1;
  }
  private burst(freq: number, q: number, gain: number, dur: number) {
    const t = this.ctx.currentTime;
    const src = this.ctx.createBufferSource();
    src.buffer = this.noise;
    const f = this.ctx.createBiquadFilter();
    f.type = "bandpass";
    f.frequency.value = freq;
    f.Q.value = q;
    const g = this.ctx.createGain();
    g.gain.setValueAtTime(gain, t);
    g.gain.exponentialRampToValueAtTime(0.001, t + dur);
    src.connect(f).connect(g).connect(this.ctx.destination);
    src.start(t, Math.random() * 0.2, dur + 0.02);
  }
  private tone(freq: number, gain: number, dur: number, type: OscillatorType = "sine") {
    const t = this.ctx.currentTime;
    const o = this.ctx.createOscillator();
    o.type = type;
    o.frequency.value = freq;
    const g = this.ctx.createGain();
    g.gain.setValueAtTime(gain, t);
    g.gain.exponentialRampToValueAtTime(0.001, t + dur);
    o.connect(g).connect(this.ctx.destination);
    o.start(t);
    o.stop(t + dur + 0.02);
  }
  key() {
    this.burst(2300 + Math.random() * 500, 1.1, 0.5, 0.045);
    this.tone(150, 0.3, 0.06, "triangle");
  }
  space() {
    this.burst(900, 0.8, 0.22, 0.06);
  }
  bell() {
    this.tone(2093, 0.16, 1.1);
    this.tone(3136, 0.07, 0.8);
  }
  ret() {
    this.burst(600, 0.6, 0.2, 0.38);
  }
  close() {
    void this.ctx.close();
  }
}

const sleep = (ms: number) => new Promise<void>((r) => setTimeout(r, ms));

export function Typewriter({ lines, accent, cornerA, cornerB, labels }: { lines: string[]; accent?: string; cornerA: string; cornerB: string; labels: Labels }) {
  const root = useRef<HTMLElement>(null);
  const paper = useRef<HTMLDivElement>(null);
  const text = useRef<HTMLHeadingElement>(null);
  const machine = useRef<HTMLDivElement>(null);
  const ribbon = useRef<HTMLSpanElement>(null);
  const token = useRef(0);
  const sfx = useRef<Sfx | null>(null);
  const [state, setState] = useState<"idle" | "typing" | "done">("idle");
  const [sound, setSound] = useState(false);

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
    if (machine.current) machine.current.style.transform = "";
    setState("done");
  }, []);

  const play = useCallback(async () => {
    const el = root.current;
    const pp = paper.current;
    const mc = machine.current;
    if (!el || !pp || !mc) return;
    const my = ++token.current;
    const alive = () => token.current === my;
    const stage = el.querySelector<HTMLElement>(".tw-stage")!;
    const units = Array.from(el.querySelectorAll<HTMLElement>(".tw-u"));
    units.forEach((u) => u.classList.remove("on"));
    setState("typing");

    // where every keystroke lands on the resting paper
    pp.style.transition = "none";
    pp.style.transform = "none";
    const sr = stage.getBoundingClientRect();
    const rtl = getComputedStyle(el).direction === "rtl";
    const R = el.querySelector<HTMLElement>(".tw-bar")?.offsetHeight || 260;
    const pos = units.map((u) => {
      const r = u.getBoundingClientRect();
      const lr = (u.parentElement as HTMLElement).getBoundingClientRect();
      return { x: r.left + r.width / 2 - sr.left, y: lr.top + lr.height / 2 - sr.top, line: u.parentElement };
    });
    const widest = Math.max(...Array.from(el.querySelectorAll<HTMLElement>(".tw-line")).map((l) => {
      const first = l.firstElementChild?.getBoundingClientRect();
      const last = l.lastElementChild?.getBoundingClientRect();
      return first && last ? Math.abs(last.left - first.left) + Math.max(first.width, last.width) : 0;
    }));
    // the print point: the middle of the stage when a whole line fits beside it, otherwise pushed towards the
    // side the line starts from (never so far that the fan of bars leaves the screen)
    const half = R * Math.sin((SPREAD * Math.PI) / 180) + 10;
    const px = rtl ? Math.min(sr.width / 2, Math.max(half, sr.width - widest - 14)) : Math.max(sr.width / 2, Math.min(sr.width - half, widest + 14));
    const py = mc.offsetTop;
    mc.style.transform = `translateX(${px - sr.width / 2}px)`;

    const move = (i: number, ms: number, ease = "cubic-bezier(.3,.7,.3,1)") => {
      pp.style.transition = `transform ${ms}ms ${ease}`;
      pp.style.transform = `translate3d(${px - pos[i].x}px, ${py - pos[i].y}px, 0)`;
    };
    // feed the paper in
    move(0, 720, "cubic-bezier(.22,.8,.2,1)");
    await sleep(860);

    for (let i = 0; i < units.length; i++) {
      if (!alive()) return;
      const u = units[i];
      const c = u.dataset.c || "";
      if (u.dataset.s !== undefined) {
        sfx.current?.space();
        await sleep(50 + Math.random() * 30);
      } else {
        strike(barOf(c), u.classList.contains("o"));
        await sleep(55);
        if (!alive()) return;
        u.style.setProperty("--ink", (0.84 + Math.random() * 0.16).toFixed(2));
        u.classList.add("on");
        sfx.current?.key();
        text.current?.animate([{ transform: "translateY(0)" }, { transform: "translateY(1.5px)" }, { transform: "translateY(0)" }], { duration: 90 });
      }
      if (i + 1 >= units.length) break;
      if (pos[i + 1].line !== pos[i].line) {
        // end of the line: the bell, then the carriage returns and the platen turns one line
        await sleep(120);
        sfx.current?.bell();
        await sleep(240);
        if (!alive()) return;
        sfx.current?.ret();
        move(i + 1, 440, "cubic-bezier(.5,0,.2,1)");
        await sleep(600);
      } else {
        move(i + 1, 60);
        await sleep(24 + Math.random() * 34 + (/[،,؛;.:]/.test(c) ? 200 : 0));
      }
    }
    await sleep(520);
    if (alive()) finish(true);
  }, [finish, strike]);

  // start: after the fonts are in and — on the first visit — after the logo has been written
  useEffect(() => {
    if (!motionAllowed()) {
      setState("done");
      return;
    }
    let gone = false;
    let timer = 0;
    const start = () => {
      if (gone) return;
      if (window.scrollY > window.innerHeight * 0.6) finish(false);
      else void play();
    };
    const begin = () => {
      window.clearTimeout(timer);
      void document.fonts.ready.then(() => {
        timer = window.setTimeout(start, 380);
      });
    };
    if (document.documentElement.dataset.intro) {
      window.addEventListener("sn:intro-done", begin, { once: true });
      timer = window.setTimeout(begin, 12000);
    } else begin();
    const still = () => !motionAllowed() && finish(false);
    window.addEventListener("sn:motion", still);
    return () => {
      gone = true;
      token.current += 1;
      window.clearTimeout(timer);
      window.removeEventListener("sn:intro-done", begin);
      window.removeEventListener("sn:motion", still);
    };
  }, [finish, play]);

  // while typing: any sign of impatience shows the finished page
  useEffect(() => {
    if (state !== "typing") return;
    const done = () => finish(true);
    const key = (e: KeyboardEvent) => ["Escape", "Enter", " "].includes(e.key) && done();
    const resize = () => finish(false);
    const el = root.current;
    el?.addEventListener("pointerdown", done);
    window.addEventListener("keydown", key);
    window.addEventListener("wheel", done, { passive: true });
    window.addEventListener("touchmove", done, { passive: true });
    window.addEventListener("resize", resize);
    return () => {
      el?.removeEventListener("pointerdown", done);
      window.removeEventListener("keydown", key);
      window.removeEventListener("wheel", done);
      window.removeEventListener("touchmove", done);
      window.removeEventListener("resize", resize);
    };
  }, [state, finish]);

  // afterwards the machine still answers the visitor's own keyboard
  useEffect(() => {
    if (state !== "done") return;
    const key = (e: KeyboardEvent) => {
      if (e.key.length !== 1 || e.ctrlKey || e.metaKey || e.altKey || !motionAllowed()) return;
      const t = e.target as HTMLElement | null;
      if (t && (t.isContentEditable || /^(input|textarea|select)$/i.test(t.tagName))) return;
      const r = root.current?.getBoundingClientRect();
      if (!r || r.bottom < 200) return;
      if (e.key !== " ") strike(barOf(e.key));
      if (e.key === " ") sfx.current?.space();
      else sfx.current?.key();
    };
    window.addEventListener("keydown", key);
    return () => window.removeEventListener("keydown", key);
  }, [state, strike]);

  useEffect(() => () => sfx.current?.close(), []);

  const toggleSound = () => {
    if (sound) {
      sfx.current?.close();
      sfx.current = null;
      setSound(false);
      return;
    }
    try {
      sfx.current = new Sfx();
      sfx.current.bell();
      setSound(true);
    } catch {}
  };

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
        <div className="tw-tools">
          {state === "typing" ? (
            <button type="button" onClick={() => finish(true)}>
              {labels.skip}
            </button>
          ) : (
            <button type="button" onClick={() => void play()}>
              {labels.replay}
            </button>
          )}
          <button type="button" onClick={toggleSound} aria-pressed={sound}>
            {sound ? labels.soundOn : labels.soundOff}
          </button>
        </div>
      </div>
    </section>
  );
}
