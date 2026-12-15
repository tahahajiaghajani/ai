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
