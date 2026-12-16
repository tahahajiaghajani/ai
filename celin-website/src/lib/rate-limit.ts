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
 * Gives back one hit of `key` in its current window — for a slot taken with allow() before an attempt that turned out
 * not to count (a code that worked, or the first group of an older code). In one step with
 * celin_release_rate_limit (20261215100000_celin_short_codes.sql), so slots given back side by side are never lost;
 * before that file, written only over the count just read (a hit counted meanwhile is never lost) and tried again
 * after a clash. Best effort: a hit that cannot be given back stays counted.
 */
export async function release(key: string, windowSeconds: number): Promise<void> {
  const c = db();
  if (c) {
    const { error: rpcError } = await c.rpc("celin_release_rate_limit", { p_key: key, p_window: windowSeconds });
    if (!rpcError) return;
    for (let attempt = 0; attempt < 40; attempt++) {
      const { data, error } = await c.from("celin_rate_limits").select("window_start, count").eq("key", key).maybeSingle();
      if (error) break;
      const r = data as { window_start: string; count: number } | null;
      if (!r || r.count <= 0 || Date.parse(r.window_start) + windowSeconds * 1000 <= Date.now()) return;
      const { data: done, error: e } = await c.from("celin_rate_limits").update({ count: r.count - 1 }).eq("key", key).eq("window_start", r.window_start).eq("count", r.count).select("key");
      if (e) break;
      if ((done as unknown[] | null)?.length) return;
      // another request wrote it first: a moment later, read it again
      await new Promise((ok) => setTimeout(ok, Math.random() * 10));
    }
    if (!memory.has(key)) return;
  }
  const cur = memory.get(key);
  if (cur && cur.count > 0 && Date.now() - cur.start <= windowSeconds * 1000) cur.count--;
}
