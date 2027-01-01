// The queue of the web edition (docs/spec/WEB.md). Its server works only while a request is there: a timer asks for a pass
// over the queue once a minute, and the page of a person whose request queued work (or changed something a rule reads) asks
// for one at once (the server marks the answer of such a request with X-Raval-Work), so an import, a document's indexing or
// a process's next step starts right away. On a server of one's own this does nothing.
import { isWeb } from "./edition";

export const WORK_HEADER = "X-Raval-Work";

/** The server's answer to a pass: jobs it ran, whether due work is left, seconds until asking again is worth it. Its regular
 *  rounds, some of which come every few seconds, count in none of them: the timer does those, or a page would never stop. */
interface Passed {
  ran: number;
  more: boolean;
  wait: number | null;
}

/** Seconds to wait after that many passes in a row that ran nothing (work another process has in hand, a paused lane);
 *  after the last of them the page stops asking: the timer, or the next news (live.ts), takes it up. */
const IDLE = [0, 2, 5, 10, 20, 30];

let busy = false;
let asked = false;
let underway = false;
let wake: (() => void) | null = null;
const listeners = new Set<() => void>();

/** A pass this tab asked for is running: pages change soon, so the news is read more often (live.ts). */
export const passing = (): boolean => underway;

/** Hears when a pass begins and when it ends. */
export function onPass(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

function tell(now: boolean) {
  underway = now;
  listeners.forEach((l) => l());
}

/** Asks for a pass over the queue: now, or as soon as the one under way has ended. */
export function tick(): void {
  if (!isWeb()) return;
  asked = true;
  wake?.();
  if (!busy) void passes();
}

/** An answer of the API: one marked with WORK_HEADER queued work that is due. */
export function noticeWork(header: string | null | undefined): void {
  if (header) tick();
}

async function passes() {
  busy = true;
  let idle = 0;
  try {
    while (asked) {
      asked = false;
      tell(true);
      const passed = await pass().finally(() => tell(false));
      if (!passed) {
        asked = false;
        return;
      }
      if (asked) {
        idle = 0;
        continue;
      }
      idle = passed.ran > 0 ? 0 : idle + 1;
      if ((!passed.more && passed.wait == null) || idle >= IDLE.length) return;
      await pause(Math.max(passed.wait ?? 0, IDLE[idle]) * 1000);
      asked = true;
    }
  } finally {
    busy = false;
  }
}

/** Waits, or until someone asks for a pass meanwhile. */
function pause(ms: number): Promise<void> {
  return new Promise((done) => {
    const timer = setTimeout(end, ms);
    function end() {
      clearTimeout(timer);
      wake = null;
      done();
    }
    wake = end;
  });
}

/** One pass; null when the server did not take it (signed out, starting, out of reach): nothing is lost, the work waits
 *  in the database. */
async function pass(): Promise<Passed | null> {
  try {
    const res = await fetch("/api/work/tick", {
      method: "POST", credentials: "same-origin", headers: { Accept: "application/json", "X-Raval-Request": "1" },
    });
    return res.ok ? await res.json() : null;
  } catch {
    return null;
  }
}
