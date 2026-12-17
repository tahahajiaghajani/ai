import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { FakeDb, FakeJar } from "./stubs/fake-db";

/**
 * Membership and Pro codes: 4 digits now (an older 12-digit code keeps working), what the panel shows of them, how a
 * number is chosen (never one someone may still type for another account, never the first group of an older code),
 * which row a typed code finds, and the limits on trying codes.
 */

const h = vi.hoisted(() => ({
  db: null as unknown,
  jar: null as unknown,
  headers: {} as Record<string, string>,
  digits: [] as number[],
  /** what the actions left for after their answer (next/server after) */
  later: [] as (() => unknown)[],
  /** the team's messages (notifyTeam) and the text messages sent (sendSms) */
  notes: [] as string[],
  sms: [] as string[],
  /** the team's chat is down */
  notifyFails: false,
  /** how many times a Server Action asked for the page to be drawn again (next/cache refresh) */
  refreshes: 0,
  /** per request (AsyncLocalStorage): its own headers and cookie jar, for requests sent side by side */
  als: null as null | { getStore(): { headers: Record<string, string>; jar: unknown } | undefined; run<T>(store: { headers: Record<string, string>; jar: unknown }, f: () => T): T },
}));

// generateCode's random digits can be dictated (draws below); with none queued they are random as always
vi.mock("node:crypto", async (importOriginal) => {
  const real = await importOriginal<typeof import("node:crypto")>();
  const randomInt = ((...a: [number]) => (h.digits.length ? h.digits.shift()! : real.randomInt(...a))) as typeof real.randomInt;
  return { ...real, default: { ...real, randomInt }, randomInt };
});
vi.mock("next/headers", async () => {
  const { AsyncLocalStorage } = await import("node:async_hooks");
  h.als = new AsyncLocalStorage();
  return { cookies: async () => h.als!.getStore()?.jar ?? h.jar, headers: async () => new Headers(h.als!.getStore()?.headers ?? h.headers) };
});
vi.mock("next/cache", () => ({ unstable_cache: <T>(fn: T) => fn, revalidatePath: () => undefined, revalidateTag: () => undefined, refresh: () => void h.refreshes++ }));
vi.mock("next/server", () => ({ after: (f: () => unknown) => void h.later.push(f) }));
vi.mock("@/lib/notify", () => ({
  notifyTeam: async (text: string) => {
    if (h.notifyFails) throw new Error("bot down");
    h.notes.push(text);
    return { ok: true };
  },
}));
vi.mock("@/lib/sms", () => ({
  sendSms: async (_phone: string, m: { text: string }) => {
    h.sms.push(m.text);
    return { ok: true };
  },
}));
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
  h.later = [];
  h.notes = [];
  h.sms = [];
  h.notifyFails = false;
  h.refreshes = 0;
  fake.columns.celin_users = USERS_COLS;
  // created_at defaults to now(), as in the database: the start of the inserting transaction, so a row stored after
  // another one was written has a later time (microseconds there; here one millisecond on, at least)
  let lastInsert = 0;
  fake.defaults.celin_pro_codes = () => {
    lastInsert = Math.max(Date.now(), lastInsert + 1);
    return { created_at: new Date(lastInsert).toISOString() };
  };
  fake.defaults.celin_messages = () => ({ created_at: new Date().toISOString() });
  // celin_pro_codes.user_id references celin_users(id) on delete cascade
  fake.cascades.celin_users = [{ table: "celin_pro_codes", col: "user_id" }];
  process.env.TRUSTED_IP_HEADER = "x-forwarded-for";
  delete process.env.VERCEL;
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

const USERS_COLS = ["id", "phone", "email", "name", "business", "city", "address", "postal_code", "role", "disabled", "session_version", "password_hash", "password_from_code", "created_by_admin", "admin_note", "last_sign_in_at", "created_at", "updated_at"];

/** An account (no password: it signs in with its code). */
function member(phone: string, over: Record<string, unknown> = {}) {
  const row = { id: crypto.randomUUID(), phone, email: "", name: "QA", business: "", city: "", address: "", postal_code: "", role: "user", disabled: false, session_version: 0, password_hash: null, password_from_code: false, created_by_admin: true, admin_note: "", created_at: new Date().toISOString(), ...over };
  fake.table("celin_users").push(row);
  return row;
}

const ago = (days: number) => new Date(Date.now() - days * DAY).toISOString();

/** The admin's functions (members.ts) check the admin session first. */
async function asAdmin() {
  vi.spyOn(await import("@/lib/admin-auth"), "assertAdmin").mockResolvedValue(undefined as never);
}

/** Runs what an action left for after its answer. */
async function afterAnswer() {
  while (h.later.length) await h.later.shift()!();
}

