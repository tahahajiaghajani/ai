import "server-only";
import { randomInt } from "node:crypto";
import { decrypt, encrypt, signAll } from "@/lib/crypto";
import { allRows, db, isMissingColumn, isMissingTable, UserError } from "@/lib/db";
import { latinDigits } from "@/lib/format";

/**
 * Membership and Pro. An approved account gets a membership code of 4 digits (4827; the first never 0, so 9,000
 * codes). Codes issued before December 2026 have 12 digits (shown as 4827 1930 5561) and keep working everywhere:
 * entering, signing in, the admin's «نمایش» / resend and the messages. Digits only, because members type them on
 * a Persian phone keyboard (its digit row gives ۰–۹, normalised here). Entering the code — signed in, or on its own
 * as a sign-in (the owner's choice: no phone number is asked) — unlocks stock, the members' prices and ordering for
 * that account while the code is active (not revoked, not expired). Four digits can be guessed, so: attempts are
 * rate-limited per IP (15 minutes and a day, an IPv6 /64 counting as one address) and failed attempts from everywhere
 * together (an hour and a day; actions/account.ts enterCode), the answers never tell a revoked, admin, disabled or
 * other account's code from an unknown one, the code never opens an admin account, and issueCode never hands out a
 * number that someone may still type for another account (a code that works or was retired less than
 * REUSE_AFTER_DAYS ago — also one of a deleted account, retireCodes — or the first group of an older 12-digit code:
 * the field sends four digits by itself), and two issues for one account at once leave its newer code working. An
 * account whose accepted orders reach the threshold becomes Pro
 * (celin_users.pro_at, members.ts checkPro): it pays the admin's prices from then on and gets a separate Pro code
 * (kind 'pro', no expiry) that replaces its membership code. Only an HMAC of a code is stored for the lookup, plus
 * an encrypted copy so the admin can show or resend it, and a short hint (codeMask). The table names keep their
 * first names (celin_pro_codes, celin_pro_requests).
 */

export const CODES = "celin_pro_codes";
export const REQUESTS = "celin_pro_requests";

/** Digits of a code issued now. */
export const CODE_LENGTH = 4;
/** Digits of a code issued before December 2026 (still accepted, never issued again). */
export const LEGACY_CODE_LENGTH = 12;
/** A retired code's number (revoked, or expired) goes to nobody else for this long: whoever kept it may still type it. */
export const REUSE_AFTER_DAYS = 365;
/** Random numbers issueCode draws before it gives up (NoFreeCodeError). */
const ISSUE_TRIES = 60;
/** Codes that expired more than REUSE_AFTER_DAYS ago that one issueCode retires (the rest wait for the next one). */
const RETIRE_BATCH = 200;
const DAY_MS = 86400_000;

export function generateCode(): string {
  let s = String(1 + randomInt(9)); // no leading zero, so the code never looks shorter than it is
  for (let i = 1; i < CODE_LENGTH; i++) s += String(randomInt(10));
  return formatCode(s);
}

/**
 * Latin digits with everything else (spaces, dashes, a pasted SMS text) removed; "" unless exactly 4 digits (a code
 * of now) or exactly 12 (an older code) remain.
 */
export function normalizeCode(input: string): string {
  const s = latinDigits(String(input ?? "")).replace(/\D/g, "");
  return s.length === CODE_LENGTH || s.length === LEGACY_CODE_LENGTH ? s : "";
}

/** 4827 → "4827"; an older code 482719305561 → "4827 1930 5561". */
export function formatCode(norm: string): string {
  return norm.replace(/(\d{4})(?=\d)/g, "$1 ");
}

/**
 * What the panel may show of a code without opening it (the `hint` column): the last 2 digits of a 4-digit code (its
 * last 4 would be the whole code in plain text), the last 4 of an older 12-digit one.
 */
export function codeHint(norm: string): string {
  return norm.length === LEGACY_CODE_LENGTH ? norm.slice(-4) : norm.slice(-2);
}

/** The masked code in the panel: a 2-digit hint → «••27», an older 4-digit hint → «•••• •••• 9012»; "" without one. */
export function codeMask(hint: string | null | undefined): string {
  const h = latinDigits(String(hint ?? "")).replace(/\D/g, "");
  if (!h) return "";
  return h.length <= 2 ? `••${h}` : `•••• •••• ${h}`;
}

/** Lookup hashes under every known secret (the first is the one new codes are stored with). */
export function codeHashes(norm: string): string[] {
  return signAll(`pro-code:${norm}`);
}

export interface CodeRow {
  id: string;
  user_id: string;
  hint: string;
  code_enc: string;
  request_id: string | null;
  expires_at: string | null;
  redeemed_at: string | null;
  last_used_at: string | null;
  revoked_at: string | null;
  created_at: string;
}
export const CODE_COLUMNS = "id, user_id, hint, code_enc, request_id, expires_at, redeemed_at, last_used_at, revoked_at, created_at";

export type CodeState = "active" | "issued" | "expired" | "revoked";

/**
 * issued = not entered yet; active = entered and still valid. A code issueCode retired a year after its expiry
 * (retireExpired: revoked_at = expires_at) still reads as expired, not revoked.
 */
export function codeState(c: Pick<CodeRow, "expires_at" | "redeemed_at" | "revoked_at">, now = Date.now()): CodeState {
  if (c.revoked_at && !retiredAtExpiry(c, now)) return "revoked";
  if (c.expires_at && Date.parse(c.expires_at) <= now) return "expired";
  return c.redeemed_at ? "active" : "issued";
}

