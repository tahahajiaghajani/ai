"use client";

import { useCallback, useEffect, useId, useRef, useState, useSyncExternalStore, type CSSProperties, type KeyboardEvent, type PointerEvent } from "react";
import { num, type Lang } from "@/lib/i18n";
import type { PlayerLabels, Track } from "@/components/member/player-kit";
import { timecode } from "@/components/member/util";
import { LockIcon, PauseIcon, PlayIcon } from "@/components/site/icons";

/**
 * The player of a work's audio parts, set as a typed slip: mono time codes, hairlines, the progress an orange
 * pencil stroke over a grey line, the play button an ink disc. One <audio> element is reused for every part (a
 * phone lets a page start sound only from an element the listener has already started), and the bytes come only
 * through /api/part/<id>, which checks the right to them and answers Range requests.
 *
 * It remembers, per work and in this browser only, where each part was left and which part was last heard, and
 * offers to go on from there; it never plays on its own. Transport and time run left to right in both languages,
 * as on every tape deck. The server's HTML also lists the parts with the browser's own controls: that is what a
 * visitor without JavaScript (or whose script never arrived) hears with.
 * Give it `key={workId}` when the same page can show another work.
 */
const RATES = [0.75, 1, 1.25, 1.5, 2];
const RATE_KEY = "sn-play-rate";
/** several players may share a page (the shop's samples): the one that starts silences the others */
const PLAY_EVENT = "sn:play";

type Saved = { last?: string; at: Record<string, number> };

const never = () => () => {};

function readSaved(key: string): Saved {
  try {
    const v = JSON.parse(localStorage.getItem(key) || "null");
    if (v && typeof v === "object" && v.at && typeof v.at === "object") return { last: typeof v.last === "string" ? v.last : undefined, at: v.at };
  } catch {}
  return { at: {} };
}

/** why a part would not play: the session ended (sign in again), or anything else (try again) */
async function probe(id: string): Promise<"auth" | "other"> {
  try {
    const r = await fetch(`/api/part/${id}`, { headers: { range: "bytes=0-0" }, cache: "no-store", redirect: "manual" });
    return r.status === 401 || r.status === 403 ? "auth" : "other";
  } catch {
    return "other";
  }
}

const rateText = (lang: Lang, r: number) => `${num(lang, String(r)).replace(".", lang === "fa" ? "٫" : ".")}×`;

/** a turn of the reel with its seconds inside: back fifteen, forward thirty */
const Turn = ({ back = false, n }: { back?: boolean; n: string }) => (
  <>
    <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" style={back ? { transform: "scaleX(-1)" } : undefined}>
      <path d="M18.5 9.25A7.5 7.5 0 1 1 12 5.5" />
      <path d="M9.6 2.6 12.5 5.5 9.6 8.4" />
    </svg>
    <i aria-hidden="true">{n}</i>
  </>
);
const Skip = ({ back = false }: { back?: boolean }) => (
  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" style={back ? { transform: "scaleX(-1)" } : undefined}>
    <path d="M6.5 6.2v11.600L15 12 6.500 6.200ZM17.5 6v12" />
  </svg>
);

