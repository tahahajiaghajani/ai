import { readFileSync } from "node:fs";
import path from "node:path";
import { beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { FakeDb, FakeJar } from "./stubs/fake-db";

/**
 * 20261215100000_celin_short_codes.sql: the unique index over every code's hash gives way to one over the codes not
 * revoked (and a plain one for the lookup), so a number retired a year ago can be issued again. Idempotent, records
 * itself, and Admin → Connections asks for it until it has.
 */

const h = vi.hoisted(() => ({ db: null as unknown, jar: null as unknown }));

vi.mock("next/headers", () => ({ cookies: async () => h.jar, headers: async () => new Headers({ "x-forwarded-for": "198.51.100.7" }) }));
vi.mock("next/cache", () => ({ unstable_cache: <T>(fn: T) => fn, revalidatePath: () => undefined, revalidateTag: () => undefined, refresh: () => undefined }));
vi.mock("next/server", () => ({ after: () => undefined }));
vi.mock("@/lib/db", async (importOriginal) => {
  const real = await importOriginal<typeof import("@/lib/db")>();
  return { ...real, db: () => h.db };
});

const NAME = "20261215100000_celin_short_codes";
const sql = readFileSync(path.resolve(__dirname, `../supabase/migrations/${NAME}.sql`), "utf8");
/** the statements in order, without comment lines */
const code = sql
  .split("\n")
  .filter((l) => !/^\s*--/.test(l))
  .join("\n")
  .trim();

describe("the short-codes SQL file", () => {
  it("starts with a guard that only reads, so nothing applies without the tables it changes", () => {
    expect(code.startsWith("do $$\nbegin\n")).toBe(true);
    const guard = code.slice(0, code.indexOf("end $$;") + "end $$;".length);
    expect(guard).toContain("to_regclass('public.celin_pro_codes') is null");
    expect(guard).toContain("to_regclass('public.celin_migrations') is null");
    expect(guard).not.toMatch(/\b(insert|update|delete|alter|create|drop)\b/i);
  });

  it("makes a number in use unique, keeps the lookup indexed, then drops the old index over every hash", () => {
    const live = "create unique index if not exists celin_pro_codes_live_hash_key on public.celin_pro_codes (code_hash) where revoked_at is null;";
    const lookup = "create index if not exists celin_pro_codes_hash_idx on public.celin_pro_codes (code_hash);";
    const drop = "drop index if exists public.celin_pro_codes_hash_key;";
    for (const s of [live, lookup, drop]) expect(code).toContain(s);
    expect(code.indexOf(drop)).toBeGreaterThan(code.indexOf(live));
    expect(code.indexOf(drop)).toBeGreaterThan(code.indexOf(lookup));
  });

  it("is idempotent: every create and drop may run again", () => {
    const creates = code.match(/\bcreate\b[^;]*/gi) ?? [];
    expect(creates.length).toBeGreaterThan(0);
    for (const c of creates) expect(c).toMatch(/create (unique )?index if not exists|create or replace/i);
    for (const d of code.match(/\bdrop\b[^;]*/gi) ?? []) expect(d).toMatch(/drop \w+ if exists/i);
    expect(code).not.toMatch(/\b(update|delete from|truncate)\b/i);
  });

  it("records itself and ends by reloading the API's schema", () => {
    const record = `insert into public.celin_migrations (name) values ('${NAME}') on conflict (name) do nothing;`;
    expect(code).toContain(record);
    expect(code.indexOf(record)).toBeGreaterThan(code.indexOf("drop index if exists public.celin_pro_codes_hash_key;"));
    expect(code.endsWith("notify pgrst, 'reload schema';")).toBe(true);
  });
});

describe("Admin → Connections asks for the short-codes file", async () => {
  const { pendingMigrations, migrationFiles } = await import("@/lib/admin-data");
  let fake: FakeDb;

  beforeAll(() => {
    process.env.APP_SECRET = "test-secret-test-secret-test-secret";
  });

  beforeEach(async () => {
    fake = new FakeDb();
    fake.rpcs.celin_admin_counts = () => ({ data: {}, error: null });
    fake.rpcs.celin_schema_version = () => ({ data: 20261024, error: null });
    h.db = fake;
    const jar = new FakeJar();
    h.jar = jar;
    const admin = { id: crypto.randomUUID(), phone: "09121119999", email: "", name: "Owner", business: "", city: "", address: "", postal_code: "", role: "admin", disabled: false, session_version: 0, password_hash: "scrypt$owner", created_at: new Date().toISOString() };
    fake.table("celin_users").push(admin);
    const { sessionValue } = await import("@/lib/auth");
    jar.set("celin_session", sessionValue(admin.id, 0, Date.now(), "pw"));
  });

  it("lists it, with what it brings, until it has recorded itself", async () => {
    const files = migrationFiles().map((f) => f.name);
    expect(files.at(-1)).toBe(`${NAME}.sql`);
    for (const f of files) if (f >= "20261024120000" && f !== `${NAME}.sql`) fake.table("celin_migrations").push({ name: f.replace(/\.sql$/, "") });
    expect(await pendingMigrations()).toEqual([{ file: `${NAME}.sql`, why: "کدهای ۴ رقمی: شماره‌ی کدی که یک سال از باطل شدنش گذشته، دوباره صادر شدنی می‌شود" }]);
    fake.table("celin_migrations").push({ name: NAME });
    expect(await pendingMigrations()).toEqual([]);
  });
});
