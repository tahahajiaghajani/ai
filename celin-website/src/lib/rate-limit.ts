import "server-only";
import { db } from "@/lib/db";

const memory = new Map<string, { start: number; count: number }>();

/** Fixed-window limiter. Returns true when the call is allowed. Uses the database when available. */
export async function allow(key: string, windowSeconds: number, max: number): Promise<boolean> {
  const c = db();
  if (c) {
    const { data, error } = await c.rpc("celin_hit_rate_limit", { p_key: key, p_window: windowSeconds, p_max: max });
    if (!error) return data !== false;
  }
  const now = Date.now();
  const cur = memory.get(key);
  if (!cur || now - cur.start > windowSeconds * 1000) {
    memory.set(key, { start: now, count: 1 });
    if (memory.size > 5000) memory.clear();
    return true;
  }
  cur.count++;
  return cur.count <= max;
}

/** Whether `key` has already reached `max` hits in its current window — without counting this call. */
export async function limited(key: string, windowSeconds: number, max: number): Promise<boolean> {
  return (await limitedUntil(key, windowSeconds, max)) !== null;
}

/** When `key`'s current window ends (ms), if it has already reached `max` hits in it — without counting this call; null otherwise. */
export async function limitedUntil(key: string, windowSeconds: number, max: number): Promise<number | null> {
  const c = db();
  if (c) {
    const { data, error } = await c.from("celin_rate_limits").select("window_start, count").eq("key", key).maybeSingle();
    if (!error) {
      const r = data as { window_start: string; count: number } | null;
      const end = r ? Date.parse(r.window_start) + windowSeconds * 1000 : 0;
      return r && end > Date.now() && r.count >= max ? end : null;
    }
  }
  const cur = memory.get(key);
  const end = cur ? cur.start + windowSeconds * 1000 : 0;
  return cur && end >= Date.now() && cur.count >= max ? end : null;
}

/**
 * A hit counted with takeSlot() that may be given back (release): when it was taken (this server's clock, just
 * before the hit) and whether a window of the key was running then.
 */
export interface Slot {
  key: string;
  window: number;
  at: number;
  running: boolean;
}

/** The start (ms) of the key's stored window, null when there is none; undefined when it cannot be read. */
async function storedStart(key: string): Promise<number | null | undefined> {
  const c = db();
  if (c) {
    const { data, error } = await c.from("celin_rate_limits").select("window_start").eq("key", key).maybeSingle();
    if (!error) return data ? Date.parse((data as { window_start: string }).window_start) : null;
    if (!memory.has(key)) return undefined;
  }
  return memory.get(key)?.start ?? null;
}

/** allow(), keeping what release() needs to give the hit back to the window it went into — never to a later one. */
export async function takeSlot(key: string, windowSeconds: number, max: number): Promise<{ allowed: boolean; slot: Slot }> {
  const start = await storedStart(key);
  const at = Date.now();
  const allowed = await allow(key, windowSeconds, max);
  // unknown counts as running: then only a window that started before the hit is its own
  const running = start === undefined || (start !== null && start + windowSeconds * 1000 > at);
  return { allowed, slot: { key, window: windowSeconds, at, running } };
}

/** How long a window must still run for the one-step give-back (it cannot move on between the read and the call). */
const ONE_STEP_MARGIN_MS = 5000;

/**
 * Gives back a slot taken with takeSlot() before an attempt that turned out not to count (a code that worked, or the
 * first group of an older code) — only to the window it went into: the key's window then is the one that was running
 * when the slot was taken (it started no later), or, when none was, the one the hit itself opened (it starts less than
 * a window after). A window that started after a running one ended holds other attempts only, and keeps its count. The
 * stored window is read first; then one step with celin_release_rate_limit (20261215100000_celin_short_codes.sql), so
 * slots given back side by side are never lost, while the window has more than ONE_STEP_MARGIN_MS to run; otherwise
 * (and before that file) written only over the window and count just read (a hit counted meanwhile is never lost) and
 * tried again after a clash. The window's start comes from the database's clock and `at` from this server's: they
 * agree to within milliseconds. Best effort: a hit that cannot be given back stays counted.
 */
export async function release(slot: Slot): Promise<void> {
  const { key, at, running } = slot;
  const ms = slot.window * 1000;
  const own = (start: number) => start <= at || (!running && start < at + ms);
  const c = db();
  if (c) {
    let oneStep = true;
    for (let attempt = 0; attempt < 40; attempt++) {
      const { data, error } = await c.from("celin_rate_limits").select("window_start, count").eq("key", key).maybeSingle();
      if (error) break;
      const r = data as { window_start: string; count: number } | null;
      if (!r || r.count <= 0) return;
      const start = Date.parse(r.window_start);
      // its window is over, or the key is in a later window than the slot's: nothing to give back
      if (start + ms <= Date.now() || !own(start)) return;
      if (oneStep && start + ms - Date.now() > ONE_STEP_MARGIN_MS) {
        const { error: rpcError } = await c.rpc("celin_release_rate_limit", { p_key: key, p_window: slot.window });
        if (!rpcError) return;
        oneStep = false;
      }
      const { data: done, error: e } = await c.from("celin_rate_limits").update({ count: r.count - 1 }).eq("key", key).eq("window_start", r.window_start).eq("count", r.count).select("key");
      if (e) break;
      if ((done as unknown[] | null)?.length) return;
      // another request wrote it first: a moment later, read it again
      await new Promise((ok) => setTimeout(ok, Math.random() * 10));
    }
    if (!memory.has(key)) return;
  }
  const cur = memory.get(key);
  if (cur && cur.count > 0 && Date.now() - cur.start <= ms && own(cur.start)) cur.count--;
}
