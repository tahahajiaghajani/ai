import { PGlite } from "@electric-sql/pglite";
import { setDriver, type Db, type Driver } from "@/lib/db";
import { makeToken } from "@/lib/admin-auth";

type Q = { query: (text: string, params?: unknown[]) => Promise<{ rows: unknown[] }>; exec: (sql: string) => Promise<unknown> };

/** a new, empty PostgreSQL in memory, plugged in as the app's database (its tables are built on the first query) */
export async function freshDb(): Promise<PGlite> {
  const pg = new PGlite();
  const wrap = (q: Q): Db => ({
    query: async <T>(text: string, params?: unknown[]) => (await q.query(text, params)).rows as T[],
    exec: async (sql: string) => {
      await q.exec(sql);
    },
  });
  const driver: Driver = {
    ...wrap(pg as unknown as Q),
    tx: async (fn) => (await pg.transaction((t) => fn(wrap(t as unknown as Q)))) as never,
  };
  setDriver(driver);
  return pg;
}

export const jar = (): Map<string, string> => (globalThis as unknown as { __jar: Map<string, string> }).__jar;

/** the request now carries the manager's session */
export function asAdmin() {
  jar().set("sn_admin", makeToken());
}

export function asVisitor() {
  jar().clear();
}