/** Retired at its expiry (revoked_at and expires_at the same moment — compared as times, the database may write them differently — and past). */
export function retiredAtExpiry(c: Pick<CodeRow, "expires_at" | "revoked_at">, now = Date.now()): boolean {
  if (!c.revoked_at || !c.expires_at) return false;
  const at = Date.parse(c.revoked_at);
  return !Number.isNaN(at) && at === Date.parse(c.expires_at) && at <= now;
}

export type ProLevel = "member" | "pro";

export interface ProStatus {
  /** sees stock and prices and may order: a member with an active code, or a Pro account */
  active: boolean;
  /** which prices: the members' list price with steps, or the admin's price (src/lib/pricing.ts) */
  level: ProLevel | null;
  /** Pro from this moment (null unless Pro) */
  proSince: string | null;
  /** a code was issued and waits to be entered */
  issued: boolean;
  expiresAt: string | null;
  since: string | null;
  /** no active or waiting code: how and when the latest one ended (null for someone who never had one) */
  ended: { reason: "expired" | "revoked"; at: string } | null;
}

export const NO_PRO: ProStatus = { active: false, level: null, proSince: null, issued: false, expiresAt: null, since: null, ended: null };

/** When the account became Pro (null: not Pro, or the database file of round five has not run yet). */
export async function proSince(userId: string): Promise<string | null> {
  const c = db();
  if (!c) return null;
  const { data, error } = await c.from("celin_users").select("pro_at").eq("id", userId).maybeSingle();
  if (error) {
    if (!isMissingColumn(error) && !isMissingTable(error)) console.error("[pro] level", error.message);
    return null;
  }
  return ((data as { pro_at: string | null } | null)?.pro_at as string | null) ?? null;
}

/** Membership state of an account and its price level; a database problem reads as "no membership" (logged). */
export async function proStatus(userId: string): Promise<ProStatus> {
  const c = db();
  if (!c) return NO_PRO;
  const [{ data, error }, pro] = await Promise.all([c.from(CODES).select(CODE_COLUMNS).eq("user_id", userId).order("created_at", { ascending: false }).limit(5), proSince(userId)]);
  if (error) {
    if (!isMissingTable(error)) console.error("[pro] status", error.message);
    return NO_PRO;
  }
  const rows = (data ?? []) as CodeRow[];
  const member = codeStatus(rows);
  // Pro needs no code: it lasts until the admin takes it back
  return pro ? { ...member, ended: null, active: true, level: "pro", proSince: pro } : member;
}

function codeStatus(rows: CodeRow[]): ProStatus {
  const active = rows.find((r) => codeState(r) === "active");
  if (active) return { ...NO_PRO, active: true, level: "member", expiresAt: active.expires_at, since: active.redeemed_at };
  if (rows.some((r) => codeState(r) === "issued")) return { ...NO_PRO, issued: true };
  const last = rows[0];
  // a code that was never entered and then replaced or revoked is not a membership that ended
  if (!last || !last.redeemed_at) return NO_PRO;
  const state = codeState(last);
  return state === "revoked" || state === "expired" ? { ...NO_PRO, ended: { reason: state, at: (state === "revoked" ? last.revoked_at : last.expires_at) ?? last.created_at } } : NO_PRO;
}

/** Thrown by issueCode when none of the numbers it looked at may be handed out (the admin's action says so in Persian). */
export class NoFreeCodeError extends UserError {
  constructor() {
    super("کد آزادی برای صدور پیدا نشد؛ یک بار دیگر امتحان کنید.");
    this.name = "NoFreeCodeError";
  }
}

/**
 * Thrown by issueCode when another issue for the same account, at the same moment, replaced the code it had just
 * stored (two admins or tabs, an approval and «کد تازه», an automatic Pro): the newer code is the account's code, so
 * this one is neither shown nor sent. `replacedLive`: a code this issue was to replace (open when it read the numbers)
 * had been used and is revoked now — by this issue or by the newer one — so the caller still ends what was opened with
 * it (members.ts issueReplacing → endCodeAccess): the newer issue may not have ended it (makePro signs nobody out), and
 * ending it twice does no harm. The panel's action draws the page again; its dialog closes and a page-level notice
 * (ProCodeProvider) shows the message, with no button to issue again (actions/admin-members.ts).
 */
export class CodeSupersededError extends UserError {
  readonly replacedLive: boolean;
  constructor(replacedLive: boolean, message = "در همین لحظه کد دیگری برای همین حساب صادر شد و جای این کد را گرفت؛ همان کد معتبر است و این یکی فرستاده نشد.") {
    super(message);
    this.name = "CodeSupersededError";
    this.replacedLive = replacedLive;
  }
}

/** What issueCode reads of every code that may block a number. */
type TakenRow = Pick<CodeRow, "code_enc" | "revoked_at"> & { code_hash: string };

/** The celin_settings key of the tombstones of deleted accounts' codes (retireCodes). */
export const RETIRED_KEY = "retired_codes";

/**
 * A code of a deleted account that someone may still type: `h` its hash, `g` the hash of its first four digits (an
 * older 12-digit code only; the field sends four digits by itself), `at` when it was retired (its revoked_at, else
 * the deletion). Both stay blocked until REUSE_AFTER_DAYS after `at`. Stored in celin_settings as { list } — no
 * database change, so it works before and after 20261215100000_celin_short_codes.sql. That file adds a trigger that
 * writes one for every such code row deleted (in the same transaction, so also for a code issued while its account was
 * being deleted, or an account deleted in Supabase itself); it cannot hash, so for an older code it keeps `e`, the
 * encrypted code, and the first group is read from that.
 */
