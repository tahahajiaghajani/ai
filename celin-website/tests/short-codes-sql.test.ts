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
/** the statements outside function bodies ($$ … $$) */
const outside = code.replace(/as \$\$[^]*?\$\$;/g, "as $$ … $$;");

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
    const creates = outside.match(/\bcreate\b[^;]*/gi) ?? [];
    expect(creates.length).toBeGreaterThan(0);
    for (const c of creates) {
      const trigger = /^create trigger (\w+)\s.*?\son (public\.\w+)/is.exec(c);
      // a trigger is dropped first (create or replace trigger is newer than some databases)
      if (trigger) expect(outside.indexOf(`drop trigger if exists ${trigger[1]} on ${trigger[2]};`)).toBeGreaterThan(-1);
      else expect(c).toMatch(/create (unique )?index if not exists|create or replace function/i);
    }
    for (const d of outside.match(/\bdrop\b[^;]*/gi) ?? []) expect(d).toMatch(/drop \w+ if exists/i);
    // nothing outside a function body changes rows
    expect(outside).not.toMatch(/\b(update|delete from|truncate)\b/i);
  });

  it("keeps a deleted code's tombstone in the database itself, in the delete's own transaction (also for a cascade)", () => {
    const fn = /create or replace function public\.celin_retire_deleted_code\(\)\s+returns trigger\s+language plpgsql\s+set search_path = public\s+as \$\$([^]*?)\$\$;/.exec(code);
    expect(fn).not.toBeNull();
    const body = fn![1];
    // only a code someone may still type: not revoked, or revoked less than a year ago (pro.ts REUSE_AFTER_DAYS)
    expect(body).toContain("coalesce(old.revoked_at, now())");
    expect(body).toContain("interval '365 days'");
    // { h, at } as the site writes them; e (the encrypted code) for an older 12-digit one, whose first group the site reads
    expect(body).toContain("jsonb_build_object('h', old.code_hash, 'at', to_char(v_at at time zone 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.MS\"Z\"'))");
    expect(body).toContain("length(coalesce(old.hint, '')) = 4");
    expect(body).toContain("jsonb_build_object('e', old.code_enc)");
    // one row, added to under its lock (a concurrent write waits and then adds to the newest list), pruned after a year
    expect(body).toContain("insert into public.celin_settings as s (key, value, updated_at)");
    expect(body).toContain("on conflict (key) do update set");
    expect(body).toMatch(/updated_at = greatest\(now\(\), s\.updated_at \+ interval '1 millisecond'\)/);
    // pruned on every write: entries a year old or older go, one whose time cannot be read never fails the delete
    expect(body).toContain("public.celin_live_tombstones(s.value -> 'list') || jsonb_build_array(v_new)");
    const prune = /create or replace function public\.celin_live_tombstones\(p_list jsonb\)([^]*?)\$\$;/.exec(code)![1];
    expect(prune).toContain("exception when others then");
    expect(prune).toContain("if v_at > now() - interval '365 days' then");
    expect(code).toContain("revoke all on function public.celin_live_tombstones(jsonb) from public, anon, authenticated;");
    // the trigger runs with the rights of whoever deletes: the site's own deletes (service_role) call the helper too
    expect(code).toContain("grant execute on function public.celin_live_tombstones(jsonb) to service_role;");
    expect(body.trim().endsWith("return old;\nend;")).toBe(true);
    const drop = "drop trigger if exists celin_pro_codes_retire_on_delete on public.celin_pro_codes;";
    const create = "create trigger celin_pro_codes_retire_on_delete\n  before delete on public.celin_pro_codes\n  for each row execute function public.celin_retire_deleted_code();";
    expect(code).toContain(drop);
    expect(code).toContain(create);
    expect(code.indexOf(create)).toBeGreaterThan(code.indexOf(drop));
    expect(code.indexOf(create)).toBeGreaterThan(fn!.index);
    // nobody calls it through the API
    expect(code).toContain("revoke all on function public.celin_retire_deleted_code() from public, anon, authenticated;");
    expect(code.indexOf("insert into public.celin_migrations")).toBeGreaterThan(code.indexOf(create));
  });

  it("gives back a rate-limit slot in one step, only within its window, callable by the server only", () => {
    const fn = /create or replace function public\.celin_release_rate_limit\(p_key text, p_window integer\)\s+returns void\s+language sql\s+security definer\s+set search_path = public\s+as \$\$([^]*?)\$\$;/.exec(code);
    expect(fn).not.toBeNull();
    expect(fn![1].replace(/\s+/g, " ").trim()).toBe("update celin_rate_limits set count = count - 1 where key = p_key and count > 0 and window_start >= now() - make_interval(secs => p_window);");
    expect(code).toContain("revoke all on function public.celin_release_rate_limit(text, integer) from public, anon, authenticated;");
    expect(code).toContain("grant execute on function public.celin_release_rate_limit(text, integer) to service_role;");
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
    expect(await pendingMigrations()).toEqual([{ file: `${NAME}.sql`, why: "کدهای ۴ رقمی: شماره‌ی کدی که یک سال از باطل شدنش گذشته، دوباره صادر شدنی می‌شود و کد حذف‌شده را خود پایگاه داده کنار می‌گذارد" }]);
    fake.table("celin_migrations").push({ name: NAME });
    expect(await pendingMigrations()).toEqual([]);
  });
});
