import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { FakeDb, FakeJar } from "./stubs/fake-db";

/**
 * Membership and Pro codes: 4 digits now (an older 12-digit code keeps working), what the panel shows of them, how a
 * number is chosen (never one someone may still type for another account, never the first group of an older code),
 * which row a typed code finds, and the limits on trying codes.
 */

const h = vi.hoisted(() => ({ db: null as unknown, jar: null as unknown, headers: {} as Record<string, string>, digits: [] as number[] }));

// generateCode's random digits can be dictated (draws below); with none queued they are random as always
vi.mock("node:crypto", async (importOriginal) => {
  const real = await importOriginal<typeof import("node:crypto")>();
  const randomInt = ((...a: [number]) => (h.digits.length ? h.digits.shift()! : real.randomInt(...a))) as typeof real.randomInt;
  return { ...real, default: { ...real, randomInt }, randomInt };
});
vi.mock("next/headers", () => ({ cookies: async () => h.jar, headers: async () => new Headers(h.headers) }));
vi.mock("next/cache", () => ({ unstable_cache: <T>(fn: T) => fn, revalidatePath: () => undefined, revalidateTag: () => undefined, refresh: () => undefined }));
vi.mock("next/server", () => ({ after: () => undefined }));
vi.mock("@/lib/db", async (importOriginal) => {
  const real = await importOriginal<typeof import("@/lib/db")>();
  return {
    ...real,
    db: () => h.db,
    requireDb: () => {
      if (!h.db) throw new real.UserError("db");
      return h.db;
    },
  };
});

const DAY = 86400_000;
let fake: FakeDb;

/** The next codes generateCode makes, in order ("4827" → 1 + 3, then 8, 2, 7). */
function draws(...codes: string[]) {
  for (const c of codes) h.digits.push(Number(c[0]) - 1, ...c.slice(1).split("").map(Number));
}

beforeAll(() => {
  process.env.APP_SECRET = "test-secret-test-secret-test-secret";
});

beforeEach(() => {
  fake = new FakeDb();
  fake.rpcs.celin_hit_rate_limit = (a) => {
    const rows = fake.table("celin_rate_limits");
    const now = Date.now();
    let r = rows.find((x) => x.key === a.p_key) as { key: string; window_start: string; count: number } | undefined;
    if (!r) rows.push((r = { key: String(a.p_key), window_start: new Date(now).toISOString(), count: 0 }));
    if (Date.parse(r.window_start) < now - Number(a.p_window) * 1000) Object.assign(r, { window_start: new Date(now).toISOString(), count: 0 });
    r.count++;
    return { data: r.count <= Number(a.p_max), error: null };
  };
  h.db = fake;
  h.jar = new FakeJar();
  h.headers = { "x-forwarded-for": "198.51.100.7" };
  h.digits = [];
  process.env.TRUSTED_IP_HEADER = "x-forwarded-for";
  delete process.env.VERCEL;
});

afterEach(() => {
  vi.useRealTimers();
});

const pro = await import("@/lib/pro");
const { encrypt } = await import("@/lib/crypto");

/** A stored code row, as issueCode writes one (`code` 4 or 12 digits, spaces allowed). */
function stored(code: string, over: Record<string, unknown> = {}) {
  const norm = pro.normalizeCode(code);
  const row = {
    id: crypto.randomUUID(),
    user_id: crypto.randomUUID(),
    code_hash: pro.codeHashes(norm)[0],
    code_enc: encrypt(pro.formatCode(norm)),
    hint: pro.codeHint(norm),
    request_id: null,
    expires_at: null as string | null,
    redeemed_at: null as string | null,
    last_used_at: null as string | null,
    revoked_at: null as string | null,
    created_at: new Date().toISOString(),
    ...over,
  };
  fake.table("celin_pro_codes").push(row);
  return row;
}

/** The database's unique index over the hashes: after 20261215100000_celin_short_codes.sql only codes not revoked. */
function uniqueHashes(after: boolean) {
  fake.uniques.celin_pro_codes = [after ? { name: "celin_pro_codes_live_hash_key", cols: ["code_hash"], where: (r) => r.revoked_at == null } : { name: "celin_pro_codes_hash_key", cols: ["code_hash"] }];
}