export interface Tombstone {
  h: string;
  g?: string;
  e?: string;
  at: string;
}

const isTombstone = (t: unknown): t is Tombstone => {
  const x = t as Partial<Tombstone> | null;
  return (
    typeof x?.h === "string" &&
    typeof x.at === "string" &&
    !Number.isNaN(Date.parse(x.at)) &&
    (x.g === undefined || typeof x.g === "string") &&
    (x.e === undefined || typeof x.e === "string")
  );
};
/** The first four digits of the older 12-digit code a tombstone holds (written by the database's trigger), else "". */
const tombstoneGroup = (t: Tombstone): string => {
  if (!t.e) return "";
  const old = normalizeCode(revealCode({ code_enc: t.e }));
  return old.length === LEGACY_CODE_LENGTH ? old.slice(0, CODE_LENGTH) : "";
};
const blocksAt = (t: Tombstone, now: number) => Date.parse(t.at) > now - REUSE_AFTER_DAYS * DAY_MS;

/**
 * The stored tombstones — read straight from the database (a cached copy could miss one written a moment ago).
 * `signal`: gives up (an error) when it fires.
 */
async function readTombstones(signal?: AbortSignal): Promise<{ list: Tombstone[]; updatedAt: string | null }> {
  const c = db();
  if (!c) throw new Error("db_missing");
  const q = c.from("celin_settings").select("value, updated_at").eq("key", RETIRED_KEY);
  const { data, error } = await (signal ? q.abortSignal(signal) : q).maybeSingle();
  if (error) throw readError(error);
  const row = data as { value: { list?: unknown } | null; updated_at: string } | null;
  const list = row?.value?.list;
  return { list: Array.isArray(list) ? list.filter(isTombstone) : [], updatedAt: row?.updated_at ?? null };
}

/**
 * Before an account is deleted (members.ts deleteMember; its code rows go with it, on delete cascade): every code of
 * it that someone may still type — not revoked (working, waiting or expired), or revoked less than REUSE_AFTER_DAYS
 * ago — becomes a tombstone, so its number (and an older code's first group) goes to nobody else for a year.
 * Tombstones older than that are pruned on every write. A write that meets another one (two deletions at once) reads
 * again and retries; when it cannot be written it throws, and the account is not deleted.
 */
export async function retireCodes(rows: (TakenRow & Pick<CodeRow, "expires_at">)[]): Promise<void> {
  const now = Date.now();
  const add: Tombstone[] = rows
    .filter((r) => !r.revoked_at || Date.parse(r.revoked_at) > now - REUSE_AFTER_DAYS * DAY_MS)
    .map((r) => {
      const norm = normalizeCode(revealCode(r));
      const g = norm.length === LEGACY_CODE_LENGTH ? codeHashes(norm.slice(0, CODE_LENGTH))[0] : undefined;
      return { h: r.code_hash, ...(g ? { g } : {}), at: r.revoked_at ?? new Date(now).toISOString() };
    });
  if (!add.length) return;
  const c = db();
  if (!c) throw new Error("db_missing");
  for (let attempt = 0; attempt < 8; attempt++) {
    const stored = await readTombstones();
    const value = { list: [...stored.list.filter((t) => blocksAt(t, now)), ...add] };
    // never the version just read, even within the same millisecond
    const updated_at = new Date(Math.max(Date.now(), stored.updatedAt ? Date.parse(stored.updatedAt) + 1 : 0)).toISOString();
    if (!stored.updatedAt) {
      const { error } = await c.from("celin_settings").insert({ key: RETIRED_KEY, value, updated_at });
      if (!error) return;
      if (error.code !== "23505") throw new Error(error.message);
    } else {
      // only over the version read above: a tombstone written meanwhile is never lost
      const { data, error } = await c.from("celin_settings").update({ value, updated_at }).eq("key", RETIRED_KEY).eq("updated_at", stored.updatedAt).select("key");
      if (error) throw new Error(error.message);
      if ((data as unknown[] | null)?.length) return;
    }
  }
  throw new Error("retired codes: the list kept changing while it was written");
}

/**
 * The numbers nobody may get now (read once per issueCode):
 * - `hashes`: every code someone may still type — not revoked (working, waiting, or expired less than
 *   REUSE_AFTER_DAYS ago: the admin can extend an expired code), revoked less than REUSE_AFTER_DAYS ago, or a deleted
 *   account's (tombstones) — so whoever remembers an old code never lands in another member's account;
 * - `prefixes`: the first four digits of every such older 12-digit code: the field sends four digits by itself, so a
 *   member typing an older code sends its first group first, and that must never be someone else's code (a deleted
 *   account's first groups are in `hashes`, as the hash of the four digits, or come from its tombstone's `e`);
 * - `mine`: the ids of the account's open codes (issueCode revokes them once the new one is stored).
 * Read one after another, in this order: a code revoked meanwhile left the open rows only to show up among the revoked
 * ones, and one deleted meanwhile had its tombstone written before the delete (or with it, by the database's trigger).
 * Read side by side, a revoke or delete between two reads could take a number out of every set.
 */
