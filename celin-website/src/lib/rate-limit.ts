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
 * A hit counted with takeSlot() that may be given back (release): the start of the key's window it went into, as the
 * database wrote it (ms), or null when that is not certain (then it is never given back).
 */
export interface Slot {
  key: string;
  window: number;
  start: number | null;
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

/**
 * The least gap between the end of the window read before a hit and the start of the one read after it for which the
 * hit is known to have opened (or gone into) the later one (takeSlot) — never less than the time the hit and the read
 * after it took.
 */
const SEAM_MS = 5000;

/**
 * allow(), noting the window the hit went into, so release() gives it back to that window only — never to a later one.
 * The key's window is read before the hit and after it, and the windows' starts are the database's own times (this
 * server's clock may be off): the same start before and after — the hit went into that window; none before — the hit's
 * own (or one opened a moment before it, which it went into too); another start after — the hit's own, unless it starts
 * so soon after the end of the one before that the hit may have gone into that one in its last moments and the next
 * been opened before the read: then it is not certain, and nothing is given back. "So soon" is measured, not assumed:
 * the hit and the read after it both ran between sending the hit and the read's answer, so a window that went into
 * the database after the hit starts at most that long (this server's monotonic clock, `took`) after the end of the
 * window the hit found; a gap wider than both `took` and SEAM_MS proves the hit is the later window's. The one thing
 * assumed is that the database's clock and this server's monotonic clock run at the same rate over those seconds (the
 * database's clock is not set back or forward meanwhile).
 */
export async function takeSlot(key: string, windowSeconds: number, max: number): Promise<{ allowed: boolean; slot: Slot }> {
  const before = await storedStart(key);
  const sent = performance.now();
  const allowed = await allow(key, windowSeconds, max);
  const after = allowed ? await storedStart(key) : undefined;
  const took = performance.now() - sent;
  const ms = windowSeconds * 1000;
  let start: number | null = null;
  if (typeof after === "number" && before !== undefined) {
    if (before === null || after === before || after - (before + ms) > Math.max(SEAM_MS, took)) start = after;
  }
  return { allowed, slot: { key, window: windowSeconds, start } };
}

/** How long a window must still run for the one-step give-back (it cannot move on between the read and the call). */
const ONE_STEP_MARGIN_MS = 5000;

/**
 * Gives back a slot taken with takeSlot() before an attempt that turned out not to count (a code that worked, or the
 * first group of an older code) — only while the key's window is still the one the hit went into (the same start, as
 * the database wrote it; a later window holds other attempts only and keeps its count). The stored window is read
 * first; then one step with celin_release_rate_limit (20261215100000_celin_short_codes.sql), so slots given back side
 * by side are never lost, while the window has more than ONE_STEP_MARGIN_MS to run; otherwise (and before that file)
 * written only over the window and count just read (a hit counted meanwhile is never lost) and tried again after a
 * clash. Best effort: a hit that cannot be given back stays counted.
 */
export async function release(slot: Slot): Promise<void> {
  const { key, start: own } = slot;
  if (own === null) return;
  const ms = slot.window * 1000;
  const c = db();
  if (c) {
    let oneStep = true;
    for (let attempt = 0; attempt < 40; attempt++) {
      const { data, error } = await c.from("celin_rate_limits").select("window_start, count").eq("key", key).maybeSingle();
      if (error) break;
      const r = data as { window_start: string; count: number } | null;
      if (!r || r.count <= 0) return;
      const start = Date.parse(r.window_start);
      // the key is in a later window than the slot's, or the slot's is over: nothing to give back
      if (start !== own || start + ms <= Date.now()) return;
      // the margin is far wider than any gap between this server's clock and the database's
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
  if (cur && cur.count > 0 && cur.start === own && Date.now() - cur.start <= ms) cur.count--;
}
