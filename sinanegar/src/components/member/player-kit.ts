import { COPY } from "@/content/copy";
import { fellBack, tr, type Lang } from "@/lib/i18n";
import type { PartInfo } from "@/lib/types";

/**
 * What a page hands to <Player /> (components/member/player.tsx). Kept apart from the player itself so that a
 * server component can build both: the player is a client component and takes only plain values.
 */

/** one part to hear. A locked part is listed with a lock and never played. */
export type Track = {
  id: string;
  title: string;
  /** its length as the panel knows it (0 = unknown until the file itself says) */
  seconds: number;
  locked?: boolean;
  /** shown with the «نمونه» stamp */
  sample?: boolean;
  /** the title stayed Persian on an English page */
  fa?: boolean;
};

export type PlayerLabels = {
  play: string;
  pause: string;
  prev: string;
  next: string;
  back: string;
  forward: string;
  speed: string;
  seek: string;
  elapsed: string;
  remaining: string;
  contents: string;
  nowPlaying: string;
  resume: string;
  sample: string;
  locked: string;
  /** the session ended (the file answered 401 or 403) */
  ended: string;
  signIn: string;
  /** any other failure */
  unavailable: string;
  retry: string;
};

export function playerLabels(lang: Lang): PlayerLabels {
  const c = COPY[lang];
  const t = c.library;
  return {
    play: t.play,
    pause: t.pause,
    prev: t.prev,
    next: t.next,
    back: t.back,
    forward: t.forward,
    speed: t.speed,
    seek: t.seek,
    elapsed: t.elapsed,
    remaining: t.remaining,
    contents: t.contents,
    nowPlaying: t.nowPlaying,
    resume: t.resume,
    sample: c.common.sample,
    locked: t.closed,
    ended: t.sessionEnded,
    signIn: c.account.submitLogin,
    unavailable: t.unavailable,
    retry: c.error.retry,
  };
}

/**
 * The audio parts of a work as tracks. `open` says the whole work is open for whoever is looking (their library);
 * otherwise only the samples play and the rest are listed locked (the shop's page).
 */
export function toTracks(lang: Lang, parts: PartInfo[], open: boolean): Track[] {
  return parts
    .filter((p) => p.kind === "audio")
    .map((p) => ({ id: p.id, title: tr(lang, p.title), seconds: p.seconds, locked: !open && !p.sample, sample: p.sample, fa: fellBack(lang, p.title) }));
}