async function takenNumbers(userId: string, now: number): Promise<{ hashes: Set<string>; prefixes: Set<string>; mine: string[] }> {
  const c = db();
  if (!c) throw new Error("db_missing");
  const cutoff = new Date(now - REUSE_AFTER_DAYS * DAY_MS).toISOString();
  const cols = "id, user_id, code_hash, code_enc, revoked_at";
  type Row = TakenRow & Pick<CodeRow, "id" | "user_id">;
  const open = await allRows<Row>((a, b) => c.from(CODES).select(cols).is("revoked_at", null).order("created_at").order("id").range(a, b));
  const retired = await allRows<Row>((a, b) => c.from(CODES).select(cols).gte("revoked_at", cutoff).order("created_at").order("id").range(a, b));
  const tombstones = await readTombstones();
  const hashes = new Set<string>();
  const prefixes = new Set<string>();
  for (const r of [...open, ...retired]) {
    hashes.add(r.code_hash);
    const old = normalizeCode(revealCode(r));
    if (old.length === LEGACY_CODE_LENGTH) prefixes.add(old.slice(0, CODE_LENGTH));
  }
  for (const t of tombstones.list) {
    if (!blocksAt(t, now)) continue;
    hashes.add(t.h);
    if (t.g) hashes.add(t.g);
    const group = tombstoneGroup(t);
    if (group) prefixes.add(group);
  }
  return { hashes, prefixes, mine: open.filter((r) => r.user_id === userId).map((r) => r.id) };
}

/**
 * Whether a number just stored for an account (row `id`) is still nobody else's: no other row of it that someone may
 * still type — not revoked, or revoked less than REUSE_AFTER_DAYS ago — and no tombstone of it (or of an older code
 * it starts). takenNumbers read before the insert; a number issued to someone else after that read and revoked (or
 * its account deleted) before the insert passes the database's unique index (it only covers codes not revoked), and
 * is caught here. Each of its two reads gives up after STILL_FREE_READ_MS (an error: the issue takes its row back), so
 * an older issue for the account settling at the same moment knows how long to wait for it (SETTLE_MAX_MS).
 */
async function stillFree(c: NonNullable<ReturnType<typeof db>>, norm: string, id: string, now: number): Promise<boolean> {
  const hashes = codeHashes(norm);
  const { data, error } = await c.from(CODES).select("id, revoked_at").in("code_hash", hashes).neq("id", id).abortSignal(AbortSignal.timeout(STILL_FREE_READ_MS));
  if (error) throw readError(error);
  const cutoff = now - REUSE_AFTER_DAYS * DAY_MS;
  if (((data ?? []) as Pick<CodeRow, "id" | "revoked_at">[]).some((r) => !r.revoked_at || Date.parse(r.revoked_at) > cutoff)) return false;
  const { list } = await readTombstones(AbortSignal.timeout(STILL_FREE_READ_MS));
  return !list.some((t) => blocksAt(t, now) && (hashes.includes(t.h) || (t.g !== undefined && hashes.includes(t.g)) || tombstoneGroup(t) === norm));
}

/** A failed read as an Error; one that gave up on its time limit is a TimeoutError (the panel words it in Persian). */
function readError(error: { message: string }): Error {
  const e = new Error(error.message);
  if (/^(TimeoutError|AbortError)\b/.test(error.message)) e.name = "TimeoutError";
  return e;
}

/**
 * Codes that expired more than REUSE_AFTER_DAYS ago and were never revoked are retired at their expiry (revoked_at =
 * expires_at): they still read as expired (codeState), can no longer be extended, and their numbers (and an older
 * code's first group) are free again. Only while the expiry is the one read here (an extension at the same moment
 * wins). At most RETIRE_BATCH per call; a failure only leaves those numbers taken (logged).
 */
async function retireExpired(c: NonNullable<ReturnType<typeof db>>, now: number): Promise<void> {
  const cutoff = new Date(now - REUSE_AFTER_DAYS * DAY_MS).toISOString();
  const { data, error } = await c.from(CODES).select("id, expires_at").is("revoked_at", null).lt("expires_at", cutoff).order("expires_at").limit(RETIRE_BATCH);
  if (error) {
    console.error("[pro] retire expired codes", error.message);
    return;
  }
  const rows = (data ?? []) as { id: string; expires_at: string }[];
  for (let i = 0; i < rows.length; i += 10) {
    await Promise.all(
      rows.slice(i, i + 10).map(async (r) => {
        const { error: e } = await c.from(CODES).update({ revoked_at: r.expires_at }).eq("id", r.id).is("revoked_at", null).eq("expires_at", r.expires_at);
        if (e) console.error("[pro] retire expired code", e.message);
      }),
    );
  }
}