describe("the code itself", () => {
  const { codeHashes, codeHint, codeMask, codeState, formatCode, generateCode, normalizeCode } = pro;

  it("is 4 digits, never starting with 0", () => {
    const first = new Set<string>();
    for (let i = 0; i < 2000; i++) {
      const c = generateCode();
      expect(c).toMatch(/^[1-9]\d{3}$/);
      first.add(c[0]);
    }
    expect([...first].sort().join("")).toBe("123456789");
  });

  it("accepts what people type or paste: Persian or Arabic digits, spaces, dashes, a whole SMS", () => {
    expect(normalizeCode("4827")).toBe("4827");
    expect(normalizeCode("۴۸۲۷")).toBe("4827");
    expect(normalizeCode("٤٨٢٧")).toBe("4827");
    expect(normalizeCode(" 48-27 ")).toBe("4827");
    expect(normalizeCode("سلین | کد عضویت شما: ‎4827\nورود: celin.ir/pro")).toBe("4827");
  });

  it("still accepts an older 12-digit code, the same ways", () => {
    expect(normalizeCode("4827 1930 5561")).toBe("482719305561");
    expect(normalizeCode("4827-1930-5561")).toBe("482719305561");
    expect(normalizeCode("۴۸۲۷ ۱۹۳۰ ۵۵۶۱")).toBe("482719305561");
    expect(normalizeCode("٤٨٢٧١٩٣٠٥٥٦١")).toBe("482719305561");
    expect(normalizeCode("سلین | کد اشتراک Pro شما: 4827 1930 5561")).toBe("482719305561");
  });

  it("refuses anything that is not exactly 4 or 12 digits", () => {
    for (const bad of ["", "482", "48271", "48271930", "4827 1930 556", "4827 1930 55611", "ABCD-EFGH-JKLM"]) expect(normalizeCode(bad)).toBe("");
  });

  it("is shown as typed: 4 digits as they are, 12 in groups of four", () => {
    expect(formatCode("4827")).toBe("4827");
    expect(formatCode("482719305561")).toBe("4827 1930 5561");
    const c = generateCode();
    expect(formatCode(normalizeCode(c))).toBe(c);
  });

  it("keeps only its last 2 digits as the hint (an older code its last 4), masked in the panel", () => {
    expect(codeHint("4827")).toBe("27");
    expect(codeHint("482719305561")).toBe("5561");
    expect(codeMask("27")).toBe("••27");
    expect(codeMask("5561")).toBe("•••• •••• 5561");
    expect(codeMask("")).toBe("");
    expect(codeMask(null)).toBe("");
  });

  it("hashes stably with the secret, a 4-digit code apart from the 12-digit one it starts", () => {
    const [a] = codeHashes("4827");
    expect(codeHashes("4827")[0]).toBe(a);
    expect(codeHashes("4828")[0]).not.toBe(a);
    expect(codeHashes("482719305561")[0]).not.toBe(a);
  });

  it("knows the state of a code", () => {
    const now = Date.parse("2026-10-23T12:00:00Z");
    expect(codeState({ revoked_at: null, expires_at: null, redeemed_at: null }, now)).toBe("issued");
    expect(codeState({ revoked_at: null, expires_at: null, redeemed_at: "2026-10-01T00:00:00Z" }, now)).toBe("active");
    expect(codeState({ revoked_at: null, expires_at: "2026-10-22T00:00:00Z", redeemed_at: "2026-10-01T00:00:00Z" }, now)).toBe("expired");
    expect(codeState({ revoked_at: "2026-10-20T00:00:00Z", expires_at: null, redeemed_at: "2026-10-01T00:00:00Z" }, now)).toBe("revoked");
  });
});