/** How many failed code attempts the hour's budget has counted. */
const failedThisHour = () => (fake.table("celin_rate_limits").find((r) => r.key === "code-fail:global:h")?.count as number | undefined) ?? 0;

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

  it("skips the number of a code that works, waits, or expired less than a year ago (an expired code can still be extended)", async () => {
    stored("4827", { redeemed_at: ago(2) });
    stored("1111");
    stored("2222", { expires_at: ago(300) });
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

describe("issueCode replaces the account's code only once the new one is stored", () => {
  const { issueCode, NoFreeCodeError } = pro;
  const me = "00000000-0000-4000-8000-000000000002";
  const mine = () => fake.table("celin_pro_codes").filter((r) => r.user_id === me);

  it("before the SQL file, when every number that looks free is held by a code retired long ago (23505): NoFreeCodeError, and the working code stays", async () => {
    uniqueHashes(false);
    const working = stored("2468", { user_id: me, redeemed_at: ago(1) });
    const old = Array.from({ length: 60 }, (_, i) => String(3000 + i));
    for (const n of old) stored(n, { revoked_at: ago(400), created_at: ago(800) });
    draws(...old);
    await expect(issueCode(me)).rejects.toBeInstanceOf(NoFreeCodeError);
    expect(working.revoked_at).toBeNull();
    expect(mine()).toEqual([working]);
  });

  it("any other failed insert leaves the account's code as it was too", async () => {
    // a Pro code before round five's SQL file: the kind column is missing
    fake.columns.celin_pro_codes = ["id", "user_id", "code_hash", "code_enc", "hint", "request_id", "expires_at", "redeemed_at", "last_used_at", "revoked_at", "created_at"];
    const working = stored("2468", { user_id: me, redeemed_at: ago(1) });
    draws("5930");
    await expect(issueCode(me, { kind: "pro" })).rejects.toThrow(/kind/);
    expect(working.revoked_at).toBeNull();
    expect(mine()).toEqual([working]);
  });

  it("when the earlier code cannot be revoked, the new one is taken back", async () => {
    const working = stored("2468", { user_id: me, redeemed_at: ago(1) });
    const from = fake.from.bind(fake);
    fake.from = ((name: string) => {
      const q = from(name);
      // every filter of the revoke step answers with itself; its select fails
      const failing: Record<string, unknown> = new Proxy({}, { get: (_, k) => (k === "select" ? async () => ({ data: null, error: { message: "connection lost" } }) : () => failing) });
      if (name === "celin_pro_codes") q.update = () => failing as never;
      return q;
    }) as typeof fake.from;
    draws("5930");
    await expect(issueCode(me)).rejects.toThrow("connection lost");
    expect(working.revoked_at).toBeNull();
    expect(mine()).toEqual([working]);
  });

  it("stores the new code first, then revokes the account's other open codes; replacedLive comes from those", async () => {
    const unused = stored("2468", { user_id: me });
    const someoneElse = stored("1357");
    draws("5930");
    const r = await issueCode(me);
    expect(r).toMatchObject({ code: "5930", replacedLive: false });
    expect(unused.revoked_at).not.toBeNull();
    expect(someoneElse.revoked_at).toBeNull();
    const ops = fake.calls.filter((c) => c.table === "celin_pro_codes").map((c) => c.op);
    expect(ops).toEqual(["insert", "update"]);
    expect(mine().filter((x) => !x.revoked_at).map((x) => x.id)).toEqual([r.id]);
    // a used code is replaced: the caller ends what was opened with it
    stored("1111", { user_id: me, redeemed_at: ago(5), revoked_at: null });
    draws("6040");
    expect(await issueCode(me)).toMatchObject({ code: "6040", replacedLive: true });
  });

  it("issueForMember still signs the member out when the replaced code was used", async () => {
    await asAdmin();
    const { issueForMember } = await import("@/lib/members");
    const m = member("09121110230", { session_version: 3 });
    stored("2468", { user_id: m.id, redeemed_at: ago(1) });
    draws("5930");
    expect(await issueForMember(m.id, 30)).toMatchObject({ code: "5930", ended: true });
    expect(m.session_version).toBe(4);
  });

});

describe("two issues for one account at the same moment", () => {
  const open = (userId: string) => fake.table("celin_pro_codes").filter((r) => r.user_id === userId && !r.revoked_at);
  /** the newer of two stored rows, as the database orders them: created_at, then id */
  const newer = (a: Record<string, unknown>, b: Record<string, unknown>) => {
    const d = Date.parse(String(a.created_at)) - Date.parse(String(b.created_at));
    return d > 0 || (d === 0 && String(a.id) > String(b.id)) ? a : b;
  };
  /** Holds the first revoke step (an update that sets revoked_at) until `then` has run to its end. */
  function holdFirstRevoke(then: () => Promise<unknown>) {
    let armed = true;
    const done: { value?: unknown; error?: unknown } = {};
    fake.hold = (q) => {
      if (!armed || q.table !== "celin_pro_codes" || q.op !== "update" || !(q.values as Record<string, unknown>)?.revoked_at) return undefined;
      armed = false;
      return then().then(
        (v) => void (done.value = v),
        (e) => void (done.error = e),
      );
    };
    return done;
  }

  /**
   * Each time an issue reads its code back, the clock (Date only) moves on `ms`: an older issue that waits for a newer
   * one's outcome reaches its limit after a read or two instead of seconds later.
   */
  function hurrySettle(ms = 4000) {
    vi.useFakeTimers({ toFake: ["Date"] });
    const inner = fake.hold;
    fake.hold = (q) => {
      if (q.table === "celin_pro_codes" && q.op === "select" && q.cols === "id, created_at, revoked_at") vi.setSystemTime(new Date(Date.now() + ms));
      return inner?.(q);
    };
  }

  it("leave exactly one working code, the newer; the older issue says so instead of handing out a dead code", async () => {
    for (let round = 0; round < 8; round++) {
      const u = member(`091211103${round}0`);
      const old = stored(String(2000 + round), { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
      const results = await Promise.allSettled([pro.issueCode(u.id, { days: 30 }), pro.issueCode(u.id, { days: 30 })]);
      const live = open(u.id);
      expect(live).toHaveLength(1);
      expect(live[0].id).not.toBe(old.id);
      const rows = fake.table("celin_pro_codes").filter((r) => r.user_id === u.id && r.id !== old.id);
      expect(rows).toHaveLength(2);
      expect(live[0].id).toBe(newer(rows[0], rows[1]).id);
      const ok = results.filter((r) => r.status === "fulfilled");
      const refused = results.filter((r): r is PromiseRejectedResult => r.status === "rejected");
      expect(ok).toHaveLength(1);
      expect((ok[0] as PromiseFulfilledResult<{ id: string }>).value.id).toBe(live[0].id);
      expect(refused).toHaveLength(1);
      expect(refused[0].reason).toMatchObject({ name: "CodeSupersededError", message: expect.stringMatching(/^در همین لحظه کد دیگری برای همین حساب صادر شد/) });
    }
  });

  it("an issue that finds a newer code of the account already stored says so, even before that newer issue revoked it", async () => {
    const u = member("09121110309");
    stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040");
    const first = pro.issueCode(u.id, { days: 30 });
    const firstDone = first.then(
      () => undefined,
      () => undefined,
    );
    // the second issue's revoke waits until the first issue has answered (which waits for the second one's outcome as
    // long as it may)
    let revokes = 0;
    fake.hold = (q) => (q.table === "celin_pro_codes" && q.op === "update" && (q.values as Record<string, unknown>)?.revoked_at && ++revokes === 2 ? firstDone : undefined);
    hurrySettle();
    const second = pro.issueCode(u.id, { days: 30 });
    await expect(first).rejects.toMatchObject({ name: "CodeSupersededError" });
    expect(await second).toMatchObject({ code: "6040" });
    expect(open(u.id).map((r) => r.hint)).toEqual(["40"]);
  });

  it("an older issue whose row was stored only after the newer issue had finished (so it never revoked it) takes its own row back and says so", async () => {
    const u = member("09121110315");
    const old = stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040");
    // the older issue's insert waits (on the unique index, say) until the newer issue has run to its end; its row keeps
    // the time its own transaction began, before the newer one's
    const begun = new Date(Date.now() - 50).toISOString();
    const defaults = fake.defaults.celin_pro_codes;
    let newer: Promise<{ code: string }> | null = null;
    fake.hold = (q) => {
      if (newer || q.table !== "celin_pro_codes" || q.op !== "insert") return undefined;
      newer = pro.issueCode(u.id, { days: 30 });
      return newer.then(() => void (fake.defaults.celin_pro_codes = () => ({ created_at: begun })));
    };
    // nothing changes while the older issue waits: it waits as long as it may, then settles
    hurrySettle();
    const older = pro.issueCode(u.id, { days: 30 });
    await expect(older).rejects.toMatchObject({ name: "CodeSupersededError" });
    fake.defaults.celin_pro_codes = defaults;
    expect(await newer!).toMatchObject({ code: "6040" });
    // one working code, the one that was handed out; the other one was never shown, and it does not work either
    expect(open(u.id).map((r) => r.hint)).toEqual(["40"]);
    expect(old.revoked_at).not.toBeNull();
    const { enterCode } = await import("@/app/actions/account");
    expect(await enterCode({ code: "5930", lang: "en" })).toMatchObject({ ok: false, field: "code" });
  });

  it("an older issue whose newer one failed and took its row back hands out its own code: the account keeps a code that works", async () => {
    const u = member("09121110316");
    const old = stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040");
    let newer: Promise<unknown> | null = null;
    let revokes = 0;
    const from = fake.from.bind(fake);
    fake.hold = (q) => {
      // the older issue reads its code back once the newer one has stored its row
      if (!newer && q.table === "celin_pro_codes" && q.op === "select" && q.cols === "id, created_at, revoked_at") {
        newer = pro.issueCode(u.id, { days: 30 }).catch((e: Error) => e);
        return new Promise((ok) => {
          const wait = () => (fake.table("celin_pro_codes").some((r) => r.hint === "40") ? ok(undefined) : setTimeout(wait, 1));
          wait();
        });
      }
      return undefined;
    };
    // the newer issue's revoke (the second one) fails a moment later: it takes its row back
    fake.from = ((name: string) => {
      const q = from(name);
      if (name !== "celin_pro_codes") return q;
      const update = q.update.bind(q);
      q.update = ((v: Record<string, unknown>) => {
        if (!v.revoked_at || ++revokes !== 2) return update(v);
        const failing: Record<string, unknown> = new Proxy({}, { get: (_, k) => (k === "select" ? () => new Promise((ok) => setTimeout(() => ok({ data: null, error: { message: "connection lost" } }), 20)) : () => failing) });
        return failing as never;
      }) as typeof q.update;
      return q;
    }) as typeof fake.from;
    const r = await pro.issueCode(u.id, { days: 30 });
    expect(r).toMatchObject({ code: "5930" });
    expect(await newer!).toMatchObject({ message: "connection lost" });
    expect(open(u.id).map((x) => x.hint)).toEqual(["30"]);
    expect(old.revoked_at).not.toBeNull();
  });

  /**
   * The newer issue's revoke (the `nth` revoke step) fails after `delayMs` — or, with `whenDone`, once that settles — and,
   * with `goesThrough`, only its answer is lost: the rows are revoked all the same.
   */
  function failRevoke(nth: number, opts: { delayMs?: number; whenDone?: Promise<unknown>; goesThrough?: boolean } = {}) {
    let revokes = 0;
    const from = fake.from.bind(fake);
    fake.from = ((name: string) => {
      const q = from(name);
      if (name !== "celin_pro_codes") return q;
      const update = q.update.bind(q);
      q.update = ((v: Record<string, unknown>) => {
        if (!v.revoked_at || ++revokes !== nth) return update(v);
        const real = update(v) as unknown as Record<string, (...a: unknown[]) => unknown>;
        const lost = { data: null, error: { message: "connection lost" } };
        const chain: Record<string, unknown> = new Proxy(
          {},
          {
            get: (_, k) =>
              k === "select"
                ? async (cols: string) => {
                    await (opts.whenDone ?? new Promise((ok) => setTimeout(ok, opts.delayMs ?? 0)));
                    if (opts.goesThrough) await (real.select(cols) as Promise<unknown>);
                    return lost;
                  }
                : (...a: unknown[]) => {
                    real[k as string](...a);
                    return chain;
                  },
          },
        );
        return chain as never;
      }) as typeof q.update;
      return q;
    }) as typeof fake.from;
  }

  /** Starts the newer issue once the older one reads its code back, and lets the older one read on once the newer row is stored. */
  function newerAtReadBack(u: { id: string }) {
    const box: { newer: Promise<unknown> | null } = { newer: null };
    fake.hold = (q) => {
      if (!box.newer && q.table === "celin_pro_codes" && q.op === "select" && q.cols === "id, created_at, revoked_at") {
        box.newer = pro.issueCode(u.id, { days: 30 }).catch((e: Error) => e);
        return new Promise((ok) => {
          const wait = () => (fake.table("celin_pro_codes").some((r) => r.hint === "40") ? ok(undefined) : setTimeout(wait, 1));
          wait();
        });
      }
      return undefined;
    };
    return box;
  }

  it("an older issue waits for the newer one's outcome, so a newer revoke that fails a second later still leaves the older code working", async () => {
    const u = member("09121110319");
    const old = stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040");
    const box = newerAtReadBack(u);
    failRevoke(2, { delayMs: 1200 });
    const r = await pro.issueCode(u.id, { days: 30 });
    expect(r).toMatchObject({ code: "5930", replacedLive: true });
    expect(await box.newer).toMatchObject({ message: "connection lost" });
    expect(open(u.id).map((x) => x.hint)).toEqual(["30"]);
    expect(old.revoked_at).not.toBeNull();
  });

  it("a newer issue whose revoke fails after the older one stopped waiting keeps its code, so the account keeps a code that works", async () => {
    const u = member("09121110320");
    const old = stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040");
    const box = newerAtReadBack(u);
    hurrySettle();
    let olderDone!: () => void;
    const settled = new Promise<void>((ok) => (olderDone = ok));
    failRevoke(2, { whenDone: settled });
    const older = pro.issueCode(u.id, { days: 30 });
    await expect(older).rejects.toMatchObject({ name: "CodeSupersededError", replacedLive: true });
    olderDone();
    // the older issue revoked its own row; taking the newer one back now would leave no code: it is the account's code
    expect(await box.newer).toMatchObject({ code: "6040", replacedLive: false });
    expect(open(u.id).map((x) => x.hint)).toEqual(["40"]);
    expect(old.revoked_at).not.toBeNull();
    const { enterCode } = await import("@/app/actions/account");
    expect(await enterCode({ code: "6040", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
  });

  it("a revoke whose answer is lost though it went through does not take the new code back (and still knows a used code was replaced)", async () => {
    await asAdmin();
    const { issueForMember } = await import("@/lib/members");
    const u = member("09121110321", { session_version: 4 });
    const old = stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930");
    failRevoke(1, { goesThrough: true });
    expect(await issueForMember(u.id, 30)).toMatchObject({ code: "5930", ended: true });
    expect(open(u.id).map((x) => x.hint)).toEqual(["30"]);
    expect(old.revoked_at).not.toBeNull();
    expect(u.session_version).toBe(5);
  });

  it("the number check gives up on its time limit, so a newer issue's outcome is known in time; the panel says the service did not answer", async () => {
    await asAdmin();
    const { adminIssueCode } = await import("@/app/actions/admin-members");
    const u = member("09121110322");
    const old = stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930");
    // stillFree's read of the number's other rows never answers
    fake.hold = (q) => (q.table === "celin_pro_codes" && q.op === "select" && q.cols === "id, revoked_at" ? new Promise(() => undefined) : undefined);
    const started = Date.now();
    expect(await adminIssueCode({ userId: u.id, days: 30 })).toEqual({ ok: false, error: "سرویس در زمان مقرر پاسخ نداد؛ کمی بعد دوباره امتحان کنید." });
    expect(Date.now() - started).toBeLessThan(4500);
    // the new row was taken back: the account keeps exactly the code it had
    expect(open(u.id).map((x) => x.id)).toEqual([old.id]);
    const { readFileSync } = await import("node:fs");
    const path = await import("node:path");
    const src = readFileSync(path.resolve(__dirname, "../src/lib/pro.ts"), "utf8");
    // the older issue waits longer than those two reads can take
    expect(src).toContain("const STILL_FREE_READ_MS = 3000;");
    expect(src).toContain("const SETTLE_MAX_MS = 2 * STILL_FREE_READ_MS + 1500;");
    expect(src.match(/abortSignal\(AbortSignal\.timeout\(STILL_FREE_READ_MS\)\)|readTombstones\(AbortSignal\.timeout\(STILL_FREE_READ_MS\)\)/g)).toHaveLength(2);
  }, 10_000);

  it("«کد تازه» while an approval is issuing: the newer code works, the request stays approved, and the used code's sessions end", async () => {
    await asAdmin();
    const { approveRequest, issueForMember } = await import("@/lib/members");
    const u = member("09121110310", { session_version: 2 });
    stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    const req = { id: crypto.randomUUID(), user_id: u.id, business: "Shop", city: "", instagram: "", kind: "retail", note: "", status: "pending", reply: "", created_at: ago(1), decided_at: null };
    fake.table("celin_pro_requests").push(req);
    draws("5930", "6040");
    // the approval stores its code; the admin's «کد تازه» runs to its end before the approval revokes anything
    const other = holdFirstRevoke(() => issueForMember(u.id, 30));
    await expect(approveRequest(req.id, 30)).rejects.toThrow(/^درخواست تأیید شد، اما در همین لحظه کد دیگری برای همین حساب صادر شد/);
    expect(other.error).toBeUndefined();
    expect(other.value).toMatchObject({ code: "6040" });
    expect(open(u.id).map((r) => r.hint)).toEqual(["40"]);
    expect(req.status).toBe("approved");
    expect(u.session_version).toBeGreaterThan(2);
  });

  it("an approval while «کد تازه» is issuing: «کد تازه» says so, the approval's code works", async () => {
    await asAdmin();
    const { approveRequest, issueForMember } = await import("@/lib/members");
    const u = member("09121110311");
    stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    const req = { id: crypto.randomUUID(), user_id: u.id, business: "Shop", city: "", instagram: "", kind: "retail", note: "", status: "pending", reply: "", created_at: ago(1), decided_at: null };
    fake.table("celin_pro_requests").push(req);
    draws("5930", "6040");
    const other = holdFirstRevoke(() => approveRequest(req.id, 30));
    await expect(issueForMember(u.id, 30)).rejects.toMatchObject({ name: "CodeSupersededError" });
    expect(other.value).toMatchObject({ code: "6040" });
    expect(open(u.id).map((r) => r.hint)).toEqual(["40"]);
    expect(req.status).toBe("approved");
  });

  it("Pro at the same moment as a new Pro code: Pro stays, and the newer Pro code is the account's", async () => {
    await asAdmin();
    fake.columns.celin_users = [...USERS_COLS, "pro_at", "pro_by", "pro_off_at"];
    const { issueForMember, setMemberPro } = await import("@/lib/members");
    const u = member("09121110312", { pro_at: null, pro_by: "", pro_off_at: null });
    stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040");
    // makePro stores its Pro code; the admin's «کد تازه» (which now sees the account as Pro) runs to its end first
    const other = holdFirstRevoke(() => issueForMember(u.id));
    expect(await setMemberPro(u.id, true)).toEqual({ changed: true, sent: "pro" });
    expect(other.value).toMatchObject({ code: "6040", pro: true });
    expect((u as Record<string, unknown>).pro_at).not.toBeNull();
    const live = open(u.id);
    expect(live.map((r) => [r.hint, r.kind])).toEqual([["40", "pro"]]);
    // the Pro message carries the Pro code «کد تازه» has just sent, and says so
    const msg = (fake.table("celin_messages") as { user_id: string; title_fa: string; body_fa: string }[]).find((m) => m.user_id === u.id && m.title_fa === "حساب شما Pro شد")!;
    expect(msg.body_fa).toContain(`کد Pro شما: {{pro-code:${live[0].id}}}\nاین همان کدی است که همین الان برایتان فرستاده شد`);
    expect(msg.body_fa).not.toContain("کد عضویت قبلی دیگر کار نمی‌کند");
  });

  it("Pro whose issue revoked the used code just before «کد تازه» replaced it: what that code opened ends, as «کد تازه» would have ended it", async () => {
    await asAdmin();
    fake.columns.celin_users = [...USERS_COLS, "pro_at", "pro_by", "pro_off_at"];
    const { issueForMember, setMemberPro } = await import("@/lib/members");
    // the leaked code signed a browser in, which set a password from that session
    const u = member("09121110323", { pro_at: null, pro_by: "", pro_off_at: null, session_version: 2, password_hash: "scrypt$x", password_from_code: true });
    stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040");
    // makePro revokes the used code first; when it reads its own code back, the admin's «کد تازه» (which sees the
    // account as Pro) runs to its end: it replaces only makePro's code, never used, so on its own it would end nothing
    let other: Promise<{ ended: boolean }> | null = null;
    fake.hold = (q) => {
      if (other || q.table !== "celin_pro_codes" || q.op !== "select" || q.cols !== "id, created_at, revoked_at") return undefined;
      other = issueForMember(u.id);
      return other.then(() => undefined);
    };
    expect(await setMemberPro(u.id, true)).toEqual({ changed: true, sent: "pro" });
    expect(await other!).toMatchObject({ code: "6040", pro: true, ended: false });
    expect(u.session_version).toBe(3);
    expect(u.password_hash).toBeNull();
    expect(u.password_from_code).toBe(false);
    expect(open(u.id).map((r) => [r.hint, r.kind])).toEqual([["40", "pro"]]);
  });

  /** An account whose code P was used: the leaked code signed a browser in, which set a password from that session. */
  function leaked(phone: string, code = "2345") {
    fake.columns.celin_users = [...USERS_COLS, "pro_at", "pro_by", "pro_off_at"];
    const u = member(phone, { pro_at: null, pro_by: "", pro_off_at: null, session_version: 2, password_hash: "scrypt$x", password_from_code: true });
    const used = stored(code, { user_id: u.id, redeemed_at: ago(9), last_used_at: ago(3), created_at: ago(30) });
    return { u, used };
  }
  /** what that code opened is still open (no sign-out, the code-made password kept) */
  const stillOpen = (u: Record<string, unknown>) => expect([u.session_version, u.password_hash, u.password_from_code]).toEqual([2, "scrypt$x", true]);
  /** what that code opened has ended once (every session signed out, the code-made password removed) */
  const ended = (u: Record<string, unknown>, times = 1) => expect([u.session_version, u.password_hash, u.password_from_code]).toEqual([2 + times, null, false]);

  it("Pro, then «کد تازه»: the Pro code carries the use of the code it replaced (nobody is signed out by Pro), so «کد تازه» still ends what that code opened", async () => {
    await asAdmin();
    const { issueForMember, listMembers, listCodes, setMemberPro } = await import("@/lib/members");
    const { u, used } = leaked("09121110326");
    draws("5930", "6040");
    expect(await setMemberPro(u.id, true)).toEqual({ changed: true, sent: "pro" });
    stillOpen(u);
    const [proCode] = open(u.id);
    expect([proCode.hint, proCode.kind]).toEqual(["30", "pro"]);
    // the use it carries is the replaced code's last use, older than the Pro code itself — never as an entry of it
    // (redeemed_at): the Pro code reads as issued, not as a membership someone entered
    expect([proCode.redeemed_at, proCode.last_used_at]).toEqual([null, used.last_used_at]);
    expect(pro.codeState(proCode as { expires_at: null; redeemed_at: null; revoked_at: null })).toBe("issued");
    // the panel does not say the Pro code was entered: its use came with the code before
    expect(pro.carriedUse(proCode as { redeemed_at: null; last_used_at: string; created_at: string })).toBe(true);
    expect((await listMembers())!.find((m) => m.id === u.id)!.pro).toMatchObject({ state: "issued", carried: true });
    expect(pro.carriedUse((await listCodes())!.find((c) => c.id === proCode.id)!)).toBe(true);
    expect(await issueForMember(u.id)).toMatchObject({ code: "6040", pro: true, ended: true, carried: true, passwordCleared: true });
    ended(u);
    // a code entered for real (touchCode writes both stamps) is no longer «with the code before»
    const now = new Date().toISOString();
    expect(pro.carriedUse({ redeemed_at: now, last_used_at: now, created_at: proCode.created_at as string })).toBe(false);
  });

  it("Pro, then «باطل کردن» of the Pro code, or an approval: what the replaced used code opened ends", async () => {
    await asAdmin();
    const { approveRequest, revokeMemberCode, setMemberPro } = await import("@/lib/members");
    const a = leaked("09121110327");
    draws("5930");
    await setMemberPro(a.u.id, true);
    stillOpen(a.u);
    expect(await revokeMemberCode(open(a.u.id)[0].id as string)).toEqual({ ended: true, passwordCleared: true, pro: true, active: false, carried: true, already: false });
    ended(a.u);
    const b = leaked("09121110328", "3456");
    draws("6040", "7150");
    await setMemberPro(b.u.id, true);
    stillOpen(b.u);
    const req = { id: crypto.randomUUID(), user_id: b.u.id, business: "Shop", city: "", instagram: "", kind: "retail", note: "", status: "pending", reply: "", created_at: ago(1), decided_at: null };
    fake.table("celin_pro_requests").push(req);
    expect(await approveRequest(req.id, 30)).toMatchObject({ code: "7150" });
    ended(b.u);
  });

  it("Pro whose code is replaced before it could carry the use: what the used code opened ends at once", async () => {
    await asAdmin();
    const { issueForMember, setMemberPro } = await import("@/lib/members");
    const { u } = leaked("09121110329");
    draws("5930", "6040");
    // «کد تازه» replaces the Pro code right after it was issued, before makePro writes the use onto it
    let other: Promise<{ ended: boolean }> | null = null;
    fake.hold = (q) => {
      if (other || q.table !== "celin_pro_codes" || q.op !== "update" || !(q.values as Record<string, unknown>)?.last_used_at) return undefined;
      other = issueForMember(u.id);
      return other.then(() => undefined);
    };
    expect(await setMemberPro(u.id, true)).toEqual({ changed: true, sent: "pro" });
    expect(await other!).toMatchObject({ code: "6040", ended: false });
    ended(u);
  });

  it("«کد تازه» whose code a Pro upgrade at the same moment replaced (Pro the newer issue): what the used code opened still ends", async () => {
    await asAdmin();
    const { issueForMember, setMemberPro } = await import("@/lib/members");
    const { u, used } = leaked("09121110330");
    draws("5930", "6040");
    // «کد تازه» stores its code; the Pro upgrade runs to its end before «کد تازه» revokes anything: it revokes the used
    // code and the «کد تازه» row, and signs nobody out
    const other = holdFirstRevoke(() => setMemberPro(u.id, true));
    await expect(issueForMember(u.id, 30)).rejects.toMatchObject({ name: "CodeSupersededError", replacedLive: true });
    expect(other.value).toEqual({ changed: true, sent: "pro" });
    expect(used.revoked_at).not.toBeNull();
    expect(open(u.id).map((r) => [r.hint, r.kind])).toEqual([["40", "pro"]]);
    ended(u);
  });

  it("an approval whose code a Pro upgrade at the same moment replaced: what the used code opened still ends, and the request stays approved", async () => {
    await asAdmin();
    const { approveRequest, setMemberPro } = await import("@/lib/members");
    const { u } = leaked("09121110331");
    const req = { id: crypto.randomUUID(), user_id: u.id, business: "Shop", city: "", instagram: "", kind: "retail", note: "", status: "pending", reply: "", created_at: ago(1), decided_at: null };
    fake.table("celin_pro_requests").push(req);
    draws("5930", "6040");
    const other = holdFirstRevoke(() => setMemberPro(u.id, true));
    await expect(approveRequest(req.id, 30)).rejects.toThrow(/^درخواست تأیید شد، اما در همین لحظه کد دیگری برای همین حساب صادر شد/);
    expect(other.value).toEqual({ changed: true, sent: "pro" });
    expect(req.status).toBe("approved");
    expect(open(u.id).map((r) => [r.hint, r.kind])).toEqual([["40", "pro"]]);
    ended(u);
  });

  it("Pro, then «برداشتن Pro»: the carried use is no membership — no prices until the code is entered, for a lapsed member either — and «کد تازه» still ends what the used code opened", async () => {
    await asAdmin();
    const { issueForMember, listMembers, setMemberPro } = await import("@/lib/members");
    const { u } = leaked("09121110334");
    expect(await pro.proStatus(u.id)).toMatchObject({ active: true, level: "member" });
    draws("5930", "6040");
    await setMemberPro(u.id, true);
    expect(await setMemberPro(u.id, false)).toEqual({ changed: true, left: "issued" });
    // the Pro code now works as a membership code — once entered: the session the used code opened (never the Pro
    // code) sees no prices, and the panel shows no membership
    expect(await pro.proStatus(u.id)).toMatchObject({ active: false, level: null, issued: true, expiresAt: null });
    expect((await listMembers())!.find((m) => m.id === u.id)).toMatchObject({ level: null, pro: { state: "issued", carried: true } });
    stillOpen(u);
    expect(await issueForMember(u.id, 30)).toMatchObject({ code: "6040", pro: false, ended: true, carried: true, passwordCleared: true });
    ended(u);
    // a member whose code had expired gets no membership back from it either
    fake.columns.celin_users = [...USERS_COLS, "pro_at", "pro_by", "pro_off_at"];
    const v = member("09121110335", { pro_at: null, pro_by: "", pro_off_at: null });
    stored("3456", { user_id: v.id, redeemed_at: ago(60), last_used_at: ago(40), expires_at: ago(5), created_at: ago(90) });
    expect(await pro.proStatus(v.id)).toMatchObject({ active: false, level: null });
    draws("7150");
    await setMemberPro(v.id, true);
    await setMemberPro(v.id, false);
    expect(await pro.proStatus(v.id)).toMatchObject({ active: false, level: null, issued: true });
    // entering the code is what makes it a membership
    const { enterCode } = await import("@/app/actions/account");
    expect(await enterCode({ code: "7150", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
    expect(await pro.proStatus(v.id)).toMatchObject({ active: true, level: "member", expiresAt: null });
    expect(pro.carriedUse(open(v.id)[0] as { redeemed_at: string; last_used_at: string; created_at: string })).toBe(false);
  });

  it("the admin's answers say a replaced or revoked Pro code was not entered, only the code before it", async () => {
    await asAdmin();
    const { setMemberPro } = await import("@/lib/members");
    const { adminIssueCode, adminRevokeCode } = await import("@/app/actions/admin-members");
    const a = leaked("09121110336");
    draws("5930", "6040");
    await setMemberPro(a.u.id, true);
    const issued = await adminIssueCode({ userId: a.u.id });
    expect(issued).toMatchObject({ ok: true, code: "6040" });
    const note = (issued as { note: string }).note;
    expect(note).toContain(" عضو کد قبلی را وارد نکرده بود، اما پیش‌تر با کد پیش از آن وارد شده بود؛ از همه‌ی دستگاه‌ها خارج شد و رمزی که با کد ساخته بود پاک شد.");
    expect(note).not.toContain("که استفاده شده بود");
    ended(a.u);
    const b = leaked("09121110337", "3456");
    draws("7150");
    await setMemberPro(b.u.id, true);
    expect(await adminRevokeCode({ id: open(b.u.id)[0].id })).toEqual({
      ok: true,
      message: "کد باطل شد؛ این حساب Pro است و قیمت عمده را همچنان می‌بیند (برای پایان Pro، «برداشتن Pro»). عضو این کد را وارد نکرده بود، اما پیش‌تر با کد قبلی وارد شده بود؛ از همه‌ی دستگاه‌ها خارج شد و رمزی که با کد ساخته بود پاک شد.",
    });
    ended(b.u);
    // the user page says only what is known: the code was not entered, the member signed in earlier with the one before
    // (not that this sign-in still holds: the member may have signed out since)
    const { readFileSync } = await import("node:fs");
    const path = await import("node:path");
    const page = readFileSync(path.resolve(__dirname, "../src/app/(fa)/admin/(panel)/users/[id]/page.tsx"), "utf8");
    expect(page).toContain('{m.pro.state === "issued" && <Row label="وضعیت">{m.pro.carried ? "عضو این کد را هنوز وارد نکرده است؛ پیش‌تر با کد قبلی وارد شده بود." : "عضو هنوز کد را وارد نکرده است."}</Row>}');
    expect(page).not.toContain("برقرار است");
  });

  it("«باطل کردن» of the used code a Pro upgrade replaced — a page loaded before it, or at that very moment — still ends what it opened, and says so", async () => {
    await asAdmin();
    const { listMembers, revokeMemberCode, setMemberPro } = await import("@/lib/members");
    const { adminRevokeCode } = await import("@/app/actions/admin-members");
    // a page loaded before the upgrade
    const a = leaked("09121110338");
    draws("5930");
    await setMemberPro(a.u.id, true);
    stillOpen(a.u);
    expect(await adminRevokeCode({ id: a.used.id })).toEqual({
      ok: true,
      message: "این کد پیش‌تر جایش را به کد Pro داده بود؛ چون استفاده شده بود، عضو حالا از همه‌ی دستگاه‌ها خارج شد و رمزی که با کد ساخته بود پاک شد. این حساب Pro است و قیمت عمده را همچنان می‌بیند (برای پایان Pro، «برداشتن Pro»).",
    });
    ended(a.u);
    // the use the Pro code carried is over: the panel no longer says the member signed in with the code before
    expect(open(a.u.id).map((r) => [r.hint, r.last_used_at])).toEqual([["30", null]]);
    expect((await listMembers())!.find((m) => m.id === a.u.id)!.pro).toMatchObject({ state: "issued", carried: false });
    // the member had entered the Pro code since (on another device), which overwrote the carried use
    const b = leaked("09121110339", "3456");
    draws("6040");
    await setMemberPro(b.u.id, true);
    h.jar = new FakeJar();
    const { enterCode } = await import("@/app/actions/account");
    expect(await enterCode({ code: "6040", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
    stillOpen(b.u);
    expect(await revokeMemberCode(b.used.id as string)).toEqual({ ended: true, passwordCleared: true, pro: true, active: false, carried: false, already: true });
    ended(b.u);
    // at the very moment of the upgrade: after its revoke of the used code, before it wrote that use onto the Pro code
    const c = leaked("09121110340", "4567");
    draws("7150");
    let revoked: Promise<unknown> | null = null;
    fake.hold = (q) => {
      if (revoked || q.table !== "celin_pro_codes" || q.op !== "select" || q.cols !== "id, created_at, revoked_at") return undefined;
      revoked = revokeMemberCode(c.used.id as string);
      return revoked.then(() => undefined);
    };
    expect(await setMemberPro(c.u.id, true)).toEqual({ changed: true, sent: "pro" });
    expect(await revoked!).toEqual({ ended: true, passwordCleared: true, pro: true, active: false, carried: false, already: true });
    ended(c.u);
  });

  it("«باطل کردن» of a code already replaced in any other way changes nothing, and says so", async () => {
    await asAdmin();
    const { issueForMember } = await import("@/lib/members");
    const { adminRevokeCode } = await import("@/app/actions/admin-members");
    const { u, used } = leaked("09121110341");
    draws("5930");
    expect(await issueForMember(u.id, 30)).toMatchObject({ ended: true, carried: false });
    ended(u);
    expect(await adminRevokeCode({ id: used.id })).toEqual({ ok: true, message: "این کد پیش‌تر باطل شده بود یا جایش را به کد تازه‌تری داده بود؛ چیزی تغییر نکرد." });
    ended(u);
    expect(inbox(u.id).filter((m) => /باطل شد|پایان یافت/.test(m.title_fa))).toEqual([]);
  });

  it("«باطل کردن» of the used code a Pro upgrade replaced changes nothing once that Pro code was replaced or revoked: that signed the member out already, and what the member opened since stays", async () => {
    await asAdmin();
    const { issueForMember, revokeMemberCode, setMemberPro } = await import("@/lib/members");
    const { adminRevokeCode } = await import("@/app/actions/admin-members");
    const { enterCode } = await import("@/app/actions/account");
    const nothing = { ok: true, message: "این کد پیش‌تر باطل شده بود یا جایش را به کد تازه‌تری داده بود؛ چیزی تغییر نکرد." };
    // «کد تازه» of the Pro code (it carried the use): signed out then; the member enters the new code and sets a
    // password from that session; a page loaded before the upgrade then revokes the used code
    const a = leaked("09121110350");
    draws("5930", "6040");
    await setMemberPro(a.u.id, true);
    expect(await issueForMember(a.u.id)).toMatchObject({ code: "6040", ended: true, carried: true });
    ended(a.u);
    h.jar = new FakeJar();
    expect(await enterCode({ code: "6040", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
    Object.assign(a.u, { password_hash: "scrypt$new", password_from_code: true });
    expect(await adminRevokeCode({ id: a.used.id })).toEqual(nothing);
    expect([a.u.session_version, a.u.password_hash, a.u.password_from_code]).toEqual([3, "scrypt$new", true]);
    // the same once the member had entered the Pro code before it was replaced (the entry overwrote the carried use)
    const b = leaked("09121110351", "3456");
    draws("7150", "8260");
    await setMemberPro(b.u.id, true);
    h.jar = new FakeJar();
    expect(await enterCode({ code: "7150", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
    expect(await issueForMember(b.u.id)).toMatchObject({ code: "8260", ended: true, carried: false });
    ended(b.u);
    expect(await revokeMemberCode(b.used.id as string)).toEqual({ ended: false, passwordCleared: false, pro: true, active: false, carried: false, already: true });
    ended(b.u);
    // «باطل کردن» of the Pro code: signed out then; a stale revoke of the used code afterwards changes nothing (twice)
    const c = leaked("09121110352", "4567");
    draws("9370");
    await setMemberPro(c.u.id, true);
    expect(await revokeMemberCode(open(c.u.id)[0].id as string)).toMatchObject({ ended: true, carried: true });
    ended(c.u);
    expect(await adminRevokeCode({ id: c.used.id })).toEqual(nothing);
    expect(await adminRevokeCode({ id: c.used.id })).toEqual(nothing);
    ended(c.u);
  });

  it("«برداشتن Pro» says whether the account still sees members' prices: only with a code the member has entered", async () => {
    await asAdmin();
    const { adminIssueCode, adminRevokeCode, adminSetPro } = await import("@/app/actions/admin-members");
    const { enterCode } = await import("@/app/actions/account");
    // a Pro code that only carries the use of the code before it: no prices until it is entered
    const a = leaked("09121110353");
    draws("5930");
    await adminSetPro({ id: a.u.id, on: true });
    expect(await adminSetPro({ id: a.u.id, on: false })).toEqual({ ok: true, message: "Pro برداشته شد؛ عضو تا کدش را وارد نکند قیمتی نمی‌بیند (کدش کار می‌کند)." });
    expect(await pro.proStatus(a.u.id)).toMatchObject({ active: false, level: null, issued: true });
    // revoking it: no prices were shown with it, the member was signed out (they had signed in with the code before it)
    // and gets the note that the membership has ended
    expect(await adminRevokeCode({ id: open(a.u.id)[0].id })).toEqual({
      ok: true,
      message: "کد باطل شد. عضو این کد را وارد نکرده بود، اما پیش‌تر با کد قبلی وارد شده بود؛ از همه‌ی دستگاه‌ها خارج شد و رمزی که با کد ساخته بود پاک شد.",
    });
    ended(a.u);
    expect(inbox(a.u.id).map((m) => m.title_fa)).toContain("عضویت شما پایان یافت");
    // the member entered the Pro code: members' prices once Pro is taken back
    const b = leaked("09121110354", "3456");
    draws("6040");
    await adminSetPro({ id: b.u.id, on: true });
    h.jar = new FakeJar();
    expect(await enterCode({ code: "6040", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
    expect(await adminSetPro({ id: b.u.id, on: false })).toEqual({ ok: true, message: "Pro برداشته شد؛ این حساب از این پس قیمت اعضا را می‌بیند (کدش کار می‌کند)." });
    expect(await pro.proStatus(b.u.id)).toMatchObject({ active: true, level: "member" });
    expect(await adminRevokeCode({ id: open(b.u.id)[0].id })).toEqual({
      ok: true,
      message: "کد باطل شد؛ قیمت‌ها برای این حساب دیگر نمایش داده نمی‌شود. عضو از همه‌ی دستگاه‌ها خارج شد و رمزی که با این کد ساخته بود پاک شد.",
    });
    // a Pro account with no code left
    const v = member("09121110355", { pro_at: ago(1), pro_by: "admin", pro_off_at: null });
    expect(await adminSetPro({ id: v.id, on: false })).toEqual({ ok: true, message: "Pro برداشته شد؛ این حساب کد معتبری ندارد و قیمتی نمی‌بیند. برای قیمت اعضا، کد تازه صادر کنید." });
    // a membership code never entered: revoking it ends no prices (none were shown with it), and the member gets no note
    draws("7150");
    expect(await adminIssueCode({ userId: v.id, days: 30 })).toMatchObject({ ok: true, code: "7150", pro: false });
    expect(await adminRevokeCode({ id: open(v.id)[0].id })).toEqual({ ok: true, message: "کد باطل شد." });
    expect(inbox(v.id).filter((m) => /پایان یافت/.test(m.title_fa))).toEqual([]);
  });

  it("a Pro account's «کد تازه» dialog names a Pro code and asks no validity (a Pro code never expires)", async () => {
    await asAdmin();
    const { adminIssueCode, adminSetPro } = await import("@/app/actions/admin-members");
    const a = leaked("09121110356");
    draws("5930", "6040");
    await adminSetPro({ id: a.u.id, on: true });
    expect(await adminIssueCode({ userId: a.u.id, days: 30 })).toMatchObject({ ok: true, code: "6040", pro: true });
    expect(open(a.u.id).map((r) => [r.kind, r.expires_at])).toEqual([["pro", null]]);
    const { createElement } = await import("react");
    const { renderToStaticMarkup } = await import("react-dom/server");
    const { CodeDialog, DaysDialog } = await import("@/components/admin/pro-code-dialog");
    const shown = (pro?: boolean) => renderToStaticMarkup(createElement(CodeDialog, { value: { code: "6040", fresh: true, pro }, siteUrl: "https://celin.test", onClose: () => undefined }));
    expect(shown(true)).toContain(">کد Pro صادر شد</h2>");
    expect(shown(false)).toContain(">کد عضویت صادر شد</h2>");
    const ask = (noDays?: boolean) => renderToStaticMarkup(createElement(DaysDialog, { open: true, onClose: () => undefined, title: "t", confirmLabel: "صدور کد", defaultDays: 30, onConfirm: () => undefined, noDays }));
    expect(ask(true)).not.toContain("مدت اعتبار");
    expect(ask(false)).toContain("مدت اعتبار از امروز");
    // the user page tells the button the account is Pro; the button titles and words its dialog by it, and the result
    // dialog follows the action's answer
    const { readFileSync } = await import("node:fs");
    const path = await import("node:path");
    const src = (f: string) => readFileSync(path.resolve(__dirname, "..", f), "utf8");
    expect(src("src/app/(fa)/admin/(panel)/users/[id]/page.tsx")).toContain('pro={m.level === "pro"}');
    const button = src("src/components/admin/pro-actions.tsx").slice(src("src/components/admin/pro-actions.tsx").indexOf("export function IssueCodeButton"));
    expect(button).toContain('title={pro ? "صدور کد Pro" : "صدور کد عضویت"}');
    expect(button).toContain("noDays={pro}");
    expect(button).toContain('{pro ? "کد Pro تازه" : "کد عضویت تازه"} برای');
    expect(button).toContain("fresh: true, pro: r.pro });");
  });

  it("an issue that a Pro upgrade replaces at the same moment ends the carried use it signed out for: the Pro code then says it was not entered, and the next «کد تازه» signs nobody out again", async () => {
    await asAdmin();
    const { issueForMember, listMembers, setMemberPro } = await import("@/lib/members");
    const { u } = leaked("09121110342");
    draws("5930", "6040", "7150");
    // «کد تازه» stores its code; the Pro upgrade runs to its end (it revokes the used code, signs nobody out and carries
    // the use onto its Pro code) before «کد تازه» revokes anything
    const other = holdFirstRevoke(() => setMemberPro(u.id, true));
    await expect(issueForMember(u.id, 30)).rejects.toMatchObject({ name: "CodeSupersededError", replacedLive: true });
    expect(other.value).toEqual({ changed: true, sent: "pro" });
    ended(u);
    expect(open(u.id).map((r) => [r.hint, r.kind, r.last_used_at])).toEqual([["40", "pro", null]]);
    expect((await listMembers())!.find((m) => m.id === u.id)!.pro).toMatchObject({ state: "issued", carried: false });
    expect(await issueForMember(u.id)).toMatchObject({ code: "7150", ended: false });
    ended(u);
  });

  it("«کد تازه» newer than a Pro upgrade that revoked the used code first: «کد تازه» wins and says the member was signed out", async () => {
    await asAdmin();
    const { setMemberPro } = await import("@/lib/members");
    const { adminIssueCode } = await import("@/app/actions/admin-members");
    const { u, used } = leaked("09121110343");
    draws("5930", "6040");
    // makePro stores its Pro code first; «کد تازه» reads the numbers (the used code still open) and stores its own; then
    // makePro revokes the used code, and «کد تازه» revokes what is left (makePro's code, never used)
    let renewal: Promise<unknown> | null = null;
    let atNewerRevoke!: () => void;
    const newerAtRevoke = new Promise<void>((ok) => (atNewerRevoke = ok));
    fake.hold = (q) => {
      if (q.table !== "celin_pro_codes" || q.op !== "update" || !(q.values as Record<string, unknown>)?.revoked_at || !q.trace.some((t) => t.startsWith("or."))) return undefined;
      if (!renewal) {
        renewal = adminIssueCode({ userId: u.id });
        return newerAtRevoke;
      }
      atNewerRevoke();
      return new Promise((ok) => setTimeout(ok, 5));
    };
    expect(await setMemberPro(u.id, true)).toEqual({ changed: true, sent: "pro" });
    const r = (await renewal!) as { ok: boolean; code: string; note: string };
    expect(r).toMatchObject({ ok: true, code: "6040" });
    expect(r.note).toContain(" کد قبلی (که استفاده شده بود) باطل شد و عضو از همه‌ی دستگاه‌ها خارج شد؛ رمزی هم که با آن کد ساخته شده بود پاک شد.");
    expect(used.revoked_at).not.toBeNull();
    // ended by «کد تازه» and once more by the Pro upgrade, which found itself replaced (twice does no harm)
    ended(u, 2);
    expect(open(u.id).map((r) => [r.hint, r.kind])).toEqual([["40", "pro"]]);
  });

  it("an older issue that steps aside just as the newer one takes its row back reopens its own code: the account is not left without one", async () => {
    const u = member("09121110332");
    const old = stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040");
    const box = newerAtReadBack(u);
    hurrySettle();
    const inner = fake.hold;
    const db = fake;
    const own = () => db.table("celin_pro_codes").find((r) => r.user_id === u.id && r.hint === "30");
    let asked!: () => void;
    const askedToStepAside = new Promise<void>((ok) => (asked = ok));
    let looked!: () => void;
    const newerLooked = new Promise<void>((ok) => (looked = ok));
    fake.hold = (q) => {
      if (q.table === "celin_pro_codes") {
        // the older issue revokes its own row (its wait is over, the newer code still open)…
        if (q.op === "update" && (q.values as Record<string, unknown>)?.revoked_at && q.trace.includes("eq.id") && !q.trace.some((t) => t.startsWith("or."))) {
          asked();
          return newerLooked;
        }
        // …while the newer issue, whose revoke failed that very moment, reads the older row still open…
        if (q.op === "select" && q.cols === "id, revoked_at, redeemed_at, last_used_at, created_at" && q.trace.some((t) => t.startsWith("or."))) {
          setTimeout(looked, 0);
          return Promise.resolve();
        }
        // …and takes its own row back only after the older one has revoked its own
        if (q.op === "delete")
          return new Promise<void>((ok) => {
            const wait = () => (own()?.revoked_at !== null ? ok() : setTimeout(wait, 1));
            wait();
          });
      }
      return inner?.(q);
    };
    failRevoke(2, { whenDone: askedToStepAside });
    const r = await pro.issueCode(u.id, { days: 30 });
    expect(r).toMatchObject({ code: "5930", replacedLive: true });
    expect(await box.newer).toMatchObject({ message: "connection lost" });
    expect(open(u.id).map((x) => x.hint)).toEqual(["30"]);
    expect(old.revoked_at).not.toBeNull();
    const { enterCode } = await import("@/app/actions/account");
    expect(await enterCode({ code: "5930", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
  });

  /** the inbox messages of an account, oldest first */
  const inbox = (userId: string) => fake.table("celin_messages").filter((m) => m.user_id === userId) as { title_fa: string; body_fa: string }[];

  it("Pro at the same moment as an approval's membership code: Pro stays (it needs no code), and the code the approval has just shown becomes the Pro code — same number, no expiry", async () => {
    await asAdmin();
    fake.columns.celin_users = [...USERS_COLS, "pro_at", "pro_by", "pro_off_at"];
    const { approveRequest, setMemberPro } = await import("@/lib/members");
    fake.table("celin_settings").push({ key: "sms", value: { provider: "smsir", onCode: true } });
    const u = member("09121110313", { pro_at: null, pro_by: "", pro_off_at: null });
    stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    const req = { id: crypto.randomUUID(), user_id: u.id, business: "Shop", city: "", instagram: "", kind: "retail", note: "", status: "pending", reply: "", created_at: ago(1), decided_at: null };
    fake.table("celin_pro_requests").push(req);
    draws("5930", "6040", "7150");
    const other = holdFirstRevoke(() => approveRequest(req.id, 30));
    expect(await setMemberPro(u.id, true)).toEqual({ changed: true, sent: "pro" });
    // the approval answered with its code (shown in its dialog and sent): it keeps working, now as the Pro code —
    // never revoked a moment later by a Pro code issued once more
    expect(other.value).toMatchObject({ code: "6040" });
    expect(req.status).toBe("approved");
    expect((u as Record<string, unknown>).pro_at).not.toBeNull();
    const live = open(u.id);
    expect(live.map((r) => [r.hint, r.kind, r.expires_at])).toEqual([["40", "pro", null]]);
    expect(fake.table("celin_pro_codes").some((r) => r.hint === "50")).toBe(false);
    const msg = inbox(u.id).find((m) => m.title_fa === "حساب شما Pro شد")!;
    expect(msg.body_fa).toContain(`کد Pro شما: {{pro-code:${live[0].id}}}\nاین همان کدی است که همین الان برایتان فرستاده شد و از این پس کد Pro شماست؛`);
    expect(msg.body_fa).not.toContain("کد عضویت قبلی دیگر کار نمی‌کند");
    expect(h.sms.filter((t) => t.startsWith("سلین | حساب شما Pro شد."))).toEqual([expect.stringMatching(/^سلین \| حساب شما Pro شد\. کد Pro شما: \u200e6040\n\S+\/account\/pro$/)]);
    const { enterCode } = await import("@/app/actions/account");
    expect(await enterCode({ code: "6040", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
  });

  it("Pro at the same moment as «کد تازه» of a membership code: the code that «کد تازه» has just shown keeps working, as the Pro code", async () => {
    await asAdmin();
    fake.columns.celin_users = [...USERS_COLS, "pro_at", "pro_by", "pro_off_at"];
    const { issueForMember, setMemberPro } = await import("@/lib/members");
    const u = member("09121110333", { pro_at: null, pro_by: "", pro_off_at: null });
    stored("2345", { user_id: u.id, created_at: ago(30) });
    draws("5930", "6040", "7150");
    // makePro stores its code; «کد تازه», which began before the account was Pro, runs to its end first
    let other: Promise<{ code: string; pro: boolean }> | null = null;
    fake.hold = (q) => {
      if (other || q.table !== "celin_pro_codes" || q.op !== "update" || !(q.values as Record<string, unknown>)?.revoked_at) return undefined;
      (u as Record<string, unknown>).pro_at = null;
      other = issueForMember(u.id, 30);
      return other.then(() => void ((u as Record<string, unknown>).pro_at = new Date().toISOString()));
    };
    expect(await setMemberPro(u.id, true)).toEqual({ changed: true, sent: "pro" });
    expect(await other!).toMatchObject({ code: "6040", pro: false });
    expect(open(u.id).map((r) => [r.hint, r.kind, r.expires_at])).toEqual([["40", "pro", null]]);
  });

  it("Pro at the same moment as a code that is revoked straight after: Pro stays, and still gets its Pro code", async () => {
    await asAdmin();
    fake.columns.celin_users = [...USERS_COLS, "pro_at", "pro_by", "pro_off_at"];
    const { issueForMember, setMemberPro } = await import("@/lib/members");
    const u = member("09121110317", { pro_at: null, pro_by: "", pro_off_at: null });
    stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040", "7150");
    const other = holdFirstRevoke(async () => {
      const r = await issueForMember(u.id, 30);
      for (const row of open(u.id)) row.revoked_at = new Date().toISOString();
      return r;
    });
    expect(await setMemberPro(u.id, true)).toEqual({ changed: true, sent: "pro" });
    expect(other.value).toMatchObject({ code: "6040" });
    expect((u as Record<string, unknown>).pro_at).not.toBeNull();
    expect(open(u.id).map((r) => [r.hint, r.kind, r.expires_at])).toEqual([["50", "pro", null]]);
  });

  it("when no Pro code can be had (the shown code cannot become one, or one issued once more fails): Pro stays, the message goes with the member's current code (or none), and the admin is told no Pro code was issued", async () => {
    await asAdmin();
    fake.columns.celin_users = [...USERS_COLS, "pro_at", "pro_by", "pro_off_at"];
    const { adminSetPro } = await import("@/app/actions/admin-members");
    const { approveRequest } = await import("@/lib/members");
    fake.table("celin_settings").push({ key: "sms", value: { provider: "smsir", onCode: true } });
    /** the second insert of a Pro code from now on fails (the database is having a moment) */
    const from = fake.from.bind(fake);
    const failProInserts = () => {
      let pros = 0;
      fake.from = ((name: string) => {
        const q = from(name);
        if (name !== "celin_pro_codes") return q;
        const insert = q.insert.bind(q);
        q.insert = ((v: Record<string, unknown>) => {
          if (v.kind !== "pro" || ++pros !== 2) return insert(v);
          const failing: Record<string, unknown> = new Proxy({}, { get: (_, k) => (k === "single" ? async () => ({ data: null, error: { message: "server closed the connection" } }) : () => failing) });
          return failing as never;
        }) as typeof q.insert;
        return q;
      }) as typeof fake.from;
    };
    // with the approval's membership code, which cannot be made the Pro code either (the database is having a moment)
    const u = member("09121110324", { pro_at: null, pro_by: "", pro_off_at: null });
    stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    const req = { id: crypto.randomUUID(), user_id: u.id, business: "Shop", city: "", instagram: "", kind: "retail", note: "", status: "pending", reply: "", created_at: ago(1), decided_at: null };
    fake.table("celin_pro_requests").push(req);
    draws("5930", "6040", "7150");
    holdFirstRevoke(() => approveRequest(req.id, 30));
    const keep = fake.from.bind(fake);
    fake.from = ((name: string) => {
      const q = keep(name);
      if (name !== "celin_pro_codes") return q;
      const update = q.update.bind(q);
      q.update = ((v: Record<string, unknown>) => {
        if (v.kind !== "pro") return update(v);
        const failing: Record<string, unknown> = new Proxy({}, { get: (_, k) => (k === "select" ? async () => ({ data: null, error: { message: "server closed the connection" } }) : () => failing) });
        return failing as never;
      }) as typeof q.update;
      return q;
    }) as typeof fake.from;
    const r = await adminSetPro({ id: u.id, on: true });
    expect(r).toEqual({ ok: true, message: "حساب Pro شد، اما کد Pro صادر نشد؛ پیام Pro با کد فعلی عضو فرستاده شد. برای کد Pro، کد تازه صادر کنید." });
    expect((u as Record<string, unknown>).pro_at).not.toBeNull();
    const live = open(u.id);
    expect(live.map((x) => x.hint)).toEqual(["40"]);
    expect(inbox(u.id).find((m) => m.title_fa === "حساب شما Pro شد")!.body_fa).toContain(`کد شما: {{pro-code:${live[0].id}}}`);
    // with no open code at all: the Pro code issued once more fails
    fake.from = keep;
    const v = member("09121110325", { pro_at: null, pro_by: "", pro_off_at: null });
    stored("3456", { user_id: v.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("8260", "9370", "4180");
    holdFirstRevoke(async () => {
      const x = await pro.issueCode(v.id, { days: 30 });
      for (const row of open(v.id)) row.revoked_at = new Date().toISOString();
      return x;
    });
    failProInserts();
    expect(await adminSetPro({ id: v.id, on: true })).toEqual({ ok: true, message: "حساب Pro شد، اما کد Pro صادر نشد و عضو کد فعالی ندارد؛ برای کد Pro، کد تازه صادر کنید." });
    expect((v as Record<string, unknown>).pro_at).not.toBeNull();
    expect(open(v.id)).toEqual([]);
    expect(inbox(v.id).find((m) => m.title_fa === "حساب شما Pro شد")!.body_fa).not.toMatch(/\{\{pro-code|کد (Pro )?شما/);
    // a text message carries a code: none goes out without one
    expect(h.sms.filter((t) => t.startsWith("سلین | حساب شما Pro شد"))).toHaveLength(1);
  });

  it("the panel's «صدور کد» and «تأیید» that another issue replaced answer `superseded` and draw the page again (their dialog closes for a page-level notice)", async () => {
    await asAdmin();
    const { adminApproveRequest, adminIssueCode } = await import("@/app/actions/admin-members");
    const { issueForMember } = await import("@/lib/members");
    const u = member("09121110318");
    stored("2345", { user_id: u.id, redeemed_at: ago(3), created_at: ago(30) });
    draws("5930", "6040");
    holdFirstRevoke(() => issueForMember(u.id, 30));
    const issued = await adminIssueCode({ userId: u.id, days: 30 });
    expect(issued).toEqual({ ok: false, superseded: true, error: "در همین لحظه کد دیگری برای همین حساب صادر شد و جای این کد را گرفت؛ همان کد معتبر است و این یکی فرستاده نشد." });
    expect(h.refreshes).toBe(1);
    const req = { id: crypto.randomUUID(), user_id: u.id, business: "Shop", city: "", instagram: "", kind: "retail", note: "", status: "pending", reply: "", created_at: ago(1), decided_at: null };
    fake.table("celin_pro_requests").push(req);
    draws("7150", "8260");
    holdFirstRevoke(() => issueForMember(u.id, 30));
    expect(await adminApproveRequest({ id: req.id, days: 30 })).toEqual({ ok: false, superseded: true, error: "درخواست تأیید شد، اما در همین لحظه کد دیگری برای همین حساب صادر شد و همان کد معتبر است؛ کد این تأیید فرستاده نشد." });
    expect(h.refreshes).toBe(2);
    expect(req.status).toBe("approved");
    // any other failure is a plain error, with nothing drawn again
    expect(await adminIssueCode({ userId: crypto.randomUUID(), days: 30 })).toEqual({ ok: false, error: "حساب پیدا نشد." });
    expect(h.refreshes).toBe(2);
  });

  it("the panel's issuing dialogs show an error inside the dialog, and for a replaced code close and say so at page level, with no button to issue again", async () => {
    const { readFileSync } = await import("node:fs");
    const path = await import("node:path");
    const src = (f: string) => readFileSync(path.resolve(__dirname, "..", f), "utf8");
    const actions = src("src/components/admin/pro-actions.tsx");
    const dialogs = src("src/components/admin/pro-code-dialog.tsx");
    const toasts = src("src/components/admin/toast.tsx");
    // «تأیید و صدور کد» and «صدور کد»: no toast for an error (it would sit under the dialog's backdrop), the dialog shows it
    for (const action of ["adminApproveRequest", "adminIssueCode"]) {
      const at = actions.indexOf(`run(() => ${action}(`);
      const call = actions.slice(at, actions.indexOf("onError: failed,", at) + 16);
      expect(call).toContain("inline: true,");
      expect(call).toMatch(/onError: failed,$/);
      expect(call.split("run(").length).toBe(2);
    }
    expect(actions.match(/error=\{error\}/g)).toHaveLength(2);
    const hook = actions.slice(actions.indexOf("function useDialogError"), actions.indexOf("export function ApproveRequestButton"));
    expect(hook).toMatch(/if \(r\?\.superseded\) \{\s+close\(\);\s+superseded\(text\);\s+\} else setError\(text\);/);
    // the page-level notice: its title, the action's text, and only «بستن»
    const notice = dialogs.slice(dialogs.indexOf("function SupersededDialog"), dialogs.indexOf("/**", dialogs.indexOf("function SupersededDialog")));
    expect(notice).toContain('title="کد دیگری همین الان صادر شد"');
    expect(notice.match(/<Button\b/g)).toHaveLength(1);
    expect(notice).toContain("بستن");
    const days = dialogs.slice(dialogs.indexOf("export function DaysDialog"));
    expect(days.indexOf("{error && (")).toBeGreaterThan(-1);
    expect(days.indexOf("{error && (")).toBeLessThan(days.indexOf("{confirmLabel}"));
    // the messages are drawn above an open modal dialog: a manual popover, shown again when one arrives while a dialog
    // is open; it is open from the start, so its live region is there before the first message (screen readers read it)
    expect(toasts).toContain('popover="manual"');
    expect(toasts).toContain('if (added && el.matches(":popover-open") && document.querySelector("dialog:modal")) el.hidePopover();');
    expect(toasts).toContain('if (!el.matches(":popover-open")) el.showPopover();');
    expect(toasts).not.toMatch(/items\.length && !el\.matches/);
    expect(toasts).toContain("if (!opts.inline) toast(false, r.error);");
    // and never on an open dialog's buttons: at the top of the screen when there is no room under the dialog's box (a
    // phone), decided before the browser paints
    expect(toasts).toContain("return window.innerHeight - box.bottom < el.offsetHeight + FOOT_GAP;");
    expect(toasts).toContain("if (added) setTop(overDialogFoot(el));");
    expect(toasts).toContain('${top ? "top-2 bottom-auto" : "top-auto bottom-5"}');
    expect(toasts).toMatch(/useLayoutEffect\(\(\) => \{\s+const el = ref\.current;/);
  });

  it("a new account whose code is issued twice at once: it is created, and the newer code is its code", async () => {
    await asAdmin();
    const { createMember, issueForMember } = await import("@/lib/members");
    draws("5930", "6040");
    const other = holdFirstRevoke(() => issueForMember(fake.table("celin_users").find((r) => r.phone === "09121110314")!.id as string, 30));
    const r = await createMember({ name: "QA", phone: "09121110314", issue: true, days: 30 });
    expect(r).toMatchObject({ code: null, delivered: null, superseded: true });
    expect(other.value).toMatchObject({ code: "6040" });
    expect(open(r.id).map((x) => x.hint)).toEqual(["40"]);
  });
});

describe("a deleted account's numbers", () => {
  const { issueCode, codeHashes } = pro;
  const me = "00000000-0000-4000-8000-000000000003";
  type Tomb = { h: string; g?: string; at: string };
  const tombs = () => ((fake.table("celin_settings").find((r) => r.key === "retired_codes")?.value as { list: Tomb[] } | undefined)?.list ?? []);

  /** An account with the codes it may have had, then deleted by the admin (its rows go with it: on delete cascade). */
  async function deletedAccount(phone: string) {
    await asAdmin();
    const { deleteMember } = await import("@/lib/members");
    const gone = member(phone);
    const rows = {
      working: stored("4827", { user_id: gone.id, redeemed_at: ago(3), created_at: ago(20) }),
      revoked: stored("1111 2222 3333", { user_id: gone.id, revoked_at: ago(30), created_at: ago(90) }),
      expired: stored("6000", { user_id: gone.id, expires_at: ago(20), created_at: ago(400) }),
      retired: stored("7000", { user_id: gone.id, revoked_at: ago(400), created_at: ago(800) }),
    };
    await deleteMember(gone.id);
    expect(fake.table("celin_users").some((u) => u.id === gone.id)).toBe(false);
    expect(fake.table("celin_pro_codes").filter((r) => r.user_id === gone.id)).toHaveLength(0);
    return rows;
  }

  it.each([
    ["before", false],
    ["after", true],
  ])("%s the SQL file: a number its holder may still type goes to nobody else for a year", async (_, after) => {
    uniqueHashes(after);
    await deletedAccount("09121110240");
    draws("4827", "1111", "6000", "7000");
    expect((await issueCode(me)).code).toBe("7000");
  });

  it("keeps a tombstone per such code: its hash, an older code's first group, and when it was retired", async () => {
    const before = Date.now();
    const rows = await deletedAccount("09121110241");
    const list = tombs();
    expect(list).toHaveLength(3);
    expect(list.find((t) => t.h === rows.working.code_hash)).toEqual({ h: rows.working.code_hash, at: expect.any(String) });
    expect(Date.parse(list.find((t) => t.h === rows.working.code_hash)!.at)).toBeGreaterThanOrEqual(before);
    expect(list.find((t) => t.h === rows.revoked.code_hash)).toEqual({ h: rows.revoked.code_hash, g: codeHashes("1111")[0], at: rows.revoked.revoked_at });
    expect(list.find((t) => t.h === rows.expired.code_hash)).toMatchObject({ at: expect.any(String) });
    expect(list.some((t) => t.h === rows.retired.code_hash)).toBe(false);
  });

  it("a tombstone older than a year blocks nothing and is pruned at the next write; a younger one still blocks", async () => {
    fake.table("celin_settings").push({
      key: "retired_codes",
      value: {
        list: [
          { h: codeHashes("4827")[0], at: ago(400) },
          { h: codeHashes("5555 6666 7777")[0], g: codeHashes("5555")[0], at: ago(400) },
          { h: codeHashes("8888")[0], at: ago(300) },
          { h: codeHashes("9999 1111 2222")[0], g: codeHashes("9999")[0], at: ago(300) },
        ],
      },
      updated_at: ago(300),
    });
    draws("8888", "9999", "4827");
    expect((await issueCode(me)).code).toBe("4827");
    draws("5555");
    expect((await issueCode("00000000-0000-4000-8000-000000000004")).code).toBe("5555");
    // the next write (another account deleted) drops what no longer blocks
    await asAdmin();
    const { deleteMember } = await import("@/lib/members");
    const gone = member("09121110242");
    const its = stored("2345", { user_id: gone.id });
    await deleteMember(gone.id);
    const hashes = tombs().map((t) => t.h);
    expect(hashes).toContain(its.code_hash);
    expect(hashes).not.toContain(codeHashes("4827")[0]);
    expect(hashes).not.toContain(codeHashes("5555 6666 7777")[0]);
    expect(hashes).toContain(codeHashes("8888")[0]);
    expect(hashes).toContain(codeHashes("9999 1111 2222")[0]);
  });

  it("two accounts deleted at the same moment both keep their tombstones", async () => {
    fake.uniques.celin_settings = [{ name: "celin_settings_pkey", cols: ["key"] }];
    await asAdmin();
    const { deleteMember } = await import("@/lib/members");
    const a = member("09121110243");
    const b = member("09121110244");
    const ra = stored("2345", { user_id: a.id });
    const rb = stored("3456", { user_id: b.id });
    await Promise.all([deleteMember(a.id), deleteMember(b.id)]);
    expect(tombs().map((t) => t.h).sort()).toEqual([ra.code_hash, rb.code_hash].sort());
    // and once the list exists, two more at once (each writes only over the version it read)
    const c2 = member("09121110245");
    const d2 = member("09121110246");
    const rc = stored("4567", { user_id: c2.id });
    const rd = stored("5678", { user_id: d2.id });
    await Promise.all([deleteMember(c2.id), deleteMember(d2.id)]);
    expect(tombs().map((t) => t.h).sort()).toEqual([ra.code_hash, rb.code_hash, rc.code_hash, rd.code_hash].sort());
    expect(fake.table("celin_settings").filter((r) => r.key === "retired_codes")).toHaveLength(1);
  });

  it("a code issued while its account is being deleted keeps its number from the next member too", async () => {
    await asAdmin();
    const { deleteMember } = await import("@/lib/members");
    const gone = member("09121110247");
    stored("2345", { user_id: gone.id, redeemed_at: ago(3) });
    let late: ReturnType<typeof stored> | null = null;
    fake.hold = (q) => {
      // the first delete deleteMember makes: another admin's issue for the account lands just before it
      if (late || q.op !== "delete" || !["celin_pro_codes", "celin_users"].includes(q.table)) return undefined;
      late = stored("3579", { user_id: gone.id });
      return Promise.resolve();
    };
    await deleteMember(gone.id);
    expect(late).not.toBeNull();
    expect(tombs().map((t) => t.h)).toContain(late!.code_hash);
    draws("3579", "6789");
    expect((await issueCode(me)).code).toBe("6789");
  });

  it("reads an older code's first group from a tombstone the database wrote (its encrypted code; the database cannot hash)", async () => {
    fake.table("celin_settings").push({
      key: "retired_codes",
      value: { list: [{ h: codeHashes("1234 5678 9012")[0], at: ago(2), e: encrypt("1234 5678 9012") }, { h: codeHashes("2345")[0], at: ago(2) }] },
      updated_at: ago(2),
    });
    draws("1234", "2345", "6789");
    expect((await issueCode(me)).code).toBe("6789");
  });

  it("is read straight from the database, not from the cached settings", async () => {
    const { readFileSync } = await import("node:fs");
    const path = await import("node:path");
    const src = readFileSync(path.resolve(__dirname, "../src/lib/pro.ts"), "utf8");
    expect(src).toMatch(/\.from\("celin_settings"\)\.select\("value, updated_at"\)\.eq\("key", RETIRED_KEY\);\n\s+const \{ data, error \} = await \(signal \? q\.abortSignal\(signal\) : q\)\.maybeSingle\(\);/);
    expect(src).not.toMatch(/getSettings/);
  });
});

describe("what an issue reads of the numbers is one consistent picture", () => {
  /** Holds issueCode's read of the open codes (the first of its reads of the numbers) until `then` has run. */
  function holdOpenRead(then: () => Promise<unknown>) {
    let armed = true;
    fake.hold = (q) => {
      const openRead = q.table === "celin_pro_codes" && q.op === "select" && q.cols.includes("code_hash") && q.trace.includes("is.revoked_at.null") && !q.trace.some((t) => t.startsWith("lt.") || t === "eq.user_id");
      if (!armed || !openRead) return undefined;
      armed = false;
      return then();
    };
  }

  it.each([
    ["before", false],
    ["after", true],
  ])("%s the SQL file: an account deleted while the numbers are read keeps its number from the next member", async (_, after) => {
    uniqueHashes(after);
    await asAdmin();
    const { deleteMember } = await import("@/lib/members");
    const gone = member("09121110320");
    stored("2345", { user_id: gone.id, redeemed_at: ago(3) });
    holdOpenRead(() => deleteMember(gone.id));
    draws("2345", "6789");
    expect((await pro.issueCode(member("09121110321").id)).code).toBe("6789");
  });

  it("after the SQL file: a code revoked while the numbers are read keeps its number from the next member", async () => {
    uniqueHashes(true);
    await asAdmin();
    const { revokeMemberCode } = await import("@/lib/members");
    const x = member("09121110322");
    const its = stored("3456", { user_id: x.id, redeemed_at: ago(3) });
    holdOpenRead(() => revokeMemberCode(its.id));
    draws("3456", "6789");
    expect((await pro.issueCode(member("09121110323").id)).code).toBe("6789");
    expect(its.revoked_at).not.toBeNull();
  });

  it("after the SQL file: a number issued and revoked for someone else between the reads and the insert is taken back, and the next one is issued", async () => {
    uniqueHashes(true);
    const y = member("09121110324");
    const z = member("09121110325");
    let armed = true;
    fake.hold = (q) => {
      if (!armed || q.table !== "celin_pro_codes" || q.op !== "insert") return undefined;
      armed = false;
      // another admin issued 4567 to z and replaced it a moment later: whoever holds it may still type it
      stored("4567", { user_id: z.id, redeemed_at: ago(0), revoked_at: new Date().toISOString() });
      return Promise.resolve();
    };
    draws("4567", "6789");
    expect((await pro.issueCode(y.id)).code).toBe("6789");
    expect(fake.table("celin_pro_codes").filter((r) => r.user_id === y.id).map((r) => r.hint)).toEqual(["89"]);
  });
});

describe("codes that expired more than a year ago", () => {
  const { codeState, issueCode, proStatus } = pro;
  const me = "00000000-0000-4000-8000-000000000005";

  it("read as expired, not revoked, once retired at their expiry (compared as times)", () => {
    const now = Date.parse("2026-10-23T12:00:00Z");
    expect(codeState({ revoked_at: "2025-01-01T00:00:00Z", expires_at: "2025-01-01T00:00:00.000+00:00", redeemed_at: "2024-01-01T00:00:00Z" }, now)).toBe("expired");
    expect(codeState({ revoked_at: "2025-01-01T03:30:00+03:30", expires_at: "2025-01-01T00:00:00Z", redeemed_at: null }, now)).toBe("expired");
    expect(codeState({ revoked_at: "2025-01-01T00:00:00.001Z", expires_at: "2025-01-01T00:00:00Z", redeemed_at: null }, now)).toBe("revoked");
    expect(codeState({ revoked_at: "2025-01-01T00:00:00Z", expires_at: null, redeemed_at: null }, now)).toBe("revoked");
  });

  it("issueCode retires them first, so their numbers (and an older code's first group) are free again", async () => {
    uniqueHashes(true);
    const a = member("09121110250");
    const old = stored("4827", { user_id: a.id, redeemed_at: ago(760), expires_at: ago(400), created_at: ago(765) });
    const legacy = stored("1111 2222 3333", { expires_at: ago(366), created_at: ago(731) });
    const recent = stored("2222", { expires_at: ago(300), created_at: ago(665) });
    draws("2222", "4827");
    expect((await issueCode(me)).code).toBe("4827");
    expect(old.revoked_at).toBe(old.expires_at);
    expect(legacy.revoked_at).toBe(legacy.expires_at);
    expect(recent.revoked_at).toBeNull();
    expect(codeState(old as never)).toBe("expired");
    expect(await proStatus(a.id)).toMatchObject({ active: false, ended: { reason: "expired", at: old.expires_at } });
    draws("1111");
    expect((await issueCode("00000000-0000-4000-8000-000000000006")).code).toBe("1111");
  });

  it("the admin's lists show them as expired, with nothing to extend or revoke", async () => {
    await asAdmin();
    const { listCodes, listMembers, extendMemberCode } = await import("@/lib/members");
    const a = member("09121110251");
    const old = stored("4827", { user_id: a.id, redeemed_at: ago(760), expires_at: ago(400), created_at: ago(765) });
    draws("5930");
    await issueCode(me);
    expect((await listCodes())!.find((c) => c.id === old.id)).toMatchObject({ state: "expired" });
    expect((await listMembers())!.find((m) => m.id === a.id)!.pro).toEqual({ state: "expired", expires_at: old.expires_at, code_id: null, hint: "27", carried: false });
    await expect(extendMemberCode(old.id, 30)).rejects.toThrow("کد تازه صادر کنید");
  });
});

describe("findCode, when rows share a hash", () => {
  const { findCode, pickCodeRow } = pro;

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
  const RATE = "Too many attempts — please try again in a few minutes.";
  /** the daily limit of one address: it lasts until its day ends, so it promises no minutes and points to the password */
  const IP_DAY = "Too many codes were entered from this connection today. Please try again later, or sign in with your number and password if you have one.";
  /** the answer is not one of the per-address or per-minute refusals */
  const notLimited = (r: Awaited<ReturnType<typeof enterCode>>) => r.ok || (r.error !== RATE && r.error !== IP_DAY);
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

  it("the first group of an older working code opens nothing: it answers «keep typing», with no error, and the full code signs in", async () => {
    const { readSession } = await import("@/lib/auth");
    const b = member("09121110203");
    stored("1111 2222 3333", { user_id: b.id });
    expect(await enterCode({ code: "1111", lang: "fa" })).toEqual({ ok: false, more: true });
    expect((h.jar as FakeJar).get("celin_session")).toBeUndefined();
    // not a failed attempt (the member is typing their older code), but it is one of the address's tries
    expect(failedThisHour()).toBe(0);
    expect(fake.table("celin_rate_limits").find((r) => String(r.key).startsWith("code:") && r.key !== "code:global")?.count).toBe(1);
    expect(await enterCode({ code: "1111 2222 3333", lang: "fa" })).toMatchObject({ ok: true, signedIn: true });
    expect(readSession((h.jar as FakeJar).get("celin_session")!.value)).toMatchObject({ id: b.id });
  });

  it("the first group of an older code that is revoked answers like an unknown code (and counts as a failed try)", async () => {
    const bad = await enterCode({ code: "9999", lang: "fa" });
    expect(bad).toEqual({ ok: false, error: "این کد معتبر نیست. کد را همان‌طور که دریافت کرده‌اید وارد کنید.", field: "code" });
    stored("1111 2222 3333", { user_id: member("09121110204").id, revoked_at: ago(2) });
    expect(await enterCode({ code: "1111", lang: "fa" })).toEqual(bad);
    expect(failedThisHour()).toBe(2);
  });

  it("the first group of an older code that has expired asks for the rest too; its 12 digits then say it has expired", async () => {
    stored("2222 3333 4444", { user_id: member("09121110205").id, expires_at: ago(2), redeemed_at: ago(40) });
    expect(await enterCode({ code: "2222", lang: "fa" })).toEqual({ ok: false, more: true });
    expect(failedThisHour()).toBe(0);
    expect(await enterCode({ code: "2222 3333 4444", lang: "fa" })).toEqual({ ok: false, error: "اعتبار این کد به پایان رسیده است؛ برای تمدید با فروشگاه تماس بگیرید.", field: "code" });
    expect(failedThisHour()).toBe(1);
    // one retired a year after its expiry is no one's any more: an unknown code
    const at = ago(400);
    stored("3333 4444 5555", { user_id: member("09121110215").id, expires_at: at, revoked_at: at });
    expect(await enterCode({ code: "3333", lang: "fa" })).toMatchObject({ ok: false, field: "code" });
  });

  it("signed out: a revoked code, an admin's code and a disabled account's code answer exactly like an unknown one; an expired code says so", async () => {
    const bad = await enterCode({ code: "9999", lang: "en" });
    expect(bad).toEqual({ ok: false, error: "This code is not valid. Enter the code exactly as you received it.", field: "code" });
    stored("1111", { user_id: member("09121110206").id, revoked_at: ago(3), redeemed_at: ago(9) });
    stored("2222", { user_id: member("09121110207", { role: "admin", password_hash: "scrypt$x" }).id, redeemed_at: ago(9) });
    stored("3333", { user_id: member("09121110208", { disabled: true }).id, redeemed_at: ago(9) });
    stored("4444", { user_id: member("09121110209").id, expires_at: ago(1) });
    for (const code of ["1111", "2222", "3333"]) expect(await enterCode({ code, lang: "en" })).toEqual(bad);
    expect(await enterCode({ code: "4444", lang: "en" })).toEqual({ ok: false, error: "This code has expired — contact the store to renew it.", field: "code" });
    expect((h.jar as FakeJar).get("celin_session")).toBeUndefined();
    // every one of them is a failed attempt
    expect(failedThisHour()).toBe(5);
  });

  it("signed in: another account's code answers like an unknown one and leaves no mark on that code", async () => {
    const { sessionValue } = await import("@/lib/auth");
    const me = member("09121110210");
    const other = stored("5555", { user_id: member("09121110211").id });
    (h.jar as FakeJar).set("celin_session", sessionValue(me.id, 0, Date.now(), "pw"));
    const bad = { ok: false, error: "این کد معتبر نیست. کد را همان‌طور که دریافت کرده‌اید وارد کنید.", field: "code" };
    expect(await enterCode({ code: "5555", lang: "fa" })).toEqual(bad);
    expect(await enterCode({ code: "9999", lang: "fa" })).toEqual(bad);
    expect(other).toMatchObject({ redeemed_at: null, last_used_at: null });
    expect(failedThisHour()).toBe(2);
  });

  it("allows 10 tries in 15 minutes and 30 a day from one address", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2026-12-15T08:00:00Z"));
    // the first group of an older working code: every try is checked, none is a failed attempt (that budget is tested below)
    stored("1000 2000 3000");
    const tries = async (n: number) => {
      const out: boolean[] = [];
      for (let i = 0; i < n; i++) out.push(notLimited(await enterCode({ code: "1000", lang: "en" })));
      return out;
    };
    expect(await tries(10)).toEqual(Array(10).fill(true));
    // the 15-minute limit keeps its «a few minutes»
    expect(await enterCode({ code: "1000", lang: "en" })).toEqual({ ok: false, error: RATE });
    for (let w = 1; w <= 2; w++) {
      vi.setSystemTime(new Date(Date.parse("2026-12-15T08:00:00Z") + w * 16 * 60_000));
      expect((await tries(10)).every(Boolean)).toBe(true);
    }
    // a fourth quarter-hour: the 15-minute window is new, but 30 tries were made today — and the answer says so
    vi.setSystemTime(new Date(Date.parse("2026-12-15T08:00:00Z") + 3 * 16 * 60_000));
    expect(await tries(1)).toEqual([false]);
    expect(await enterCode({ code: "1000", lang: "en" })).toEqual({ ok: false, error: IP_DAY });
    expect(await enterCode({ code: "1000", lang: "fa" })).toEqual({ ok: false, error: "از این اینترنت امروز بیش از حد کد وارد شده است؛ بعداً دوباره امتحان کنید، یا اگر رمز عبور دارید با شماره و رمز وارد شوید." });
    // and so on every try for the rest of that day — also past ten in one quarter hour: a try the day refuses never
    // reaches the 15-minute window, which would promise «a few minutes» again
    const quarter = () => ({ ...fake.table("celin_rate_limits").find((r) => String(r.key).startsWith("code:") && r.key !== "code:global") });
    const before = quarter();
    for (let i = 0; i < 12; i++) expect(await enterCode({ code: "1000", lang: "en" })).toEqual({ ok: false, error: IP_DAY });
    expect(quarter()).toEqual(before);
    vi.setSystemTime(new Date(Date.parse("2026-12-15T08:00:00Z") + 3 * 16 * 60_000 + 20 * 60_000));
    expect(await enterCode({ code: "1000", lang: "en" })).toEqual({ ok: false, error: IP_DAY });
    // another address still may
    h.headers = { "x-forwarded-for": "198.51.100.8" };
    expect(await tries(1)).toEqual([true]);
    // the next day this one may again
    h.headers = { "x-forwarded-for": "198.51.100.7" };
    vi.setSystemTime(new Date("2026-12-16T09:00:00Z"));
    expect(await tries(1)).toEqual([true]);
  });

  it("the address's daily answer does not tell a member who is signed in to sign in", async () => {
    const { sessionValue } = await import("@/lib/auth");
    const { hashIp } = await import("@/lib/crypto");
    // thirty codes from this address since a window that began two hours ago
    fake.table("celin_rate_limits").push({ key: `code-day:${hashIp("198.51.100.7")}`, window_start: new Date(Date.now() - 2 * 3600_000).toISOString(), count: 30 });
    const me = member("09121110216", { password_hash: "scrypt$x" });
    stored("4827", { user_id: me.id });
    expect(await enterCode({ code: "4827", lang: "en" })).toEqual({ ok: false, error: IP_DAY });
    (h.jar as FakeJar).set("celin_session", sessionValue(me.id, 0, Date.now(), "pw"));
    expect(await enterCode({ code: "4827", lang: "en" })).toEqual({ ok: false, error: "Too many codes were entered from this connection today. Please try again later." });
    expect(await enterCode({ code: "4827", lang: "fa" })).toEqual({ ok: false, error: "از این اینترنت امروز بیش از حد کد وارد شده است؛ بعداً دوباره امتحان کنید." });
  });

  it("allows 60 tries a minute from everywhere together", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2026-12-15T08:00:00Z"));
    stored("1234 5678 9012");
    const results: boolean[] = [];
    for (let i = 0; i < 61; i++) {
      h.headers = { "x-forwarded-for": `198.51.100.${i + 10}` };
      results.push(notLimited(await enterCode({ code: "1234", lang: "en" })));
    }
    expect(results).toEqual([...Array(60).fill(true), false]);
    vi.setSystemTime(new Date("2026-12-15T08:01:01Z"));
    expect(notLimited(await enterCode({ code: "1234", lang: "en" }))).toBe(true);
  });

  it("counts the addresses of one IPv6 /64 as one address", async () => {
    process.env.VERCEL = "1";
    delete process.env.TRUSTED_IP_HEADER;
    const results: boolean[] = [];
    for (let i = 1; i <= 12; i++) {
      h.headers = { "x-vercel-forwarded-for": `2001:db8:1:2:${i.toString(16)}::${(i * 7).toString(16)}` };
      results.push(notLimited(await enterCode({ code: String(1000 + i), lang: "en" })));
    }
    expect(results).toEqual([...Array(10).fill(true), false, false]);
    // the next /64 is another address
    h.headers = { "x-vercel-forwarded-for": "2001:db8:1:3::1" };
    expect(notLimited(await enterCode({ code: "1999", lang: "en" }))).toBe(true);
  });
});

describe("failed code attempts from everywhere together", async () => {
  const { enterCode } = await import("@/app/actions/account");
  const RATE = "Too many attempts — please try again in a few minutes.";
  /** the answer while code entry is paused: the same for everyone, it promises no minutes and points to the password */
  const PAUSED = "Signing in with a code is paused for now. Please try again later, or sign in with your number and password if you have one.";
  const PAUSED_FA = "ورود با کد فعلاً متوقف است؛ کمی بعد دوباره امتحان کنید، یا اگر رمز عبور دارید با شماره و رمز وارد شوید.";
  const T0 = Date.parse("2026-12-15T08:00:00Z");
  let n = 0;
  /** one try from an address of its own (the per-address limits never stop these) */
  const fromAnywhere = (code: string) => {
    n++;
    h.headers = { "x-forwarded-for": `203.0.${n >> 8}.${n & 255}` };
    return enterCode({ code, lang: "en" });
  };

  beforeEach(() => {
    n = 0;
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date(T0));
  });

  it("after 30 in an hour, code entry is paused for everyone until an hour after the first of them; the team is told once; passwords still work", async () => {
    const { hashPassword } = await import("@/lib/auth");
    const { signIn } = await import("@/app/actions/account");
    const a = member("09121110220");
    stored("4827", { user_id: a.id });
    const pw = member("09121110221", { password_hash: await hashPassword("a-good-password") });
    for (let i = 0; i < 30; i++) expect(await fromAnywhere(String(5000 + i))).toMatchObject({ ok: false, field: "code" });
    // even the right code, from an address that never tried
    expect(await fromAnywhere("4827")).toEqual({ ok: false, error: PAUSED });
    expect(await fromAnywhere("5999")).toEqual({ ok: false, error: PAUSED });
    h.headers = { "x-forwarded-for": "203.0.200.1" };
    expect(await enterCode({ code: "4827", lang: "fa" })).toEqual({ ok: false, error: PAUSED_FA });
    expect((h.jar as FakeJar).get("celin_session")).toBeUndefined();
    await afterAnswer();
    expect(h.notes).toHaveLength(1);
    expect(h.notes[0]).toMatch(/^ورود با کد عضویت به‌خاطر تلاش‌های ناموفق زیاد تا .+ متوقف شد؛ ورود با رمز عبور کار می‌کند/);
    expect(await signIn({ login: pw.phone, password: "a-good-password", lang: "fa" })).toMatchObject({ ok: true });
    h.jar = new FakeJar();
    // more tries in the same hour: no second message
    vi.setSystemTime(new Date(T0 + 40 * 60_000));
    expect(await fromAnywhere("4827")).toEqual({ ok: false, error: PAUSED });
    await afterAnswer();
    expect(h.notes).toHaveLength(1);
    // the hour is over
    vi.setSystemTime(new Date(T0 + 60 * 60_000 + 1000));
    expect(await fromAnywhere("4827")).toMatchObject({ ok: true, signedIn: true });
  });

  it("after 150 in a day, until the day ends (even when no hour reached 30)", async () => {
    const a = member("09121110222");
    stored("4827", { user_id: a.id });
    // six hours of 25 (each hour's window starts at its first try, so these are six windows)
    for (let hour = 0; hour < 6; hour++) {
      vi.setSystemTime(new Date(T0 + hour * 3610_000));
      for (let i = 0; i < 25; i++) expect(await fromAnywhere(String(5000 + i))).toMatchObject({ ok: false, field: "code" });
    }
    vi.setSystemTime(new Date(T0 + 7 * 3600_000));
    expect(await fromAnywhere("4827")).toEqual({ ok: false, error: PAUSED });
    await afterAnswer();
    expect(h.notes).toHaveLength(1);
    vi.setSystemTime(new Date(T0 + 23 * 3600_000));
    expect(await fromAnywhere("4827")).toEqual({ ok: false, error: PAUSED });
    vi.setSystemTime(new Date(T0 + 24 * 3600_000 + 5000));
    expect(await fromAnywhere("4827")).toMatchObject({ ok: true });
  });

  it("never counts a success or the «keep typing» answer", async () => {
    stored("1111 2222 3333");
    for (let i = 0; i < 40; i++) expect(await fromAnywhere("1111")).toEqual({ ok: false, more: true });
    const a = member("09121110223");
    stored("4827", { user_id: a.id });
    expect(await fromAnywhere("4827")).toMatchObject({ ok: true });
    expect(failedThisHour()).toBe(0);
  });

  it("a message to the team that fails never changes the answer", async () => {
    h.notifyFails = true;
    for (let i = 0; i < 30; i++) await fromAnywhere(String(5000 + i));
    expect(await fromAnywhere("5999")).toEqual({ ok: false, error: PAUSED });
    await expect(afterAnswer()).resolves.toBeUndefined();
  });

  it("wrong codes sent side by side never get more tries than the budget: a slot is taken before a code is looked at", async () => {
    const a = member("09121110224");
    stored("4827", { user_id: a.id });
    const answers = await Promise.all(
      Array.from({ length: 60 }, (_, i) => h.als!.run({ headers: { "x-forwarded-for": `203.1.${i >> 8}.${i & 255}` }, jar: new FakeJar() }, () => enterCode({ code: String(5000 + i), lang: "en" }))),
    );
    // exactly the hour's 30 were looked at (and answered as wrong codes); the others were paused before any lookup
    expect(answers.filter((r) => !r.ok && "field" in r && r.field === "code")).toHaveLength(30);
    expect(answers.filter((r) => !r.ok && r.error === PAUSED)).toHaveLength(30);
    expect(await fromAnywhere("4827")).toEqual({ ok: false, error: PAUSED });
  });

  it.each([
    ["in one step (the SQL file's celin_release_rate_limit)", true],
    ["before the SQL file (written over the count read, again after a clash)", false],
  ])("a slot taken by a success or a «keep typing» answer is given back %s, also when they come side by side with wrong codes", async (_, rpc) => {
    let calls = 0;
    if (rpc)
      fake.rpcs.celin_release_rate_limit = (a) => {
        calls++;
        const r = fake.table("celin_rate_limits").find((x) => x.key === a.p_key) as { window_start: string; count: number } | undefined;
        if (r && r.count > 0 && Date.parse(r.window_start) >= Date.now() - Number(a.p_window) * 1000) r.count--;
        return { data: null, error: null };
      };
    stored("1111 2222 3333");
    const a = member("09121110225");
    stored("4827", { user_id: a.id });
    const send = (code: string, i: number) => h.als!.run({ headers: { "x-forwarded-for": `203.2.${i >> 8}.${i & 255}` }, jar: new FakeJar() }, () => enterCode({ code, lang: "en" }));
    // thirty side by side: each holds a slot while it is looked at
    const answers = await Promise.all([...Array.from({ length: 19 }, (_, i) => send(String(5000 + i), i)), ...Array.from({ length: 10 }, (_, i) => send("1111", 100 + i)), send("4827", 200)]);
    expect(answers.filter((r) => "more" in r)).toHaveLength(10);
    expect(answers.filter((r) => r.ok)).toHaveLength(1);
    expect(failedThisHour()).toBe(19);
    expect(calls).toBe(rpc ? 22 : 0);
    // eleven more wrong codes are still looked at, the twelfth is not
    for (let i = 0; i < 11; i++) expect(await fromAnywhere(String(6000 + i))).toMatchObject({ ok: false, field: "code" });
    expect(await fromAnywhere("6999")).toEqual({ ok: false, error: PAUSED });
  });

  /** celin_release_rate_limit of 20261215100000_celin_short_codes.sql: one step, within the key's current window */
  const releaseRpc = (a: Record<string, unknown>) => {
    const r = fake.table("celin_rate_limits").find((x) => x.key === a.p_key) as { window_start: string; count: number } | undefined;
    if (r && r.count > 0 && Date.parse(r.window_start) >= Date.now() - Number(a.p_window) * 1000) r.count--;
    return { data: null, error: null };
  };

  it.each([
    ["in one step (the SQL file's celin_release_rate_limit)", true],
    ["before the SQL file", false],
  ])("a slot taken just before a window ends and given back after the next one started leaves the next one's count as it is, %s", async (_, rpc) => {
    if (rpc) fake.rpcs.celin_release_rate_limit = releaseRpc;
    stored("1111 2222 3333");
    // 29 failures in an hour that ends half a second from now
    fake.table("celin_rate_limits").push({ key: "code-fail:global:h", window_start: new Date(T0 - 3599_500).toISOString(), count: 29 });
    // a «keep typing» request takes the hour's 30th slot; its look at the older codes is slow…
    let go!: () => void;
    const gate = new Promise<void>((ok) => (go = ok));
    let armed = true;
    let held!: () => void;
    const reached = new Promise<void>((ok) => (held = ok));
    fake.hold = (q) => {
      if (!armed || q.table !== "celin_pro_codes" || q.cols !== "code_enc, hint") return undefined;
      armed = false;
      held();
      return gate;
    };
    const more = fromAnywhere("1111");
    await reached;
    // …the hour ends meanwhile, and a wrong code starts the next one
    vi.setSystemTime(new Date(T0 + 1000));
    expect(await fromAnywhere("5000")).toMatchObject({ ok: false, field: "code" });
    expect(failedThisHour()).toBe(1);
    go();
    expect(await more).toEqual({ ok: false, more: true });
    // the slot went back to nowhere: the new hour still counts its one failure
    expect(failedThisHour()).toBe(1);
    // and the day (whose window the «keep typing» request opened) only that failure too
    expect(fake.table("celin_rate_limits").find((r) => r.key === "code-fail:global:d")?.count).toBe(1);
  });

  it.each([
    ["in one step (the SQL file's celin_release_rate_limit)", true],
    ["before the SQL file", false],
  ])("with this server's clock ahead of the database's, a slot taken in a window's last moments still never goes to the next window, %s", async (_, rpc) => {
    // the database's clock runs two seconds behind this server's: what it writes and compares is on its own clock
    const SKEW = 2000;
    const dbClock = <T,>(f: () => T): T => {
      const now = Date.now();
      vi.setSystemTime(new Date(now - SKEW));
      try {
        return f();
      } finally {
        vi.setSystemTime(new Date(now));
      }
    };
    const hit = fake.rpcs.celin_hit_rate_limit;
    fake.rpcs.celin_hit_rate_limit = (a) => dbClock(() => hit(a));
    if (rpc) fake.rpcs.celin_release_rate_limit = (a) => dbClock(() => releaseRpc(a));
    stored("1111 2222 3333");
    // 29 failures in an hour that ends, by the database's clock, a second from now (by this server's, it is over)
    fake.table("celin_rate_limits").push({ key: "code-fail:global:h", window_start: new Date(T0 - SKEW - 3599_000).toISOString(), count: 29 });
    let go!: () => void;
    const gate = new Promise<void>((ok) => (go = ok));
    let armed = true;
    let held!: () => void;
    const reached = new Promise<void>((ok) => (held = ok));
    fake.hold = (q) => {
      if (!armed || q.table !== "celin_pro_codes" || q.cols !== "code_enc, hint") return undefined;
      armed = false;
      held();
      return gate;
    };
    // a «keep typing» request takes the hour's 30th slot (the database counts it in the hour still running)…
    const more = fromAnywhere("1111");
    await reached;
    expect(failedThisHour()).toBe(30);
    // …the hour ends meanwhile, and a wrong code starts the next one
    vi.setSystemTime(new Date(T0 + 1500));
    expect(await fromAnywhere("5000")).toMatchObject({ ok: false, field: "code" });
    expect(failedThisHour()).toBe(1);
    go();
    expect(await more).toEqual({ ok: false, more: true });
    // the slot went back to nowhere: the new hour still counts its one failure
    expect(failedThisHour()).toBe(1);
    // the day's window, which the «keep typing» request opened itself, got its slot back
    expect(fake.table("celin_rate_limits").find((r) => r.key === "code-fail:global:d")?.count).toBe(1);
  });

  it.each([
    ["in one step (the SQL file's celin_release_rate_limit)", true],
    ["before the SQL file", false],
  ])("a slot whose window is read seconds after the hit (a stalled request) never goes to the window a wrong code opened meanwhile, %s", async (_, rpc) => {
    if (rpc) fake.rpcs.celin_release_rate_limit = releaseRpc;
    stored("1111 2222 3333");
    // 29 failures in an hour that ends a fifth of a second from now
    fake.table("celin_rate_limits").push({ key: "code-fail:global:h", window_start: new Date(T0 - 3599_800).toISOString(), count: 29 });
    // this server's monotonic clock, which the request's own timing is read from
    const real = performance.now.bind(performance);
    let shift = 0;
    vi.spyOn(performance, "now").mockImplementation(() => real() + shift);
    // a «keep typing» request takes the hour's 30th slot; the read of the hour's window after it is held for 7 seconds,
    // and meanwhile the hour ends and a wrong code opens the next one (6.8 seconds after the end of the first)
    let reads = 0;
    fake.hold = (q) => {
      if (q.table !== "celin_rate_limits" || q.op !== "select" || q.cols !== "window_start" || ++reads !== 2) return undefined;
      return (async () => {
        shift += 7000;
        vi.setSystemTime(new Date(T0 + 7000));
        expect(await fromAnywhere("5000")).toMatchObject({ ok: false, field: "code" });
        expect(failedThisHour()).toBe(1);
      })();
    };
    expect(await fromAnywhere("1111")).toEqual({ ok: false, more: true });
    // the slot went back to nowhere: the new hour still counts its one failure
    expect(failedThisHour()).toBe(1);
  });

  it.each([
    ["in one step (the SQL file's celin_release_rate_limit)", true],
    ["before the SQL file", false],
  ])("a success that opened its window itself gets its slot back, though the window started a moment after the slot was taken, %s", async (_, rpc) => {
    if (rpc) fake.rpcs.celin_release_rate_limit = releaseRpc;
    // the database's clock: a window opened by a hit starts when the hit arrives, a few milliseconds after it was sent
    const hit = fake.rpcs.celin_hit_rate_limit;
    fake.rpcs.celin_hit_rate_limit = (a) => {
      vi.setSystemTime(new Date(Date.now() + 7));
      return hit(a);
    };
    const a = member("09121110227");
    stored("4827", { user_id: a.id });
    expect(await fromAnywhere("4827")).toMatchObject({ ok: true });
    expect(failedThisHour()).toBe(0);
    expect(fake.table("celin_rate_limits").find((r) => r.key === "code-fail:global:d")?.count).toBe(0);
  });

  it("in a window's last seconds a slot is given back only over the window and count just read, not in one step (the window could move on in between)", async () => {
    let calls = 0;
    fake.rpcs.celin_release_rate_limit = (a) => {
      calls++;
      return releaseRpc(a);
    };
    fake.table("celin_rate_limits").push({ key: "code-fail:global:h", window_start: new Date(T0 - 3597_000).toISOString(), count: 5 });
    const a = member("09121110228");
    stored("4827", { user_id: a.id });
    expect(await fromAnywhere("4827")).toMatchObject({ ok: true });
    expect(failedThisHour()).toBe(5);
    // the day's window has hours to run: one step
    expect(calls).toBe(1);
  });

  it("is checked first: a member who tries again while it lasts uses up none of the address's own tries", async () => {
    const a = member("09121110226");
    stored("4827", { user_id: a.id });
    for (let i = 0; i < 30; i++) await fromAnywhere(String(5000 + i));
    h.headers = { "x-forwarded-for": "198.51.100.77" };
    for (let i = 0; i < 40; i++) expect(await enterCode({ code: "4827", lang: "en" })).toEqual({ ok: false, error: PAUSED });
    expect(fake.table("celin_rate_limits").filter((r) => String(r.key).startsWith("code:") || String(r.key).startsWith("code-day:"))).toHaveLength(30 * 2 + 1);
    vi.setSystemTime(new Date(T0 + 60 * 60_000 + 1000));
    h.headers = { "x-forwarded-for": "198.51.100.77" };
    expect(await enterCode({ code: "4827", lang: "en" })).toMatchObject({ ok: true, signedIn: true });
  });
});

describe("while code entry is paused, a browser that proved an account", async () => {
  const { enterCode } = await import("@/app/actions/account");
  const PAUSED = "Signing in with a code is paused for now. Please try again later, or sign in with your number and password if you have one.";
  const T0 = Date.parse("2026-12-15T08:00:00Z");
  let n = 0;
  /** a try from its own address, in browser `jar` */
  const tryIn = (jar: FakeJar, code: string) => {
    n++;
    h.jar = jar;
    h.headers = { "x-forwarded-for": `203.3.${n >> 8}.${n & 255}` };
    return enterCode({ code, lang: "en" });
  };
  /** 30 wrong codes from everywhere: code entry is paused for the hour */
  async function pause() {
    for (let i = 0; i < 30; i++) await tryIn(new FakeJar(), String(5000 + i));
    expect(await tryIn(new FakeJar(), "5999")).toEqual({ ok: false, error: PAUSED });
  }
  /** a browser that signed in with this code before and signed out since (it keeps only its long-lived marks) */
  async function signedInBefore(code: string) {
    const jar = new FakeJar();
    expect(await tryIn(jar, code)).toMatchObject({ ok: true, signedIn: true });
    jar.delete("celin_session");
    return jar;
  }
  const failed = () => (fake.table("celin_rate_limits").find((r) => r.key === "code-fail:global:h")?.count as number | undefined) ?? 0;

  beforeEach(() => {
    n = 0;
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date(T0));
  });

  it("gets a signed, long-lived mark of that account when a code of it signs in", async () => {
    const a = member("09121110330");
    stored("4827", { user_id: a.id });
    const jar = await signedInBefore("4827");
    const mark = jar.get("celin_code_device")?.value ?? "";
    // the account only: not its session version, which a new code moves on
    expect(mark.split(".")).toHaveLength(2);
    expect(mark.startsWith(`${a.id}.`)).toBe(true);
    expect(jar.options.get("celin_code_device")).toMatchObject({ httpOnly: true, sameSite: "lax", path: "/", maxAge: 365 * 86400 });
  });

  it("may enter that account's code (an older 12-digit one too, group by group); a fresh browser may not", async () => {
    const a = member("09121110331");
    stored("4827", { user_id: a.id });
    const b = member("09121110332");
    stored("1212 3434 5656", { user_id: b.id });
    const ja = await signedInBefore("4827");
    const jb = await signedInBefore("1212 3434 5656");
    await pause();
    expect(await tryIn(new FakeJar(), "4827")).toEqual({ ok: false, error: PAUSED });
    expect(await tryIn(ja, "4827")).toMatchObject({ ok: true, signedIn: true });
    expect(await tryIn(jb, "1212")).toEqual({ ok: false, more: true });
    expect(await tryIn(jb, "1212 3434 5656")).toMatchObject({ ok: true, signedIn: true });
    // and so may a browser signed in to the account (a member entering their code to see prices)
    const { sessionValue } = await import("@/lib/auth");
    const signed = new FakeJar();
    signed.set("celin_session", sessionValue(a.id, 0, Date.now(), "pw"));
    expect(await tryIn(signed, "4827")).toMatchObject({ ok: true, signedIn: false });
  });

  it("gets the pause answer for any other code, counted against a small allowance of its own, never against everyone's budget", async () => {
    const a = member("09121110333");
    stored("4827", { user_id: a.id });
    stored("5151", { user_id: member("09121110334").id });
    const ja = await signedInBefore("4827");
    await pause();
    const before = failed();
    // another account's code and unknown ones: exactly what a fresh browser gets
    expect(await tryIn(ja, "5151")).toEqual({ ok: false, error: PAUSED });
    for (const code of ["6001", "6002", "6003", "6004"]) expect(await tryIn(ja, code)).toEqual({ ok: false, error: PAUSED });
    expect(failed()).toBe(before);
    // five failures today: from now on it is a browser like any other until the pause ends
    expect(await tryIn(ja, "4827")).toEqual({ ok: false, error: PAUSED });
    vi.setSystemTime(new Date(T0 + 61 * 60_000));
    expect(await tryIn(ja, "4827")).toMatchObject({ ok: true });
  });

  it("signed in to the account, a wrong code gets the usual answer, never the pause answer — counted against the account's allowance", async () => {
    const { sessionValue } = await import("@/lib/auth");
    const a = member("09121110340");
    stored("4827", { user_id: a.id });
    stored("5151", { user_id: member("09121110341").id });
    await pause();
    const before = failed();
    const signed = new FakeJar();
    signed.set("celin_session", sessionValue(a.id, 0, Date.now(), "pw"));
    const BAD = { ok: false, error: "This code is not valid. Enter the code exactly as you received it.", field: "code" };
    // an unknown code, another account's code, digits that are no code: what a signed-in member gets outside a pause
    for (const code of ["6001", "5151", "12"]) expect(await tryIn(signed, code)).toEqual(BAD);
    expect(fake.table("celin_rate_limits").find((r) => r.key === `code-fail:acct:${a.id}`)?.count).toBe(3);
    expect(failed()).toBe(before);
    // its own code still works
    expect(await tryIn(signed, "4827")).toMatchObject({ ok: true, signedIn: false });
    // five failures today: then neither the pause answer nor «sign in», but the account's own limit
    for (const code of ["6002", "6003"]) expect(await tryIn(signed, code)).toEqual(BAD);
    expect(await tryIn(signed, "4827")).toEqual({ ok: false, error: "Too many wrong codes were entered for this account today. Please try again later." });
    h.jar = signed;
    h.headers = { "x-forwarded-for": "203.3.250.1" };
    expect(await enterCode({ code: "4827", lang: "fa" })).toEqual({ ok: false, error: "امروز برای این حساب بیش از حد کد نادرست وارد شده است؛ بعداً دوباره امتحان کنید." });
  });

  it("signed in, a code entered as the pause begins (the last slot taken a moment earlier) is still looked at, under the account's allowance", async () => {
    const { sessionValue } = await import("@/lib/auth");
    const a = member("09121110342");
    stored("4827", { user_id: a.id });
    fake.table("celin_rate_limits").push({ key: "code-fail:global:h", window_start: new Date(T0 - 60_000).toISOString(), count: 29 });
    // between the pause check and its slot, another request takes the hour's last slot
    let armed = true;
    fake.hold = (q) => {
      if (!armed || q.table !== "celin_rate_limits" || q.cols !== "window_start") return undefined;
      armed = false;
      (fake.table("celin_rate_limits").find((r) => r.key === "code-fail:global:h") as { count: number }).count = 30;
      return undefined;
    };
    const signed = new FakeJar();
    signed.set("celin_session", sessionValue(a.id, 0, Date.now(), "pw"));
    expect(await tryIn(signed, "6001")).toEqual({ ok: false, error: "This code is not valid. Enter the code exactly as you received it.", field: "code" });
    expect(fake.table("celin_rate_limits").find((r) => r.key === `code-fail:acct:${a.id}`)?.count).toBe(1);
    // signed out, the same moment gets the pause answer
    armed = true;
    (fake.table("celin_rate_limits").find((r) => r.key === "code-fail:global:h") as { count: number }).count = 29;
    expect(await tryIn(new FakeJar(), "4827")).toEqual({ ok: false, error: PAUSED });
  });

  it("its own account's revoked or expired code gets the usual answer, counted against its allowance", async () => {
    const a = member("09121110335");
    const current = stored("4827", { user_id: a.id });
    const ja = await signedInBefore("4827");
    current.expires_at = ago(1);
    await pause();
    expect(await tryIn(ja, "4827")).toEqual({ ok: false, error: "This code has expired — contact the store to renew it.", field: "code" });
    expect(fake.table("celin_rate_limits").find((r) => r.key === `code-fail:acct:${a.id}`)?.count).toBe(1);
  });

  it("keeps vouching when the account's sessions end (a new code in place of a used one, a new password): the member types the new code", async () => {
    await asAdmin();
    const { issueForMember } = await import("@/lib/members");
    const a = member("09121110336");
    stored("4827", { user_id: a.id, redeemed_at: ago(1) });
    const ja = await signedInBefore("4827");
    await pause();
    // «کد تازه» in place of the used code: every session of the account ends (session_version moves on)
    draws("5930");
    expect(await issueForMember(a.id, 30)).toMatchObject({ code: "5930", ended: true });
    expect(a.session_version).toBe(1);
    expect(await tryIn(ja, "4827")).toMatchObject({ ok: false, field: "code" });
    expect(await tryIn(ja, "5930")).toMatchObject({ ok: true, signedIn: true });
  });

  it("vouches for nothing when it was tampered with, or for an account that is disabled or made admin since", async () => {
    const a = member("09121110337");
    stored("4827", { user_id: a.id });
    const ja = await signedInBefore("4827");
    const forged = new FakeJar();
    const b = member("09121110338");
    stored("6161", { user_id: b.id });
    forged.set("celin_code_device", ja.get("celin_code_device")!.value.replace(a.id, b.id));
    await pause();
    expect(await tryIn(forged, "6161")).toEqual({ ok: false, error: PAUSED });
    a.disabled = true;
    expect(await tryIn(ja, "4827")).toEqual({ ok: false, error: PAUSED });
    Object.assign(a, { disabled: false, role: "admin" });
    expect(await tryIn(ja, "4827")).toEqual({ ok: false, error: PAUSED });
  });

  it("a mark written with the account's session version (as before) still vouches for that account, whatever its version now", async () => {
    const { sign } = await import("@/lib/crypto");
    const a = member("09121110339", { session_version: 4 });
    stored("4827", { user_id: a.id });
    const jar = new FakeJar();
    jar.set("celin_code_device", `${a.id}.2.${sign(`code-device:${a.id}:2`)}`);
    await pause();
    expect(await tryIn(jar, "4827")).toMatchObject({ ok: true, signedIn: true });
    const bad = new FakeJar();
    bad.set("celin_code_device", `${a.id}.3.${sign(`code-device:${a.id}:2`)}`);
    expect(await tryIn(bad, "4827")).toEqual({ ok: false, error: PAUSED });
  });
});

describe("one address per IPv6 /64", () => {
  it("buckets an IPv6 address by its /64, keeps IPv4 as it is (without a port), and reads an IPv4-mapped address as IPv4", async () => {
    const { hashIp, ipBucket } = await import("@/lib/crypto");
    expect(ipBucket("198.51.100.7")).toBe("198.51.100.7");
    expect(ipBucket("2001:db8:1:2:3:4:5:6")).toBe("2001:db8:1:2::/64");
    expect(ipBucket("2001:0DB8:0001:0002:ffff::1")).toBe("2001:db8:1:2::/64");
    expect(ipBucket("2001:db8:1:2::")).toBe("2001:db8:1:2::/64");
    expect(ipBucket("2001:db8::1")).toBe("2001:db8:0:0::/64");
    expect(ipBucket("[2001:db8:1:2::9]:443")).toBe("2001:db8:1:2::/64");
    expect(ipBucket("fe80::1%eth0")).toBe("fe80:0:0:0::/64");
    expect(ipBucket("::ffff:198.51.100.7")).toBe("198.51.100.7");
    expect(ipBucket("::ffff:c633:6407")).toBe("198.51.100.7");
    expect(ipBucket("0.0.0.0")).toBe("0.0.0.0");
    // a proxy that writes the source port too: still the one address
    expect(ipBucket("198.51.100.7:5555")).toBe("198.51.100.7");
    expect(hashIp("198.51.100.7:5555")).toBe(hashIp("198.51.100.7"));
    expect(hashIp("198.51.100.7:5555")).toBe(hashIp("198.51.100.7:443"));
    expect(ipBucket("not an address")).toBe("not an address");
    expect(hashIp("2001:db8:1:2::a")).toBe(hashIp("2001:db8:1:2:ffff:ffff:ffff:ffff"));
    expect(hashIp("2001:db8:1:2::a")).not.toBe(hashIp("2001:db8:1:3::a"));
    expect(hashIp("::ffff:198.51.100.7")).toBe(hashIp("198.51.100.7"));
    expect(hashIp("198.51.100.7")).not.toBe(hashIp("198.51.100.8"));
  });

  it("every limit keyed by the address goes through hashIp (ipKey of the account actions, the admin's login)", async () => {
    const { readFileSync } = await import("node:fs");
    const path = await import("node:path");
    const src = (f: string) => readFileSync(path.resolve(__dirname, "..", f), "utf8");
    const account = src("src/app/actions/account.ts");
    const admin = src("src/app/actions/admin.ts");
    expect(account.match(/clientIp\(\)/g)).toEqual(["clientIp()"]);
    expect(account).toContain("return hashIp(await clientIp());");
    expect(admin.match(/clientIp\(\)/g)).toHaveLength(2);
    expect(admin.match(/hashIp\(await clientIp\(\)\)/g)).toHaveLength(2);
  });
});

describe("pasting what the site sends into the code field", async () => {
  const { pastedCode, codeDigits } = await import("@/components/pro/code-rules");
  const { listMessages } = await import("@/lib/messages");
  const { codeMessage } = await import("@/components/admin/pro-code-dialog");
  const SITE = "https://celin2024.ir:8443";

  beforeEach(() => {
    process.env.NEXT_PUBLIC_SITE_URL = SITE;
    // text messages on, so the code's SMS is written too
    fake.table("celin_settings").push({ key: "sms", value: { provider: "smsir", onCode: true } });
  });
  afterEach(() => {
    delete process.env.NEXT_PUBLIC_SITE_URL;
  });

  /** A code issued by the admin, as the member gets it: the inbox message (fa, en, with «اعتبار تا …»), the SMS, «کپی پیام». */
  async function texts(code?: string) {
    await asAdmin();
    const { issueForMember } = await import("@/lib/members");
    const m = member("09121110260");
    draws("4827");
    const issued = await issueForMember(m.id, 365);
    expect(issued.code).toBe("4827");
    let sms = h.sms.at(-1)!;
    if (code) {
      // an older 12-digit code in the same texts: the row the inbox message names holds it
      const row = fake.table("celin_pro_codes").find((r) => r.user_id === m.id && !r.revoked_at)!;
      row.code_enc = (await import("@/lib/crypto")).encrypt(code);
      sms = sms.replace("4827", code);
    }
    const [msg] = await listMessages(m.id);
    return { fa: msg.body_fa, en: msg.body_en, sms, copy: codeMessage(code ?? issued.code, SITE) };
  }

  it("a 4-digit code: the code, not the digits of the date or the site's address", async () => {
    const t = await texts();
    expect(t.fa).toMatch(/^کد اختصاصی شما: ‎4827\n[^]*\nاعتبار تا [۰-۹]+ [^\n]+ [۰-۹]{4}$/);
    expect(t.en).toMatch(/^Your personal code: 4827\n[^]*\nValid until \d+ \w+ \d{4}$/);
    expect(t.sms).toBe("سلین | کد عضویت شما: ‎4827\nورود: celin2024.ir:8443/pro");
    expect(t.copy).toBe("سلین | کد اختصاصی شما: ‎4827\nورود: https://celin2024.ir:8443/pro");
    for (const text of [t.fa, t.en, t.sms, t.copy]) {
      expect(pastedCode(text)).toBe("4827");
      // what the field did before: every digit of the text
      expect(codeDigits(text)).not.toBe("4827");
    }
  });

  it.each([
    ["a 4-digit code", undefined],
    ["an older 12-digit code", "6712 3456 7890"],
  ])("%s: a whole inbox card as a member selects it (title, date and time, body) and the Telegram share (address first) give the code", async (_, code) => {
    const { formatDate } = await import("@/lib/format");
    const { accountCopy } = await import("@/content/copy/account");
    await texts(code);
    const m = fake.table("celin_users").at(-1)!;
    const [msg] = await listMessages(m.id as string);
    const want = code ? "671234567890" : "4827";
    for (const lang of ["fa", "en"] as const) {
      const title = lang === "fa" ? msg.title_fa : msg.title_en;
      const body = lang === "fa" ? msg.body_fa : msg.body_en;
      // «تازه:» is for screen readers (sr-only), the time element follows the title
      const card = `${accountCopy(lang).messages.new}:${lang === "en" ? " " : ""}${title}\n${formatDate(msg.created_at, lang, true)}\n${body}`;
      expect(card).toMatch(lang === "fa" ? /\n[۰-۹]+ [^\n]+ [۰-۹]{4}،? [۰-۹]+:[۰-۹]{2}\n/ : /\n\d+ \w+ \d{4},? \d{2}:\d{2}\n/);
      expect(pastedCode(card), card).toBe(want);
    }
    // the admin's «تلگرام»: Telegram writes the shared address first, then the text
    expect(pastedCode(`${SITE}/pro\nسلین | کد اختصاصی شما: \u200e${code ?? "4827"}`)).toBe(want);
  });

  it("an older 12-digit code: the code in its groups of four", async () => {
    const t = await texts("6712 3456 7890");
    expect(t.fa).toContain("‎6712 3456 7890\n");
    expect(t.fa).toMatch(/اعتبار تا /);
    for (const text of [t.fa, t.en, t.sms, t.copy]) expect(pastedCode(text)).toBe("671234567890");
  });
});