/**
 * Issues a new code for an account: the new code is stored first, then the account's earlier open codes are revoked,
 * so one account has one code at a time and a failed issue leaves the account's codes exactly as they were.
 * Returns the plain code (shown to the admin once, and sent to the member).
 * The number is a random 4-digit one that nobody may still type for another account (takenNumbers; codes that
 * expired more than a year ago are retired first, retireExpired); a number taken at the same moment by another issue
 * — or, before 20261215100000_celin_short_codes.sql, held by a code retired long ago — fails the database's unique
 * index (23505), and one whose other code was revoked (or whose account was deleted) after the numbers were read is
 * caught once stored (stillFree) and taken back; then the next number is tried. When no free number comes up in
 * ISSUE_TRIES draws, NoFreeCodeError. The account's own number is never drawn (it is taken), so the new row never
 * clashes with it.
 * Two issues for one account at the same moment (two admins or tabs, an approval and «کد تازه», an automatic Pro):
 * each revokes only the codes that were open when it read the numbers or were stored before its own (created_at, then
 * id), so the newer code survives. The older issue, when it reads its code back revoked, or finds a newer open code of
 * the account already stored, settles it itself (the newer issue may not see its row, stored late, or may fail and take
 * its own row back): it reads again, a little longer apart each time, while both are open, for up to SETTLE_MAX_MS —
 * longer than the newer issue can take to fail before its revoke (its number check, stillFree); none left and its own
 * row still works → it returns its code; a newer open code still there → it revokes its own row and watches the
 * account's codes a little longer (SETTLE_WATCH_MS, the newer issue's take-back round trip): if no code is open by
 * then (the newer issue took its row back as this one revoked its own), it reopens its own row and returns its code;
 * otherwise it throws CodeSupersededError instead of returning a code that does not work (or will not in a moment). A
 * newer issue whose revoke fails keeps its row when no code it was to replace is still open (the revoke went through
 * after all, or the older issue settled meanwhile): its code is then the account's only one, and it goes on as issued.
 * What is guaranteed: the account keeps a working code, unless the newer issue's database calls stall for longer than
 * the older one waits and watches (SETTLE_MAX_MS, then SETTLE_WATCH_MS) and it takes its row back after that — with no
 * lock in the database, some stall is always longer. Then the account has no open code (the admin issues one again).
 * `ifNoneOpen`: issue only while the account has no open code (else CodeSupersededError, nothing stored or revoked).
 * `replacedUse`: the newest use (redeemed_at, last_used_at) of the codes this issue replaced that were ever entered
 * (null: none was) — makePro carries its last use onto the Pro code (members.ts carryUse). `replacedLive`: a code this
 * issue was to replace was used — one it revoked (replacedUse), or one an older issue for the account revoked first (an
 * older makePro, which signs nobody out) — so the caller ends what was opened with it. `replacedCarried`: that use only
 * came with the code before it (carriedUse: the replaced Pro code itself was never entered; the admin is told so).
 */
export async function issueCode(
  userId: string,
  opts: { days?: number | null; requestId?: string | null; activate?: boolean; kind?: "member" | "pro"; ifNoneOpen?: boolean } = {},
): Promise<{ code: string; id: string; expiresAt: string | null; replacedLive: boolean; replacedCarried: boolean; replacedUse: CodeUse | null }> {
  const c = db();
  if (!c) throw new Error("db_missing");
  const now = new Date();
  const expiresAt = opts.days && opts.days > 0 ? new Date(now.getTime() + opts.days * DAY_MS).toISOString() : null;
  await retireExpired(c, now.getTime());
  const taken = await takenNumbers(userId, now.getTime());
  if (opts.ifNoneOpen && taken.mine.length) throw new CodeSupersededError(false);
  // random numbers, each looked at once, at most ISSUE_TRIES draws in all (inserts that hit 23505 included)
  const tried = new Set<string>();
  let draws = 0;
  const next = (): string | null => {
    while (draws < ISSUE_TRIES) {
      draws++;
      const norm = normalizeCode(generateCode());
      if (tried.has(norm)) continue;
      tried.add(norm);
      if (!taken.prefixes.has(norm) && !codeHashes(norm).some((h) => taken.hashes.has(h))) return norm;
    }
    return null;
  };
  let issued: { code: string; id: string; createdAt: string } | null = null;
  for (let norm = next(); norm && !issued; ) {
    const code = formatCode(norm);
    const row = {
      user_id: userId,
      code_hash: codeHashes(norm)[0],
      code_enc: encrypt(code),
      hint: codeHint(norm),
      request_id: opts.requestId ?? null,
      expires_at: expiresAt,
      redeemed_at: opts.activate ? now.toISOString() : null,
      // only Pro codes name their kind (the column comes with round five's database file; a membership code is the default)
      ...(opts.kind === "pro" ? { kind: "pro" } : {}),
    };
    const { data, error } = await c.from(CODES).insert(row).select("id, created_at").single();
    if (error || !data) {
      // taken a moment ago — or, until 20261215100000_celin_short_codes.sql has run, held by a code revoked long ago
      if (error?.code === "23505") {
        norm = next();
        continue;
      }
      throw new Error(error?.message ?? "insert failed");
    }
    const stored = data as { id: string; created_at: string };
    let free: boolean;
    try {
      free = await stillFree(c, norm, stored.id, now.getTime());
    } catch (e) {
      await takeBack(c, stored.id);
      throw e;
    }
    if (free) issued = { code, id: stored.id, createdAt: stored.created_at };
    else {
      await takeBack(c, stored.id);
      norm = next();
    }
  }
  if (!issued) throw noFreeCode(taken);
  // only now the account's earlier codes end: those open when the numbers were read, and any stored before this one
  // since (a concurrent issue that began earlier) — never a newer one. Replacing a code that was ever entered — still
  // working or expired since (a renewal) — ends what may have been opened with it: sessions and a password set from a
  // code session (members.ts endCodeAccess, on replacedLive)
  const at = `"${issued.createdAt}"`;
  const older = [...(taken.mine.length ? [`id.in.(${taken.mine.join(",")})`] : []), `created_at.lt.${at}`, `and(created_at.eq.${at},id.lt.${issued.id})`].join(",");
  const { data: replaced, error: revokeError } = await c
    .from(CODES)
    .update({ revoked_at: now.toISOString() })
    .eq("user_id", userId)
    .is("revoked_at", null)
    .neq("id", issued.id)
    .or(older)
    .select("id, redeemed_at, last_used_at, created_at");
  let replacedUse: CodeUse | null;
  let replacedLive: boolean;
  let replacedCarried: boolean;
  if (revokeError) {
    const left = await stillToReplace(c, userId, issued.id, older, taken.mine);
    if (!left || left.open) {
      // the new code is taken back, so the account keeps exactly the code it had
      await takeBack(c, issued.id);
      throw new Error(revokeError.message);
    }
    // none of them is open any more: the revoke went through after all (its answer was lost), or an older issue for
    // the account settled meanwhile and revoked its own row — taking this one back now would leave the account without
    // a code that works. A code that was open when the numbers were read and is revoked now was replaced here, or by
    // that older issue (which ends what it opened too: ending it twice does no harm)
    replacedUse = left.use;
    replacedLive = replacedUse !== null;
    replacedCarried = left.carried;
  } else {
    const rows = (replaced ?? []) as Pick<CodeRow, "id" | "redeemed_at" | "last_used_at" | "created_at">[];
    replacedUse = lastUse(rows);
    replacedLive = replacedUse !== null;
    replacedCarried = onlyCarried(rows);
    if (!replacedLive) {
      // a code it was to replace that an older issue for the account revoked first (makePro, which signs nobody out and
      // ends what that code opened only once it finds itself replaced): replaced all the same, so a use of it counts here
      // too and the admin is told of the sign-out (ending it twice does no harm). Not carried on (replacedUse): the
      // older issue ends it
      const other = await revokedAmong(c, taken.mine.filter((id) => !rows.some((r) => r.id === id)));
      replacedLive = wasUsed(other);
      replacedCarried = onlyCarried(other);
    }
  }
  const done = { code: issued.code, id: issued.id, expiresAt, replacedLive, replacedCarried, replacedUse };
  // a newer issue for the account at the same moment may already have replaced this code, or stored its own and be
  // about to: then this one is not handed out (it would stop working a moment later)
  let seen = await readBack(c, userId, issued.id);
  if (seen && (!seen.ownOpen || seen.newerOpen)) {
    // settled here, not left to the newer issue: it may not see this row (stored late) or fail and take its own back
    const since = Date.now();
    for (let i = 0; seen.ownOpen && seen.newerOpen && Date.now() - since < SETTLE_MAX_MS; i++) {
      await pause(SETTLE_PAUSES_MS[Math.min(i, SETTLE_PAUSES_MS.length - 1)]);
      seen = (await readBack(c, userId, issued.id)) ?? seen;
    }
    // no newer code is left open (that issue failed and took its row back) and this one still works: it is the code
    if (seen.ownOpen && !seen.newerOpen) return done;
    // the newer code stays the account's: this one, never shown or sent, must not stay open beside it — unless that
    // issue takes its row back just as this one steps aside (stepAside)
    if (seen.ownOpen && (await stepAside(c, userId, issued.id))) return done;
    // the codes this issue was to replace were replaced all the same — here or by the newer issue: one of them that was
    // used still ends what was opened with it (members.ts issueReplacing; the newer issue may have ended it too, or may
    // be makePro, which signs nobody out: ending it twice does no harm)
    throw new CodeSupersededError(replacedLive || wasUsed(await revokedAmong(c, taken.mine)));
  }
  return done;
}

