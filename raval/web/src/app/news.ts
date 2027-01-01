// Live news in the web edition (docs/spec/WEB.md; server: LiveFeed). A connection held open would keep the server running,
// and paid for, all day, so a page asks for what happened since it last asked: every 20 seconds while someone is at it,
// every 45 once nobody has touched it for five minutes, often while work it asked for is running, never while its tab is
// out of sight — and at once when the tab comes back.
import { api, ApiError } from "./api";
import { onPass, passing, tickForWaiting } from "./work";

interface News {
  /** where to go on from */
  last: number;
  /** more happened than was sent: as if everything had changed */
  missed: boolean;
  events: { id: number; type: string; data: any }[];
  /** work has waited a while: nobody asked for a pass over the queue (or, for its regular rounds, no timer does) */
  work: boolean;
}

type Handlers = Map<string, Set<(data: any) => void>>;

const ACTIVE = 20_000;
const IDLE = 45_000;
const IDLE_AFTER = 5 * 60_000;
/** While a pass over the queue runs: after two seconds, four, then every five. */
const WORKING = [2000, 2000, 5000];
/** The server keeps news for 15 minutes: a tab away for longer takes it that everything changed. */
const KEPT = 14 * 60_000;
/** After asking failed: the longer it goes on, the more seldom. */
const FAILED = [20_000, 40_000, 60_000];

let handlers: Handlers = new Map();
let started = false;
let last: number | null = null;
/** ids of the last answers: those of the last seconds are sent again (a row may become visible after a later one) */
let had = new Set<number>();
let asking = false;
let timer: ReturnType<typeof setTimeout> | undefined;
let heardAt = 0;
/** when the last answer came, or the last failure to get one */
let askedAt = 0;
let touchedAt = Date.now();
let failures = 0;
let lookedWhileWorking = 0;
/** signed out, or not let in from here: quiet until the tab comes back or a page subscribes */
let refused = false;

/** Starts asking for these handlers' news; called with every subscription (live.ts). */
export function listenToNews(h: Handlers): void {
  handlers = h;
  if (!started) {
    started = true;
    document.addEventListener("visibilitychange", () => {
      if (document.hidden) return;
      touchedAt = Date.now();
      refused = false;
      soon(0);
    });
    window.addEventListener("online", () => soon(0));
    for (const e of ["pointerdown", "keydown", "wheel"]) window.addEventListener(e, touched, { passive: true, capture: true });
    onPass((ran) => {
      lookedWhileWorking = 0;
      // a pass began: look again soon; it ended: what it did is there now (and if it did nothing, nothing is)
      soon(ran === null ? WORKING[0] : ran > 0 ? 0 : rest());
    });
  }
  if (timer === undefined && !asking) {
    refused = false;
    soon(0);
  }
}

function touched() {
  const away = Date.now() - touchedAt > IDLE_AFTER;
  touchedAt = Date.now();
  // back at a page nobody was at: it need not wait for the slow round to end
  if (away) soon(0);
}

/** How long until the next question, or null: not now (the tab is out of sight, nobody listens, the server said no). */
function rest(): number | null {
  if (document.hidden || refused || ![...handlers.values()].some((s) => s.size > 0)) return null;
  const every = failures > 0 ? FAILED[Math.min(failures, FAILED.length) - 1]
    : passing() ? WORKING[Math.min(lookedWhileWorking++, WORKING.length - 1)]
    : Date.now() - touchedAt > IDLE_AFTER ? IDLE : ACTIVE;
  return Math.max(0, askedAt + every - Date.now());
}

function soon(ms: number | null) {
  clearTimeout(timer);
  timer = undefined;
  if (ms === null || asking) return;
  timer = setTimeout(() => void ask(), ms);
}

async function ask() {
  timer = undefined;
  if (document.hidden) return;
  asking = true;
  try {
    const away = last !== null && Date.now() - heardAt > KEPT;
    const news = await api.get<News>("/live", away || last === null ? undefined : { after: last });
    heardAt = Date.now();
    failures = 0;
    last = news.last;
    if (away || news.missed) everythingChanged();
    else tell(news.events.filter((e) => !had.has(e.id)));
    had = new Set(news.events.map((e) => e.id));
    if (news.work) tickForWaiting();
  } catch (e) {
    if (e instanceof ApiError && (e.status === 401 || e.status === 403)) refused = true;
    else failures++;
  } finally {
    asking = false;
    askedAt = Date.now();
    soon(rest());
  }
}

/** Each event to those who listen to its kind. A handler that takes no argument does not read what happened, it reads its
 *  page again: once for all that came together (a folder of documents indexed is an event for each of them). */
function tell(events: News["events"]) {
  const called = new Set<(data: any) => void>();
  for (const e of events)
    handlers.get(e.type)?.forEach((h) => {
      if (h.length === 0 && called.has(h)) return;
      called.add(h);
      h(e.data);
    });
}

/** What was missed cannot be named: every page that listens reads its own again (`all`: the kartable's word for it). */
function everythingChanged() {
  for (const set of handlers.values()) set.forEach((h) => h({ all: true }));
}
