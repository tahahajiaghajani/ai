import "server-only";
import { db, hasDb } from "@/lib/db";
import { sha256 } from "@/lib/crypto";

const memory = new Map<string, { start: number; count: number }>();

function inMemory(key: string, limit: number, windowSec: number): boolean {
  const now = Date.now();
  const e = memory.get(key);
  if (!e || now - e.start > windowSec * 1000) {
    if (memory.size > 5000) memory.clear();
    memory.set(key, { start: now, count: 1 });
    return true;
  }
  e.count += 1;
  return e.count <= limit;
}

/**
 * Fixed window: at most `limit` hits per `windowSec` for this scope and subject. Counted in the database (shared
 * by every server instance); in memory when there is none or it cannot be reached. The key is a hash — no
 * address is stored.
 */
export async function allow(scope: string, subject: string, limit: number, windowSec: number): Promise<boolean> {
  const key = sha256(`${scope}:${subject}`).slice(0, 40);
  if (!hasDb()) return inMemory(key, limit, windowSec);
  try {
    const d = await db();
    const rows = await d.query<{ count: number }>(
      `insert into sinanegar_rate (key, start, count) values ($1, now(), 1)
       on conflict (key) do update set
         count = case when sinanegar_rate.start < now() - ($2::int * interval '1 second') then 1 else sinanegar_rate.count + 1 end,
         start = case when sinanegar_rate.start < now() - ($2::int * interval '1 second') then now() else sinanegar_rate.start end
       returning count`,
      [key, windowSec],
    );
    return Number(rows[0]?.count ?? 1) <= limit;
  } catch {
    return inMemory(key, limit, windowSec);
  }
}

/** how many hits this scope and subject have in the window that is running now (nothing is counted by asking) */
export async function count(scope: string, subject: string, windowSec: number): Promise<number> {
  const key = sha256(`${scope}:${subject}`).slice(0, 40);
  const local = () => {
    const e = memory.get(key);
    return e && Date.now() - e.start <= windowSec * 1000 ? e.count : 0;
  };
  if (!hasDb()) return local();
  try {
    const d = await db();
    const rows = await d.query<{ count: number }>("select count from sinanegar_rate where key = $1 and start >= now() - ($2::int * interval '1 second')", [key, windowSec]);
    return Number(rows[0]?.count ?? 0);
  } catch {
    return local();
  }
}

/** the counter of this scope and subject starts again (a right password clears the account's wrong tries) */
export async function forget(scope: string, subject: string): Promise<void> {
  const key = sha256(`${scope}:${subject}`).slice(0, 40);
  memory.delete(key);
  if (!hasDb()) return;
  try {
    const d = await db();
    await d.query("delete from sinanegar_rate where key = $1", [key]);
  } catch {
    // a counter that stays only runs out with its window
  }
}