/** How long each read of stillFree may take before it gives up. */
const STILL_FREE_READ_MS = 3000;
/**
 * How long an older issue that finds a newer open code waits for that issue's outcome (issueCode): longer than the
 * newer issue's two stillFree reads can take, the only steps after its insert that end in taking its row back however
 * this one settles. The pauses between its reads grow to the last one given here.
 */
const SETTLE_MAX_MS = 2 * STILL_FREE_READ_MS + 1500;
const SETTLE_PAUSES_MS = [150, 300, 600, 1000];
/**
 * After an older issue revoked its own row (stepAside): the pauses before each look at the account's open codes — about
 * two round trips of the newer issue's take-back (a delete, then a revoke if that fails), which may follow its look at
 * this row a moment before this one was revoked.
 */
const SETTLE_WATCH_MS = [100, 250, 500, 1000];

const pause = (ms: number) => new Promise((ok) => setTimeout(ok, ms));

/**
 * The older of two issues for an account, whose wait ended with the newer code still open: its own row is revoked, then
 * the account's codes are watched for SETTLE_WATCH_MS. The newer issue may take its row back right then (its failed
 * revoke saw this row still open a moment earlier): with no code open, this row is reopened — only while it is revoked
 * with the very time written here — and is the account's code (true), unless a newer code was stored meanwhile (then it
 * is revoked again). False: the newer code is the account's, or this row was revoked by someone else.
 */
async function stepAside(c: NonNullable<ReturnType<typeof db>>, userId: string, id: string): Promise<boolean> {
  const at = new Date().toISOString();
  const { data, error } = await c.from(CODES).update({ revoked_at: at }).eq("id", id).is("revoked_at", null).select("id");
  if (error) {
    console.error("[pro] a superseded code could not be revoked", error.message);
    return false;
  }
  if (!(data as unknown[] | null)?.length) return false;
  for (const ms of SETTLE_WATCH_MS) {
    await pause(ms);
    const { data: open, error: e } = await c.from(CODES).select("id").eq("user_id", userId).is("revoked_at", null).limit(1);
    if (e) {
      console.error("[pro] the account's codes could not be read", e.message);
      continue;
    }
    if ((open as unknown[] | null)?.length) continue;
    const { data: back, error: be } = await c.from(CODES).update({ revoked_at: null }).eq("id", id).eq("revoked_at", at).select("id");
    if (be || !(back as unknown[] | null)?.length) {
      if (be) console.error("[pro] a code could not be reopened", be.message);
      return false;
    }
    // a third issue may have stored its code between that look and the reopening: then that one is the account's
    const seen = await readBack(c, userId, id);
    if (!seen?.newerOpen) return true;
    await c.from(CODES).update({ revoked_at: new Date().toISOString() }).eq("id", id).is("revoked_at", null);
    return false;
  }
  return false;
}