export function Player({
  lang,
  workId,
  title,
  byline,
  cover,
  tracks,
  labels,
  loginHref,
  compact = false,
}: {
  lang: Lang;
  /** names what is remembered of this work in the browser */
  workId: string;
  title: string;
  byline?: string;
  /** address of the cover picture, for the lock screen and the hardware keys' display */
  cover?: string | null;
  tracks: Track[];
  labels: PlayerLabels;
  /** where «sign in again» leads when the session has ended (the page adds itself as `next`) */
  loginHref: string;
  /** one line for a sample on a shop page: the disc, the title, the stroke */
  compact?: boolean;
}) {
  const uid = useId();
  /** true in the server's HTML and while React takes it over, false ever after */
  const fromServer = useSyncExternalStore(never, () => false, () => true);
  const storeKey = `sn-play:${workId}`;
  const firstOpen = tracks.findIndex((t) => !t.locked);
  const audio = useRef<HTMLAudioElement>(null);
  const bar = useRef<HTMLDivElement>(null);
  const [index, setIndex] = useState(Math.max(0, firstOpen));
  const [playing, setPlaying] = useState(false);
  const [waiting, setWaiting] = useState(false);
  const [started, setStarted] = useState(false);
  const [time, setTime] = useState(0);
  const [length, setLength] = useState(tracks[Math.max(0, firstOpen)]?.seconds || 0);
  const [rate, setRate] = useState(1);
  const [scrub, setScrub] = useState<number | null>(null);
  const [fault, setFault] = useState<"auth" | "other" | null>(null);
  const [offer, setOffer] = useState<{ index: number; at: number } | null>(null);
  const [heard, setHeard] = useState<Record<string, number>>({});
  /** what the handlers need of the latest render without being rebuilt by it */
  const live = useRef({ index, rate, saved: { at: {} } as Saved, begin: 0, touched: false, stamp: 0, beat: 0 });
  live.current.index = index;
  live.current.rate = rate;

  const track = tracks[index] as Track | undefined;
  const shown = scrub ?? time;
  const ratio = length > 0 ? Math.min(1, Math.max(0, shown / length)) : 0;
  const nextOpen = tracks.findIndex((t, i) => i > index && !t.locked);
  const prevOpen = tracks.reduce((found, t, i) => (i < index && !t.locked ? i : found), -1);

  /** writes down where the current part stands (at most every few seconds unless `now`) */
  const remember = useCallback(
    (now: boolean) => {
      const a = audio.current;
      const s = live.current;
      const t = tracks[s.index];
      if (!a || !t || !s.touched) return;
      const clock = Date.now();
      if (!now && clock - s.stamp < 4000) return;
      s.stamp = clock;
      const at = a.currentTime;
      // a part heard to its end starts afresh next time
      if (at > 1 && !(a.duration > 0 && at > a.duration - 2)) s.saved.at[t.id] = Math.floor(at);
      else delete s.saved.at[t.id];
      s.saved.last = t.id;
      try {
        localStorage.setItem(storeKey, JSON.stringify(s.saved));
      } catch {}
      setHeard({ ...s.saved.at });
    },
    [tracks, storeKey],
  );

  const start = useCallback(() => {
    const a = audio.current;
    if (!a) return;
    live.current.touched = true;
    window.dispatchEvent(new CustomEvent(PLAY_EVENT, { detail: uid }));
    setOffer(null);
    setStarted(true);
    // a refusal to start is not an error of the part; a part that cannot be fetched reports through onError
    a.play().catch(() => undefined);
  }, [uid]);

  /** puts a part on the deck at a position, and plays it when asked */
  const cue = useCallback(
    (i: number, at: number, play: boolean) => {
      const a = audio.current;
      const t = tracks[i];
      if (!a || !t || t.locked) return;
      remember(true);
      const s = live.current;
      s.index = i;
      s.begin = at;
      setIndex(i);
      setTime(at);
      setLength(t.seconds || 0);
      setFault(null);
      setScrub(null);
      setWaiting(false);
      a.src = `/api/part/${t.id}`;
      a.defaultPlaybackRate = s.rate;
      a.playbackRate = s.rate;
      if (play) start();
    },
    [tracks, remember, start],
  );

  const seek = useCallback((to: number) => {
    const a = audio.current;
    if (!a) return;
    const end = Number.isFinite(a.duration) && a.duration > 0 ? a.duration : 0;
    const at = Math.max(0, end ? Math.min(to, end - 0.25) : to);
    live.current.touched = true;
    // before the file has said how long it is, the wish is kept for that moment
    if (a.readyState === 0) live.current.begin = at;
    else a.currentTime = at;
    setTime(at);
  }, []);

  const toggle = () => {
    const a = audio.current;
    if (!a || !track || track.locked) return;
    if (fault) cue(index, time, true);
    else if (a.paused) start();
    else a.pause();
  };
  const jump = (by: number) => seek((audio.current?.currentTime ?? time) + by);
  /** the previous key first goes back to the beginning of the part, as on any deck */
  const step = (dir: 1 | -1) => {
    if (dir === 1 && nextOpen >= 0) cue(nextOpen, 0, playing);
    else if (dir === -1 && ((audio.current?.currentTime ?? 0) > 3 || prevOpen < 0)) seek(0);
    else if (dir === -1) cue(prevOpen, 0, playing);
  };
  const pick = (i: number) => {
    if (i === index && !fault) toggle();
    else cue(i, i === index ? time : live.current.saved.at[tracks[i].id] || 0, true);
  };
  const speed = (r: number) => {
    setRate(r);
    live.current.rate = r;
    const a = audio.current;
    if (a) a.defaultPlaybackRate = a.playbackRate = r;
    try {
      localStorage.setItem(RATE_KEY, String(r));
    } catch {}
  };

  /** the hardware keys and the lock screen call whatever these are now */
  const deck = useRef({ start, seek, jump, step });
  deck.current = { start, seek, jump, step };

  // on arrival: what was remembered of this work, and the part to begin with (nothing plays by itself)
  useEffect(() => {
    const a = audio.current;
    const s = live.current;
    s.saved = readSaved(storeKey);
    setHeard({ ...s.saved.at });
    try {
      const r = Number(localStorage.getItem(RATE_KEY));
      if (RATES.includes(r)) {
        s.rate = r;
        setRate(r);
      }
    } catch {}
    const last = tracks.findIndex((t) => t.id === s.saved.last && !t.locked);
    const at = last >= 0 ? s.saved.at[tracks[last].id] || 0 : 0;
    if (last >= 0 && at > 3) setOffer({ index: last, at });
    cue(last >= 0 ? last : firstOpen, at, false);
    const hush = (e: Event) => (e as CustomEvent).detail !== uid && a?.pause();
    const leave = () => remember(true);
    window.addEventListener(PLAY_EVENT, hush);
    window.addEventListener("pagehide", leave);
    return () => {
      window.removeEventListener(PLAY_EVENT, hush);
      window.removeEventListener("pagehide", leave);
      remember(true);
      if (a) {
        a.pause();
        a.removeAttribute("src");
        a.load();
      }
    };
    // once per work: the page gives the player a key
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [storeKey]);

  // the lock screen, the headset and the keyboard's media keys
  useEffect(() => {
    if (!started || !track || !("mediaSession" in navigator)) return;
    const ms = navigator.mediaSession;
    const set = (name: MediaSessionAction, fn: MediaSessionActionHandler | null) => {
      try {
        ms.setActionHandler(name, fn);
      } catch {}
    };
    try {
      ms.metadata = new MediaMetadata({ title: track.title, artist: byline || "", album: title, artwork: cover ? [{ src: cover }] : [] });
    } catch {}
    set("play", () => deck.current.start());
    set("pause", () => audio.current?.pause());
    set("seekbackward", (d) => deck.current.jump(-(d.seekOffset || 15)));
    set("seekforward", (d) => deck.current.jump(d.seekOffset || 30));
    set("seekto", (d) => d.seekTime != null && deck.current.seek(d.seekTime));
    set("previoustrack", () => deck.current.step(-1));
    set("nexttrack", nextOpen >= 0 ? () => deck.current.step(1) : null);
    return () => {
      for (const name of ["play", "pause", "seekbackward", "seekforward", "seekto", "previoustrack", "nexttrack"] as const) set(name, null);
    };
  }, [started, track, title, byline, cover, nextOpen]);

  const onMeta = () => {
    const a = audio.current;
    if (!a) return;
    const d = Number.isFinite(a.duration) && a.duration > 0 ? a.duration : 0;
    if (d) setLength(d);
    const s = live.current;
    if (s.begin > 0) {
      const at = d ? Math.min(s.begin, Math.max(0, d - 2)) : s.begin;
      s.begin = 0;
      if (Math.abs(a.currentTime - at) > 0.5) a.currentTime = at;
    }
  };
  const onTime = () => {
    const a = audio.current;
    if (!a || live.current.begin > 0) return;
    setTime(a.currentTime);
    remember(false);
    const clock = Date.now();
    if (started && clock - live.current.beat > 1000 && "mediaSession" in navigator && Number.isFinite(a.duration) && a.duration > 0) {
      live.current.beat = clock;
      try {
        navigator.mediaSession.setPositionState({ duration: a.duration, playbackRate: a.playbackRate, position: Math.min(a.currentTime, a.duration) });
      } catch {}
    }
  };
  /** a part that ends hands over to the next open one; the last one simply stops */
  const onEnded = () => {
    const s = live.current;
    const t = tracks[s.index];
    if (t) delete s.saved.at[t.id];
    if (nextOpen >= 0) return cue(nextOpen, 0, true);
    s.saved.last = undefined;
    try {
      localStorage.setItem(storeKey, JSON.stringify(s.saved));
    } catch {}
    setHeard({ ...s.saved.at });
    setPlaying(false);
  };
  const onError = () => {
    const id = tracks[live.current.index]?.id;
    setPlaying(false);
    setWaiting(false);
    if (id) probe(id).then((why) => live.current.index === index && setFault(why));
  };

  // the stroke: drag, click, or the arrow keys
  const at = (e: PointerEvent) => {
    const r = bar.current?.getBoundingClientRect();
    return r && r.width > 0 ? Math.min(1, Math.max(0, (e.clientX - r.left) / r.width)) * length : 0;
  };
  const onDown = (e: PointerEvent<HTMLDivElement>) => {
    if (!length || (e.pointerType === "mouse" && e.button !== 0)) return;
    e.currentTarget.setPointerCapture(e.pointerId);
    setScrub(at(e));
  };
  const onMove = (e: PointerEvent<HTMLDivElement>) => {
    if (e.currentTarget.hasPointerCapture(e.pointerId)) setScrub(at(e));
  };
  const onUp = (e: PointerEvent<HTMLDivElement>) => {
    if (!e.currentTarget.hasPointerCapture(e.pointerId)) return;
    e.currentTarget.releasePointerCapture(e.pointerId);
    seek(at(e));
    setScrub(null);
  };
  const onKey = (e: KeyboardEvent) => {
    const by = { ArrowRight: 5, ArrowUp: 5, ArrowLeft: -5, ArrowDown: -5, PageUp: 30, PageDown: -30 }[e.key];
    if (by) seek(shown + by);
    else if (e.key === "Home") seek(0);
    else if (e.key === "End") seek(length);
    else return;
    e.preventDefault();
  };

  const folio = `${num(lang, String(index + 1).padStart(2, "0"))} / ${num(lang, String(tracks.length).padStart(2, "0"))}`;
  const own = (t: Track) => (t.fa ? ({ lang: "fa", dir: "rtl" } as const) : {});
  const dead = !track || !!track.locked;
  const playKey = (
    <button type="button" className="player-play" onClick={toggle} disabled={dead} aria-label={playing ? labels.pause : labels.play} title={playing ? labels.pause : labels.play} data-wait={waiting && playing ? "" : undefined}>
      {playing ? <PauseIcon /> : <PlayIcon />}
    </button>
  );

  return (
    <div className="player" data-compact={compact ? "" : undefined} data-playing={playing ? "" : undefined}>
      <div className="player-ui">
        {compact ? null : (
          <div className="player-head">
            <span data-live={playing ? "" : undefined}>{playing ? labels.nowPlaying : title}</span>
            <span className="ltr">{folio}</span>
          </div>
        )}
        <p className="player-title" {...(track ? own(track) : {})}>
          {track?.title ?? title}
        </p>
        <div className="player-deck ltr">
          <div className="player-seekrow">
            <span className="player-time" aria-label={labels.elapsed}>
              {timecode(lang, shown)}
            </span>
            <div
              ref={bar}
              className="player-seek"
              role="slider"
              tabIndex={dead ? -1 : 0}
              aria-label={labels.seek}
              aria-valuemin={0}
              aria-valuemax={Math.round(length)}
              aria-valuenow={Math.round(shown)}
              aria-valuetext={`${timecode(lang, shown)} / ${timecode(lang, length)}`}
              aria-disabled={dead || undefined}
              data-drag={scrub != null ? "" : undefined}
              style={{ "--p": ratio } as CSSProperties}
              onPointerDown={onDown}
              onPointerMove={onMove}
              onPointerUp={onUp}
              onPointerCancel={() => setScrub(null)}
              onKeyDown={onKey}
            >
              <span className="player-stroke" />
              <span className="player-nib" />
            </div>
            <span className="player-time" aria-label={labels.remaining}>
              {length > 0 ? `−${timecode(lang, Math.max(0, length - shown))}` : ""}
            </span>
          </div>
          <div className="player-keys">
            {compact ? (
              playKey
            ) : (
              <>
                <button type="button" className="player-key" onClick={() => step(-1)} disabled={dead} aria-label={labels.prev} title={labels.prev}>
                  <Skip back />
                </button>
                <button type="button" className="player-key" onClick={() => jump(-15)} disabled={dead} aria-label={labels.back} title={labels.back}>
                  <Turn back n={num(lang, 15)} />
                </button>
                {playKey}
                <button type="button" className="player-key" onClick={() => jump(30)} disabled={dead} aria-label={labels.forward} title={labels.forward}>
                  <Turn n={num(lang, 30)} />
                </button>
                <button type="button" className="player-key" onClick={() => step(1)} disabled={dead || nextOpen < 0} aria-label={labels.next} title={labels.next}>
                  <Skip />
                </button>
              </>
            )}
          </div>
        </div>
        {compact ? (
          <button type="button" className="player-rate" onClick={() => speed(RATES[(RATES.indexOf(rate) + 1) % RATES.length])} disabled={dead} aria-label={`${labels.speed}: ${rateText(lang, rate)}`} title={labels.speed}>
            <span className="ltr">{rateText(lang, rate)}</span>
          </button>
        ) : (
          <div className="player-speed" role="group" aria-label={labels.speed}>
            <span aria-hidden="true">{labels.speed}</span>
            {RATES.map((r) => (
              <button key={r} type="button" onClick={() => speed(r)} aria-pressed={rate === r} disabled={dead}>
                <span className="ltr">{rateText(lang, r)}</span>
              </button>
            ))}
          </div>
        )}

        {offer && !playing && !fault && tracks[offer.index] ? (
          <button type="button" className="player-resume" onClick={() => cue(offer.index, offer.at, true)}>
            <span>{labels.resume}</span>
            <i>
              <span {...own(tracks[offer.index])}>{tracks[offer.index].title}</span> · <span className="ltr">{timecode(lang, offer.at)}</span>
            </i>
          </button>
        ) : null}
        {fault ? (
          <p className="form-error player-fault" role="alert">
            {fault === "auth" ? labels.ended : labels.unavailable}{" "}
            {fault === "auth" ? (
              <a href={`${loginHref}?next=${encodeURIComponent(window.location.pathname)}`} className="link">
                {labels.signIn}
              </a>
            ) : (
              <button type="button" className="link" onClick={() => cue(index, time, true)}>
                {labels.retry}
              </button>
            )}
          </p>
        ) : null}
        <p className="sr" role="status">
          {playing && track ? `${labels.nowPlaying}: ${track.title}` : ""}
        </p>

        {compact && tracks.length < 2 ? null : (
          <ol className="player-list" aria-label={labels.contents}>
            {tracks.map((t, i) => {
              const on = i === index && !t.locked;
              const p = on ? ratio : t.seconds > 0 ? Math.min(1, (heard[t.id] || 0) / t.seconds) : 0;
              const row = (
                <>
                  <span className="n">{on && playing ? <PlayIcon /> : num(lang, String(i + 1).padStart(2, "0"))}</span>
                  <span className="t" {...own(t)}>
                    {t.title}
                  </span>
                  {t.sample ? <span className="stamp">{labels.sample}</span> : null}
                  <i aria-hidden="true" />
                  {t.locked ? (
                    <span className="d">
                      <LockIcon />
                      <span className="sr">{labels.locked}</span>
                    </span>
                  ) : (
                    <span className="d ltr">{t.seconds > 0 ? timecode(lang, t.seconds) : ""}</span>
                  )}
                </>
              );
              return (
                <li key={t.id} data-on={on ? "" : undefined} data-locked={t.locked ? "" : undefined} style={{ "--p": p } as CSSProperties}>
                  {t.locked ? (
                    <div className="player-row">{row}</div>
                  ) : (
                    <button type="button" className="player-row" onClick={() => pick(i)} aria-current={on ? "true" : undefined}>
                      {row}
                    </button>
                  )}
                </li>
              );
            })}
          </ol>
        )}
      </div>

      <audio
        ref={audio}
        preload="metadata"
        onPlay={() => setPlaying(true)}
        onPause={() => {
          setPlaying(false);
          remember(true);
        }}
        onLoadedMetadata={onMeta}
        onDurationChange={onMeta}
        onTimeUpdate={onTime}
        onWaiting={() => setWaiting(true)}
        onPlaying={() => setWaiting(false)}
        onCanPlay={() => setWaiting(false)}
        onEnded={onEnded}
        onError={onError}
      />
      {/* only in the page as the server wrote it; member.css shows it while «js» is off, and it goes once the deck is live */}
      {fromServer ? (
        <ol className="player-plain">
          {tracks.map((t) => (
            <li key={t.id}>
              <span {...own(t)}>{t.title}</span>
              {t.locked ? <small>{labels.locked}</small> : <audio controls preload="none" src={`/api/part/${t.id}`} />}
            </li>
          ))}
        </ol>
      ) : null}
    </div>
  );
}
