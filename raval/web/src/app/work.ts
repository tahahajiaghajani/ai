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
 *  after the last of them the page stops asking: the timer, or the next news (news.ts), takes it up. */
const IDLE = [0, 2, 5, 10, 20, 30];
/** A pass may last minutes: it answers when the last of its runs has ended. Work queued meanwhile does not wait for that:
 *  when the pass has not ended a moment later, another is asked for beside it. The server hears it in the one under way, or
 *  makes a second one. Most passes end sooner, and the next then begins with their end. */
const BESIDE = 1000;
/** Passes of this tab at once, at most (a browser keeps few connections to an old proxy). */
const MOST = 3;

/** passes asked for that have not answered yet */
let open = 0;
/** this tab queued something since the last of them was sent */
let asked = false;
/** passes in a row that ran nothing */
let idle = 0;
/** the next pass, when one is planned, and when */
let next: ReturnType<typeof setTimeout> | undefined;
let nextAt = 0;
type Listener = (ran: number | null) => void;
const listeners = new Set<Listener>();

/** A pass this tab asked for is running: pages change soon, so the news is read more often (news.ts). */
export const passing = (): boolean => open > 0;

/** Hears when a pass begins (null) and, when it ends, how many jobs it ran. */
export function onPass(listener: Listener): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

function tell(ran: number | null) {
  listeners.forEach((l) => l(ran));
}

/** Asks for a pass over the queue: now, or beside the one under way (BESIDE). */
export function tick(): void {
  if (!isWeb()) return;
  if (open === 0) return send();
  asked = true;
  plan(BESIDE);
}

/** The news says that work waits. Unlike work this tab has just queued it may have to wait on (for a lane whose places are
 *  all taken), so it never cuts short the pauses between the passes of a tab that is already asking. */
export function tickForWaiting(): void {
  if (!isWeb() || next !== undefined) return;
  if (open === 0) send();
  else plan(BESIDE);
}

/** An answer of the API: one marked with WORK_HEADER queued work that is due. */
export function noticeWork(header: string | null | undefined): void {
  if (header) tick();
}

function send() {
  unplan();
  if (open >= MOST) {
    // the end of any of them sends it
    asked = true;
    return;
  }
  asked = false;
  open++;
  tell(null);
  void pass().then(ended);
}

function ended(passed: Passed | null) {
  open--;
  tell(passed?.ran ?? 0);
  if (passed && asked) {
    idle = 0;
    return send();
  }
  if (passed) idle = passed.ran > 0 ? 0 : idle + 1;
  // nothing is left, nobody ran anything for a while, or the server took no pass: the round is over
  if (!passed || (!passed.more && passed.wait == null) || idle >= IDLE.length) {
    unplan();
    asked = false;
    idle = 0;
    return;
  }
  plan(Math.max(passed.wait ?? 0, IDLE[idle]) * 1000);
}

/** The next pass in so long, unless one comes sooner. */
function plan(ms: number) {
  const at = Date.now() + ms;
  if (next !== undefined && nextAt <= at) return;
  clearTimeout(next);
  nextAt = at;
  next = setTimeout(send, ms);
}

function unplan() {
  clearTimeout(next);
  next = undefined;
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