/** Those of the codes `ids` (open when an issue read the numbers) that are revoked now; none when they cannot be read (logged). */
async function revokedAmong(c: NonNullable<ReturnType<typeof db>>, ids: string[]): Promise<Pick<CodeRow, "redeemed_at" | "last_used_at" | "created_at">[]> {
  if (!ids.length) return [];
  const { data, error } = await c.from(CODES).select("id, revoked_at, redeemed_at, last_used_at, created_at").in("id", ids);
  if (error) {
    console.error("[pro] the codes an issue replaced could not be read", error.message);
    return [];
  }
  return ((data ?? []) as Pick<CodeRow, "revoked_at" | "redeemed_at" | "last_used_at" | "created_at">[]).filter((r) => r.revoked_at);
}

/**
 * After a failed revoke (issueCode): the account's codes it was to replace — open when the numbers were read (`mine`),
 * or stored before the new row (`older`) — as they are now: whether one is still open, and the newest use of those open
 * then that were ever used (`use`, now that they are revoked; `carried`: only a use carried from the code before them).
 * Null when they cannot be read.
 */
async function stillToReplace(c: NonNullable<ReturnType<typeof db>>, userId: string, id: string, older: string, mine: string[]): Promise<{ open: boolean; use: CodeUse | null; carried: boolean } | null> {
  const { data, error } = await c.from(CODES).select("id, revoked_at, redeemed_at, last_used_at, created_at").eq("user_id", userId).neq("id", id).or(older);
  if (error) {
    console.error("[pro] the codes a new one replaces could not be read", error.message);
    return null;
  }
  const rows = (data ?? []) as Pick<CodeRow, "id" | "revoked_at" | "redeemed_at" | "last_used_at" | "created_at">[];
  const replaced = rows.filter((r) => mine.includes(r.id));
  return { open: rows.some((r) => !r.revoked_at), use: lastUse(replaced), carried: onlyCarried(replaced) };
}

/**
 * The account's codes as an issue reads them back: whether its own row `id` is still open, and whether a newer open
 * code of the account is stored. Null when they cannot be read (logged); throws when the row is gone (the account was
 * deleted meanwhile).
 */
async function readBack(c: NonNullable<ReturnType<typeof db>>, userId: string, id: string): Promise<{ ownOpen: boolean; newerOpen: boolean } | null> {
  const { data, error } = await c.from(CODES).select("id, created_at, revoked_at").eq("user_id", userId).or(`id.eq.${id},revoked_at.is.null`);
  if (error) {
    console.error("[pro] a new code could not be read back", error.message);
    return null;
  }
  const rows = (data ?? []) as Pick<CodeRow, "id" | "created_at" | "revoked_at">[];
  const own = rows.find((r) => r.id === id);
  if (!own) throw new UserError("این حساب در همین لحظه حذف شد؛ کدی صادر نشد.");
  return { ownOpen: !own.revoked_at, newerOpen: rows.some((r) => r.id !== id && !r.revoked_at && storedAfter(r, own)) };
}

/** Whether row `a` was stored after row `b`: created_at to the microsecond (Date.parse keeps milliseconds only), then id. */
export function storedAfter(a: Pick<CodeRow, "id" | "created_at">, b: Pick<CodeRow, "id" | "created_at">): boolean {
  const micros = (t: string) => Date.parse(t) * 1000 + Number(((/\.(\d+)/.exec(t)?.[1] ?? "") + "000000").slice(3, 6));
  const d = micros(a.created_at) - micros(b.created_at);
  return d > 0 || (d === 0 && a.id > b.id);
}

/** Takes a code just stored back (a failed issue): deleted, or, if that fails, revoked — never left working. */
async function takeBack(c: NonNullable<ReturnType<typeof db>>, id: string): Promise<void> {
  const { error } = await c.from(CODES).delete().eq("id", id);
  if (!error) return;
  const { error: revokeError } = await c.from(CODES).update({ revoked_at: new Date().toISOString() }).eq("id", id);
  if (revokeError) console.error("[pro] a new code could not be taken back after a failed issue", error.message, revokeError.message);
}

function noFreeCode(taken: { hashes: Set<string>; prefixes: Set<string> }): NoFreeCodeError {
  console.error(`[pro] no free code in ${ISSUE_TRIES} draws (${taken.hashes.size} codes and ${taken.prefixes.size} older first groups are taken)`);
  return new NoFreeCodeError();
}

/**
 * Whether four digits that matched no code start an older 12-digit code that is not revoked (working, waiting, or
 * expired: its 12 digits then get the answer that it has expired, which is what the member needs to hear): the field
 * sends an older code's first group by itself, so the member is told to keep typing (enterCode). Only those rows are
 * opened (revealCode), and only those of older codes (a 4-digit code's hint has 2 digits); `userId` limits it to one
 * account's codes.
 */