describe("issueCode chooses a number nobody else may still type", () => {
  const { issueCode, findCode, revealCode, NoFreeCodeError } = pro;
  const me = "00000000-0000-4000-8000-000000000001";
  const ago = (days: number) => new Date(Date.now() - days * DAY).toISOString();
  const live = () => fake.table("celin_pro_codes").filter((r) => r.user_id === me && !r.revoked_at);

  it("issues 4 digits, stores a 2-digit hint and an encrypted copy, and revokes the account's earlier code", async () => {
    const old = stored("4827 1930 5561", { user_id: me, redeemed_at: ago(3) });
    draws("5930");
    const r = await issueCode(me, { days: 30 });
    expect(r).toMatchObject({ code: "5930", replacedLive: true });
    expect(old.revoked_at).not.toBeNull();
    const [row] = live();
    expect(row).toMatchObject({ id: r.id, hint: "30", code_hash: pro.codeHashes("5930")[0] });
    expect(revealCode(row as { code_enc: string })).toBe("5930");
  });

  it("skips the number of a code that works, waits, or expired (an expired code can still be extended)", async () => {
    stored("4827", { redeemed_at: ago(2) });
    stored("1111");
    stored("2222", { expires_at: ago(500) });
    draws("4827", "1111", "2222", "5930");
    expect((await issueCode(me)).code).toBe("5930");
  });

  it("skips a number retired less than a year ago, gives out one retired 400 days ago", async () => {
    uniqueHashes(true);
    stored("4827", { revoked_at: ago(30), created_at: ago(200) });
    const old = stored("1111", { revoked_at: ago(400), created_at: ago(800) });
    draws("4827", "1111");
    const r = await issueCode(me);
    expect(r.code).toBe("1111");
    // the old revoked row and the new one share the hash; the lookup finds the new one
    expect(fake.table("celin_pro_codes").filter((x) => x.code_hash === old.code_hash)).toHaveLength(2);
    expect(await findCode("1111")).toMatchObject({ id: r.id, user_id: me });
  });

  it("before the SQL file: the old index refuses a number retired long ago (23505), and the next number is taken", async () => {
    uniqueHashes(false);
    stored("1111", { revoked_at: ago(400), created_at: ago(800) });
    draws("1111", "5930");
    expect((await issueCode(me)).code).toBe("5930");
    expect(live()).toHaveLength(1);
  });

  it("a number taken at the same moment by another issue (23505): the next one", async () => {
    uniqueHashes(true);
    // the other issue's row lands after this one read the codes and before it inserts
    const from = fake.from.bind(fake);
    let raced = false;
    fake.from = ((name: string) => {
      const q = from(name);
      if (name !== "celin_pro_codes") return q;
      const insert = q.insert.bind(q);
      q.insert = (v) => {
        if (!raced) stored("4827");
        raced = true;
        return insert(v);
      };
      return q;
    }) as typeof fake.from;
    draws("4827", "5930");
    expect((await issueCode(me)).code).toBe("5930");
    expect(raced).toBe(true);
    expect(fake.table("celin_pro_codes").filter((r) => r.code_hash === pro.codeHashes("4827")[0])).toHaveLength(1);
  });

  it("never gives out the first four digits of an older 12-digit code someone may still type", async () => {
    stored("4827 1930 5561", { redeemed_at: ago(10) }); // working
    stored("1111 2222 3333", { expires_at: ago(40) }); // expired, can be extended
    stored("2222 3333 4444", { revoked_at: ago(30) }); // revoked a month ago: its owner still remembers it
    stored("3333 4444 5555", { revoked_at: ago(400), created_at: ago(800) }); // retired more than a year ago
    draws("4827", "1111", "2222", "3333");
    expect((await issueCode(me)).code).toBe("3333");
  });

  it("gives up with a Persian message when no number is free — and leaves the account's code as it was", async () => {
    const mine = stored("2468", { user_id: me, redeemed_at: ago(1) });
    stored("4827");
    for (let i = 0; i < 60; i++) draws("4827");
    const e = await issueCode(me).catch((x: unknown) => x);
    expect(e).toBeInstanceOf(NoFreeCodeError);
    expect((e as Error).message).toBe("کد آزادی برای صدور پیدا نشد؛ یک بار دیگر امتحان کنید.");
    expect(mine.revoked_at).toBeNull();
    expect(fake.table("celin_pro_codes")).toHaveLength(2);
  });

  it("the admin's action shows that message", async () => {
    const { guard } = await import("@/lib/admin-action");
    vi.spyOn(await import("@/lib/admin-auth"), "assertAdmin").mockResolvedValue(undefined as never);
    stored("4827");
    for (let i = 0; i < 60; i++) draws("4827");
    expect(await guard(async () => ({ ok: true as const, code: (await issueCode(me)).code }))).toEqual({ ok: false, error: "کد آزادی برای صدور پیدا نشد؛ یک بار دیگر امتحان کنید." });
    vi.restoreAllMocks();
  });
});

describe("findCode, when rows share a hash", () => {
  const { findCode, pickCodeRow } = pro;
  const ago = (days: number) => new Date(Date.now() - days * DAY).toISOString();

  it("takes the working row before any revoked one, whatever their order", async () => {
    const oldRow = stored("4827", { revoked_at: ago(400), created_at: ago(800) });
    const now = stored("4827", { created_at: ago(1) });
    expect((await findCode("4827"))?.id).toBe(now.id);
    // even a revoked row newer than the working one (it cannot happen, but the working one counts)
    oldRow.created_at = new Date().toISOString();
    expect((await findCode("۴۸۲۷"))?.id).toBe(now.id);
  });

  it("with none working: the newest", () => {
    const rows = [
      { id: "b", revoked_at: ago(2), expires_at: null, redeemed_at: ago(9) },
      { id: "a", revoked_at: ago(500), expires_at: null, redeemed_at: null },
    ];
    expect(pickCodeRow(rows)?.id).toBe("b");
    expect(pickCodeRow([])).toBeNull();
    expect(pickCodeRow([{ id: "x", revoked_at: null, expires_at: ago(1), redeemed_at: null }, { id: "y", revoked_at: null, expires_at: null, redeemed_at: null }])?.id).toBe("y");
  });

  it("finds an older 12-digit code as before", async () => {
    const row = stored("4827 1930 5561");
    stored("4827");
    expect((await findCode("482719305561"))?.id).toBe(row.id);
  });
});

