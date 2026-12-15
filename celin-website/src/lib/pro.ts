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
 * rate-limited per IP (15 minutes and a day) and globally (actions/account.ts enterCode), the code never opens an
 * admin account, and issueCode never hands out a number that someone may still type for another account (a code
 * that works or was retired less than REUSE_AFTER_DAYS ago, or the first group of an older 12-digit code — the
 * field sends four digits by itself). An account whose accepted orders reach the threshold becomes Pro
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

/** issued = not entered yet; active = entered and still valid. */
export function codeState(c: Pick<CodeRow, "expires_at" | "redeemed_at" | "revoked_at">, now = Date.now()): CodeState {
  if (c.revoked_at) return "revoked";
  if (c.expires_at && Date.parse(c.expires_at) <= now) return "expired";
  return c.redeemed_at ? "active" : "issued";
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

/** What issueCode reads of every code that may block a number. */
type TakenRow = Pick<CodeRow, "code_enc" | "revoked_at"> & { code_hash: string };

/**
 * The numbers nobody may get now (read once per issueCode):
 * - `hashes`: every code someone may still type — not revoked (working, waiting, or expired: the admin can extend an
 *   expired code), or revoked less than REUSE_AFTER_DAYS ago — so whoever remembers an old code never lands in
 *   another member's account;
 * - `prefixes`: the first four digits of every such older 12-digit code: the field sends four digits by itself, so a
 *   member typing an older code sends its first group first, and that must never be someone else's code.
 */
async function takenNumbers(now: number): Promise<{ hashes: Set<string>; prefixes: Set<string> }> {
  const c = db();
  if (!c) throw new Error("db_missing");
  const cutoff = new Date(now - REUSE_AFTER_DAYS * 86400_000).toISOString();
  const cols = "code_hash, code_enc, revoked_at";
  const [open, retired] = await Promise.all([
    allRows<TakenRow>((a, b) => c.from(CODES).select(cols).is("revoked_at", null).order("created_at").order("id").range(a, b)),
    allRows<TakenRow>((a, b) => c.from(CODES).select(cols).gte("revoked_at", cutoff).order("created_at").order("id").range(a, b)),
  ]);
  const hashes = new Set<string>();
  const prefixes = new Set<string>();
  for (const r of [...open, ...retired]) {
    hashes.add(r.code_hash);
    const old = normalizeCode(revealCode(r));
    if (old.length === LEGACY_CODE_LENGTH) prefixes.add(old.slice(0, CODE_LENGTH));
  }
  return { hashes, prefixes };
}

/**
 * Issues a new code for an account: earlier codes that are still open are revoked, so one account has one
 * code at a time. Returns the plain code (shown to the admin once, and sent to the member).
 * The number is a random 4-digit one that nobody may still type for another account (takenNumbers); a number taken
 * at the same moment by another issue fails the database's unique index (23505) and the next number is tried. When
 * no free number comes up in ISSUE_TRIES draws, NoFreeCodeError — before the account's code is revoked when no number
 * was free from the start, so the account keeps the code it has.
 */
export async function issueCode(
  userId: string,
  opts: { days?: number | null; requestId?: string | null; activate?: boolean; kind?: "member" | "pro" } = {},
): Promise<{ code: string; id: string; expiresAt: string | null; replacedLive: boolean }> {
  const c = db();
  if (!c) throw new Error("db_missing");
  const now = new Date();
  const expiresAt = opts.days && opts.days > 0 ? new Date(now.getTime() + opts.days * 86400_000).toISOString() : null;
  const taken = await takenNumbers(now.getTime());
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
  let norm = next();
  if (!norm) throw noFreeCode(taken);
  // replacing a code that was ever entered — still working or expired since (a renewal) — ends what may have
  // been opened with it: sessions and a password set from a code session (members.ts endCodeAccess)
  const { data: open, error: revokeError } = await c.from(CODES).update({ revoked_at: now.toISOString() }).eq("user_id", userId).is("revoked_at", null).select("redeemed_at, last_used_at");
  if (revokeError) throw new Error(revokeError.message);
  const replacedLive = wasUsed((open ?? []) as Pick<CodeRow, "redeemed_at" | "last_used_at">[]);
  while (norm) {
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
    const { data, error } = await c.from(CODES).insert(row).select("id").single();
    if (!error && data) return { code, id: (data as { id: string }).id, expiresAt, replacedLive };
    // taken a moment ago — or, until 20261215100000_celin_short_codes.sql has run, held by a code revoked long ago
    if (error?.code !== "23505") throw new Error(error?.message ?? "insert failed");
    norm = next();
  }
  throw noFreeCode(taken);
}

function noFreeCode(taken: { hashes: Set<string>; prefixes: Set<string> }): NoFreeCodeError {
  console.error(`[pro] no free code in ${ISSUE_TRIES} draws (${taken.hashes.size} codes and ${taken.prefixes.size} older first groups are taken)`);
  return new NoFreeCodeError();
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