export async function startsLiveLegacyCode(input: string, userId?: string): Promise<boolean> {
  const norm = normalizeCode(input);
  const c = db();
  if (norm.length !== CODE_LENGTH || !c) return false;
  const rows = await allRows<Pick<CodeRow, "code_enc" | "hint">>((a, b) => {
    const q = c.from(CODES).select("code_enc, hint").is("revoked_at", null);
    return (userId ? q.eq("user_id", userId) : q).order("created_at").order("id").range(a, b);
  });
  return rows.some((r) => {
    if (String(r.hint ?? "").length === 2) return false;
    const old = normalizeCode(revealCode(r));
    return old.length === LEGACY_CODE_LENGTH && old.startsWith(norm);
  });
}

/**
 * Of the rows that share a code's hash (once a retired number is issued again: the old revoked row and the new one),
 * the one that counts: a working one (not revoked, not expired) first, else the newest. `rows` newest first.
 */
export function pickCodeRow<T extends Pick<CodeRow, "expires_at" | "redeemed_at" | "revoked_at">>(rows: T[], now = Date.now()): T | null {
  return rows.find((r) => ["active", "issued"].includes(codeState(r, now))) ?? rows[0] ?? null;
}

/** The code row for what someone typed (any state), or null. */
export async function findCode(input: string): Promise<CodeRow | null> {
  const norm = normalizeCode(input);
  const c = db();
  if (!norm || !c) return null;
  const { data, error } = await c.from(CODES).select(CODE_COLUMNS).in("code_hash", codeHashes(norm)).order("created_at", { ascending: false }).limit(20);
  if (error) throw new Error(error.message);
  return pickCodeRow((data ?? []) as CodeRow[]);
}

/** Whether any of these codes was ever entered (so a session or a code-made password may hang on it). */
export function wasUsed(rows: Pick<CodeRow, "redeemed_at" | "last_used_at">[]): boolean {
  return rows.some((r) => Boolean(r.redeemed_at || r.last_used_at));
}

/** When a code was first entered and last used (both set, as touchCode writes them). */
export interface CodeUse {
  redeemed_at: string;
  last_used_at: string;
}

/** The newest use among these codes (each stamp the latest of them, compared as times), null when none was ever entered. */
export function lastUse(rows: Pick<CodeRow, "redeemed_at" | "last_used_at">[]): CodeUse | null {
  const latest = (a: string, b: string) => (Date.parse(b) > Date.parse(a) ? b : a);
  let use: CodeUse | null = null;
  for (const r of rows) {
    const first = r.redeemed_at ?? r.last_used_at;
    const last = r.last_used_at ?? r.redeemed_at;
    if (!first || !last) continue;
    use = use ? { redeemed_at: latest(use.redeemed_at, first), last_used_at: latest(use.last_used_at, last) } : { redeemed_at: first, last_used_at: last };
  }
  return use;
}

/**
 * Whether a code's use came with the code it replaced (makePro carries a used code's last use onto the new Pro code as
 * its last_used_at, never as redeemed_at — members.ts carryUse) and this code itself was not entered since: never
 * entered (touchCode sets redeemed_at), and its last use is older than the code. Such a code reads as issued, not as an
 * active membership (codeState); the panel says the member signed in earlier with the code before it.
 */
export function carriedUse(c: Pick<CodeRow, "redeemed_at" | "last_used_at" | "created_at">): boolean {
  return !c.redeemed_at && Boolean(c.last_used_at) && Date.parse(c.last_used_at!) < Date.parse(c.created_at);
}

/** Whether these codes were used and every use among them came with a code before them (carriedUse): none was entered itself. */
export function onlyCarried(rows: Pick<CodeRow, "redeemed_at" | "last_used_at" | "created_at">[]): boolean {
  const used = rows.filter((r) => r.redeemed_at || r.last_used_at);
  return used.length > 0 && used.every(carriedUse);
}

/** Thrown by touchCode when the code was revoked (or replaced) between the lookup and its use. */
export class CodeRevokedError extends Error {
  constructor() {
    super("code_revoked");
    this.name = "CodeRevokedError";
  }
}

/**
 * Marks a code as entered (first time) and used now — only while it is not revoked: a code revoked at the same
 * moment is refused (CodeRevokedError) instead of opening a session that would outlive the revocation.
 */
export async function touchCode(row: CodeRow): Promise<void> {
  const now = new Date().toISOString();
  const { data, error } = await db()!
    .from(CODES)
    .update({ redeemed_at: row.redeemed_at ?? now, last_used_at: now })
    .eq("id", row.id)
    .is("revoked_at", null)
    .select("id");
  if (error) throw new Error(error.message);
  if (!(data as unknown[] | null)?.length) throw new CodeRevokedError();
}

export function revealCode(row: Pick<CodeRow, "code_enc">): string {
  return decrypt(row.code_enc);
}

/** The account's most recent membership request (for the "pending" / "declined" states), or null. */
export async function latestRequest(userId: string): Promise<{ status: "pending" | "approved" | "rejected"; reply: string; created_at: string } | null> {
  const c = db();
  if (!c) return null;
  const { data, error } = await c.from(REQUESTS).select("status, reply, created_at").eq("user_id", userId).order("created_at", { ascending: false }).limit(1).maybeSingle();
  if (error) {
    if (!isMissingTable(error)) console.error("[pro] request", error.message);
    return null;
  }
  return (data as { status: "pending" | "approved" | "rejected"; reply: string; created_at: string } | null) ?? null;
}