describe("entering a code", async () => {
  const { enterCode } = await import("@/app/actions/account");
  /** the answer is not the «too many attempts» refusal */
  const notLimited = (r: Awaited<ReturnType<typeof enterCode>>) => r.ok || r.error !== "Too many attempts — please try again in a few minutes.";
  const USERS_COLS = ["id", "phone", "email", "name", "business", "city", "address", "postal_code", "role", "disabled", "session_version", "password_hash", "password_from_code", "created_by_admin", "admin_note", "last_sign_in_at", "created_at", "updated_at"];

  function member(phone: string) {
    const row = { id: crypto.randomUUID(), phone, email: "", name: "QA", business: "", city: "", address: "", postal_code: "", role: "user", disabled: false, session_version: 0, password_hash: null, password_from_code: false, created_by_admin: true, admin_note: "", created_at: new Date().toISOString() };
    fake.table("celin_users").push(row);
    return row;
  }

  beforeEach(() => {
    fake.columns.celin_users = USERS_COLS;
  });

  it("a 4-digit code on its own signs its account in, and so does an older 12-digit one", async () => {
    const { readSession } = await import("@/lib/auth");
    const a = member("09121110201");
    const b = member("09121110202");
    stored("4827", { user_id: a.id });
    stored("1111 2222 3333", { user_id: b.id });
    expect(await enterCode({ code: "۴۸۲۷", lang: "fa" })).toMatchObject({ ok: true, signedIn: true });
    expect(readSession((h.jar as FakeJar).get("celin_session")!.value)).toMatchObject({ id: a.id, via: "code" });
    h.jar = new FakeJar();
    expect(await enterCode({ code: "1111 2222 3333", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
    expect(readSession((h.jar as FakeJar).get("celin_session")!.value)).toMatchObject({ id: b.id });
  });

  it("the first group of an older code alone opens nothing", async () => {
    const b = member("09121110203");
    stored("1111 2222 3333", { user_id: b.id });
    expect(await enterCode({ code: "1111", lang: "fa" })).toEqual({ ok: false, error: "این کد معتبر نیست. کد ۴ رقمی را همان‌طور که دریافت کرده‌اید وارد کنید.", field: "code" });
    expect((h.jar as FakeJar).get("celin_session")).toBeUndefined();
  });

  it("allows 10 tries in 15 minutes and 30 a day from one address", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2026-12-15T08:00:00Z"));
    const tries = async (n: number) => {
      const out: boolean[] = [];
      for (let i = 0; i < n; i++) out.push(notLimited(await enterCode({ code: String(1000 + i), lang: "en" })));
      return out;
    };
    expect(await tries(11)).toEqual([...Array(10).fill(true), false]);
    for (let w = 1; w <= 2; w++) {
      vi.setSystemTime(new Date(Date.parse("2026-12-15T08:00:00Z") + w * 16 * 60_000));
      expect((await tries(10)).every(Boolean)).toBe(true);
    }
    // a fourth quarter-hour: the 15-minute window is new, but 30 tries were made today
    vi.setSystemTime(new Date(Date.parse("2026-12-15T08:00:00Z") + 3 * 16 * 60_000));
    expect(await tries(1)).toEqual([false]);
    // another address still may
    h.headers = { "x-forwarded-for": "198.51.100.8" };
    expect(await tries(1)).toEqual([true]);
    // the next day this one may again
    h.headers = { "x-forwarded-for": "198.51.100.7" };
    vi.setSystemTime(new Date("2026-12-16T09:00:00Z"));
    expect(await tries(1)).toEqual([true]);
  });

  it("allows 60 tries a minute from everywhere together", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2026-12-15T08:00:00Z"));
    const results: boolean[] = [];
    for (let i = 0; i < 61; i++) {
      h.headers = { "x-forwarded-for": `198.51.100.${i + 10}` };
      results.push(notLimited(await enterCode({ code: "1234", lang: "en" })));
    }
    expect(results).toEqual([...Array(60).fill(true), false]);
    vi.setSystemTime(new Date("2026-12-15T08:01:01Z"));
    expect(notLimited(await enterCode({ code: "1234", lang: "en" }))).toBe(true);
  });
});
