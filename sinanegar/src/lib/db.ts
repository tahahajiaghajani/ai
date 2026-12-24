import "server-only";
import { Pool, type PoolClient } from "pg";
import { env } from "@/lib/env";
import { MIGRATIONS } from "@/lib/migrations.generated";
import { seedOnce } from "@/lib/seed";

/**
 * The whole data layer talks plain SQL to one PostgreSQL through `DATABASE_URL` — Supabase today (its
 * «Transaction pooler» string), any other Postgres tomorrow, with no change in the code. Nothing here is
 * Supabase-specific: no REST client, no service key, no prepared statements (a transaction pooler has none).
 * The app builds and upgrades its own tables on the first query of a process (`migrate`).
 */
export type Row = Record<string, unknown>;

export interface Db {
  query<T = Row>(text: string, params?: unknown[]): Promise<T[]>;
  /** several statements at once, no parameters (migrations) */
  exec(sql: string): Promise<void>;
}

export interface Driver extends Db {
  tx<T>(fn: (db: Db) => Promise<T>): Promise<T>;
}

type Shared = { driver: Driver | null; ready: Promise<void> | null; url: string };
const g = globalThis as unknown as { __sinanegarDb?: Shared };
const shared: Shared = (g.__sinanegarDb ??= { driver: null, ready: null, url: "" });

/** tests (and nothing else) plug an in-memory Postgres in here */
export function setDriver(d: Driver | null) {
  shared.driver = d;
  shared.ready = null;
  shared.url = d ? "custom" : "";
}

export function hasDb(): boolean {
  return shared.url === "custom" || !!env.databaseUrl;
}

function sslOption(u: URL) {
  const local = /^(localhost|127\.0\.0\.1|\[?::1\]?)$/.test(u.hostname) || u.hostname.endsWith(".internal");
  const fromUrl = (u.searchParams.get("sslmode") || "").toLowerCase();
  const mode =
    env.databaseSsl ||
    (fromUrl === "disable" ? "off" : fromUrl.startsWith("verify") ? "verify" : fromUrl ? "require" : local ? "off" : "require");
  if (mode === "off") return false;
  // «require» encrypts without checking the certificate (the pooler's CA is not in Node's trust store);
  // «verify» checks it against DATABASE_CA or the system roots
  if (mode === "verify") return { rejectUnauthorized: true, ca: env.databaseCa || undefined };
  return { rejectUnauthorized: false };
}

function pgDriver(url: string): Driver {
  const u = new URL(url);
  const pool = new Pool({
    host: u.hostname,
    port: Number(u.port || 5432),
    user: decodeURIComponent(u.username),
    password: decodeURIComponent(u.password),
    database: decodeURIComponent(u.pathname.replace(/^\//, "")) || "postgres",
    ssl: sslOption(u),
    max: Math.max(1, Number(process.env.DATABASE_POOL_MAX || 4)),
    idleTimeoutMillis: 20_000,
    connectionTimeoutMillis: 10_000,
    allowExitOnIdle: true,
  });
  // an idle connection dropped by the pooler must not take the process down
  pool.on("error", () => {});
  const wrap = (c: Pool | PoolClient): Db => ({
    query: async <T = Row>(text: string, params?: unknown[]) => (await c.query(text, params)).rows as T[],
    exec: async (sql: string) => {
      await c.query(sql);
    },
  });
  return {
    ...wrap(pool),
    async tx(fn) {
      const c = await pool.connect();
      try {
        await c.query("begin");
        const out = await fn(wrap(c));
        await c.query("commit");
        return out;
      } catch (e) {
        try {
          await c.query("rollback");
        } catch {}
        throw e;
      } finally {
        c.release();
      }
    },
  };
}

function raw(): Driver {
  if (shared.url === "custom" && shared.driver) return shared.driver;
  const url = env.databaseUrl;
  if (!url) throw new Error("no_database");
  if (!shared.driver || shared.url !== url) {
    shared.driver = pgDriver(url);
    shared.url = url;
    shared.ready = null;
  }
  return shared.driver;
}

const LOCK = 734100174;

/** Applies the SQL files that this database has not seen yet (each exactly once, serialised by an advisory lock). */
export async function migrate(d: Driver): Promise<string[]> {
  await d.exec("create table if not exists sinanegar_migrations (id text primary key, applied_at timestamptz not null default now())");
  const seen = async (q: Db) => new Set((await q.query<{ id: string }>("select id from sinanegar_migrations")).map((r) => r.id));
  const done = await seen(d);
  if (MIGRATIONS.every((m) => done.has(m.id))) return [];
  const applied: string[] = [];
  await d.tx(async (t) => {
    await t.query("select pg_advisory_xact_lock($1)", [LOCK]);
    const again = await seen(t);
    for (const m of MIGRATIONS) {
      if (again.has(m.id)) continue;
      await t.exec(m.sql);
      await t.query("insert into sinanegar_migrations (id) values ($1) on conflict do nothing", [m.id]);
      applied.push(m.id);
    }
    if (applied.includes(MIGRATIONS[0].id)) await seedOnce(t);
  });
  return applied;
}

/** The database, with its tables in place. Throws `no_database` when none is configured. */
export async function db(): Promise<Driver> {
  const d = raw();
  shared.ready ??= migrate(d).then(
    () => undefined,
    (e) => {
      shared.ready = null;
      throw e;
    },
  );
  await shared.ready;
  return d;
}

export async function pendingMigrations(): Promise<string[]> {
  const d = raw();
  try {
    const rows = await d.query<{ id: string }>("select id from sinanegar_migrations");
    const done = new Set(rows.map((r) => r.id));
    return MIGRATIONS.filter((m) => !done.has(m.id)).map((m) => m.id);
  } catch {
    return MIGRATIONS.map((m) => m.id);
  }
}

/** ISO text of a timestamp column (pg gives a Date, other drivers may give text) */
export function iso(v: unknown): string {
  if (v instanceof Date) return v.toISOString();
  return v == null ? "" : String(v);
}

/** `YYYY-MM-DD` of a date column */
export function day(v: unknown): string {
  if (v == null || v === "") return "";
  if (v instanceof Date) {
    const p = (n: number) => String(n).padStart(2, "0");
    return `${v.getFullYear()}-${p(v.getMonth() + 1)}-${p(v.getDate())}`;
  }
  return String(v).slice(0, 10);
}
