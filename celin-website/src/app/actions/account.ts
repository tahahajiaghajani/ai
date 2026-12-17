"use server";

import { after } from "next/server";
import { canActivateAdmin, endSession } from "@/lib/admin-auth";
import {
  EMAIL_RE,
  PASSWORD_MAX,
  PASSWORD_MIN,
  PROFILE_COLUMNS,
  USERS,
  checkPassword,
  codeDevice,
  currentUser,
  endUserSession,
  hashPassword,
  isAdminRow,
  isKnownDevice,
  markCodeDevice,
  markKnownDevice,
  sessionState,
  setProHint,
  startUserSession,
  type Account,
} from "@/lib/auth";
import { hashIp, sha256 } from "@/lib/crypto";
import { db, isMissingColumn, isMissingTable, missingDbVars } from "@/lib/db";
import { formatDate, normalizePhone, num } from "@/lib/format";
import { href } from "@/lib/i18n";
import { markAllRead } from "@/lib/messages";
import { notifyTeam } from "@/lib/notify";
import { CodeRevokedError, codeState, findCode, normalizeCode, proStatus, REQUESTS, startsLiveLegacyCode, touchCode } from "@/lib/pro";
import { allow, limited, limitedUntil, release, takeSlot, type Slot } from "@/lib/rate-limit";
import { clientIp } from "@/lib/request";
import { getSettings } from "@/lib/settings";
import { langOf, text, type Lang, type Result } from "@/lib/action";

const MSG = {
  db: { fa: "حساب کاربری موقتاً در دسترس نیست؛ کمی بعد دوباره امتحان کنید.", en: "Accounts are temporarily unavailable — please try again later." },
  // accounts are not set up on this deployment yet (no database): calm words for visitors, details in the server log
  soonSignUp: { fa: "ثبت‌نام به‌زودی فعال می‌شود.", en: "Accounts open soon." },
  soon: { fa: "ورود به حساب به‌زودی فعال می‌شود.", en: "Accounts open soon." },
  adminPassword: { fa: "رمز حساب مدیر را باید از پنل مدیریت (کاربران) تعیین کرد.", en: "The password of an admin account is set in the admin panel (Users)." },
  rate: { fa: "تلاش‌های زیادی انجام شد؛ چند دقیقه‌ی دیگر دوباره امتحان کنید.", en: "Too many attempts — please try again in a few minutes." },
  // codes from one address in a day: it lasts until that address's day (24 hours from its first counted try) ends, so
  // no minutes are promised; signed in, without the advice to sign in (ipDayIn)
  ipDay: {
    fa: "از این اینترنت امروز بیش از حد کد وارد شده است؛ بعداً دوباره امتحان کنید، یا اگر رمز عبور دارید با شماره و رمز وارد شوید.",
    en: "Too many codes were entered from this connection today. Please try again later, or sign in with your number and password if you have one.",
  },
  ipDayIn: { fa: "از این اینترنت امروز بیش از حد کد وارد شده است؛ بعداً دوباره امتحان کنید.", en: "Too many codes were entered from this connection today. Please try again later." },
  // signed in while code entry is paused: the account's own failures of the day are used up (VOUCHED_ALLOWANCE)
  acctDay: { fa: "امروز برای این حساب بیش از حد کد نادرست وارد شده است؛ بعداً دوباره امتحان کنید.", en: "Too many wrong codes were entered for this account today. Please try again later." },
  // code entry paused for everyone (failed-attempt budgets): the same for everyone, it may last up to a day
  paused: {
    fa: "ورود با کد فعلاً متوقف است؛ کمی بعد دوباره امتحان کنید، یا اگر رمز عبور دارید با شماره و رمز وارد شوید.",
    en: "Signing in with a code is paused for now. Please try again later, or sign in with your number and password if you have one.",
  },
  name: { fa: "نام و نام خانوادگی را بنویسید.", en: "Please enter your full name." },
  phone: { fa: "شماره‌ی موبایل معتبر نیست (مثلاً ۰۹۱۲۳۴۵۶۷۸۹).", en: "Please enter a valid Iranian mobile number (e.g. 09123456789)." },
  email: { fa: "نشانی ایمیل معتبر نیست.", en: "The e-mail address is not valid." },
  password: { fa: "رمز عبور باید دست‌کم ۸ نویسه باشد.", en: "The password must be at least 8 characters." },
  exists: { fa: "با این شماره قبلاً حساب ساخته شده است؛ وارد شوید.", en: "An account with this number already exists — please sign in." },
  emailTaken: { fa: "این ایمیل برای حساب دیگری ثبت شده است.", en: "This e-mail is already used by another account." },
  // the same answer for an unknown number, a wrong password and an account without a password (no hint that it exists)
  wrong: {
    fa: "شماره (یا ایمیل) یا رمز عبور درست نیست. اگر حساب شما را فروشگاه ساخته و رمزی ندارید، با کد خود وارد شوید.",
    en: "The number (or e-mail) or password is not correct. If the store created your account and you have no password, sign in with your code.",
  },
  disabled: { fa: "این حساب غیرفعال شده است؛ با فروشگاه تماس بگیرید.", en: "This account has been disabled — please contact the store." },
  signedOut: { fa: "نشست شما پایان یافته است؛ دوباره وارد شوید.", en: "Your session has ended — please sign in again." },
  saved: { fa: "ذخیره شد.", en: "Saved." },
  passwordChanged: { fa: "رمز عبور ذخیره شد.", en: "Your password has been saved." },
  currentWrong: { fa: "رمز فعلی درست نیست.", en: "The current password is not correct." },
  // one answer for every code that does not work (4 or 12 digits; revoked, another account's…): it names no length
  codeBad: { fa: "این کد معتبر نیست. کد را همان‌طور که دریافت کرده‌اید وارد کنید.", en: "This code is not valid. Enter the code exactly as you received it." },
  codeRevoked: { fa: "این کد دیگر فعال نیست؛ برای کد تازه با فروشگاه تماس بگیرید.", en: "This code is no longer active — contact the store for a new one." },
  codeExpired: { fa: "اعتبار این کد به پایان رسیده است؛ برای تمدید با فروشگاه تماس بگیرید.", en: "This code has expired — contact the store to renew it." },
  // a membership code or a Pro code: the words fit both
  proOn: { fa: "کد پذیرفته شد؛ قیمت‌ها اکنون برای شما نمایش داده می‌شود.", en: "Code accepted — prices are now shown to you." },
  alreadyPro: { fa: "عضویت شما فعال است.", en: "Your membership is already active." },
  alreadyProAccount: { fa: "حساب شما Pro است و همه‌ی قیمت‌ها را با قیمت عمده می‌بینید.", en: "Your account is Pro — you already see every price at the wholesale price." },
  pending: { fa: "درخواست عضویت قبلی شما در حال بررسی است.", en: "Your earlier membership request is still being reviewed." },
  requested: { fa: "درخواست عضویت شما ثبت شد. پس از بررسی، کد عضویت برایتان ارسال می‌شود.", en: "Your membership request has been received. Once it is reviewed, your membership code will be sent to you." },
  business: { fa: "نام فروشگاه یا کسب‌وکار را بنویسید (اگر خرید شخصی است، «شخصی» بنویسید).", en: "Please enter your shop or business name (or “personal”)." },
  failed: { fa: "مشکلی پیش آمد؛ دوباره امتحان کنید.", en: "Something went wrong — please try again." },
};

/** Same-site path to return to after signing in; anything else falls back to the account page. */
function safeNext(v: unknown, lang: Lang): string {
  const s = typeof v === "string" ? v : "";
  return /^\/(?![/\\])[^\s]*$/.test(s) && !s.startsWith("/admin") ? s : href(lang, "/account");
}

/**
 * After a password sign-in, for someone who came from the panel: an admin goes back there; an account that
 * may still be made admin goes to /admin/login, which asks once for the admin password; anyone else goes to
 * their account.
 */
function nextAfterSignIn(v: unknown, lang: Lang, a: Pick<Account, "role" | "phone">): string {
  const s = typeof v === "string" ? v : "";
  if (/^\/admin(?:[/?#]|$)/.test(s) && /^\/(?![/\\])[^\s]*$/.test(s)) {
    if (isAdminRow(a)) return /^\/admin\/login/.test(s) ? "/admin" : s;
    if (canActivateAdmin(a)) return "/admin/login";
  }
  return safeNext(v, lang);
}

/** Accounts need the database: visitors get a calm answer, the server log names what is missing. */
function accountsOff(where: string, missing: string[] = missingDbVars()): void {
  console.error(
    `[account] ${where}: accounts are not available — ${missing.length ? `set ${missing.join(" and ")} (Vercel → Settings → Environment Variables) and redeploy` : "run the SQL files in supabase/migrations (Admin → Connections)"}`,
  );
}

const goodPassword = (p: string) => p.length >= PASSWORD_MIN && p.length <= PASSWORD_MAX;

async function ipKey(): Promise<string> {
  return hashIp(await clientIp());
}

export async function signUp(input: Record<string, unknown>): Promise<Result<{ next: string }>> {
  const lang = langOf(input.lang);
  if (text(input.website, 200)) return { ok: false, error: MSG.failed[lang] }; // honeypot
  const name = text(input.name, 80);
  const phone = normalizePhone(text(input.phone, 30));
  const email = text(input.email, 160).toLowerCase();
  const password = typeof input.password === "string" ? input.password : "";
  if (name.length < 2) return { ok: false, error: MSG.name[lang], field: "name" };
  if (!phone) return { ok: false, error: MSG.phone[lang], field: "phone" };
  if (email && !EMAIL_RE.test(email)) return { ok: false, error: MSG.email[lang], field: "email" };
  if (!goodPassword(password)) return { ok: false, error: MSG.password[lang], field: "password" };
  const c = db();
  if (!c) {
    accountsOff("sign-up");
    return { ok: false, error: MSG.soonSignUp[lang] };
  }
  if (!(await allow(`signup:${await ipKey()}`, 3600, 6))) return { ok: false, error: MSG.rate[lang] };

  // a new account is never an admin (not even with a number from ADMIN_PHONES): see activateAdmin
  const role = "user" as const;
  const row = { phone, email, name, password_hash: await hashPassword(password), business: text(input.business, 120), city: text(input.city, 80), last_sign_in_at: new Date().toISOString() };
  const { data, error } = await c.from(USERS).insert(row).select("id").single();
  if (error || !data) {
    if (error?.code === "23505") return /email/i.test(error.message) ? { ok: false, error: MSG.emailTaken[lang], field: "email" } : { ok: false, error: MSG.exists[lang], field: "phone" };
    if (isMissingTable(error)) {
      accountsOff("sign-up", []);
      return { ok: false, error: MSG.soonSignUp[lang] };
    }
    console.error("[account] sign-up", error?.message);
    return { ok: false, error: MSG.db[lang] };
  }
  const id = (data as { id: string }).id;
  await startUserSession({ id, session_version: 0, role, phone }, false);
  await markKnownDevice(id, row.password_hash);
  return { ok: true, next: nextAfterSignIn(input.next, lang, { role, phone }) };
}

export async function signIn(input: Record<string, unknown>): Promise<Result<{ next: string; pro: boolean }>> {
  const lang = langOf(input.lang);
  const login = text(input.login, 160);
  const password = typeof input.password === "string" ? input.password : "";
  const phone = normalizePhone(login);
  const email = phone ? "" : login.toLowerCase();
  if ((!phone && !EMAIL_RE.test(email)) || !password || password.length > PASSWORD_MAX) return { ok: false, error: MSG.wrong[lang] };
  const c = db();
  if (!c) {
    accountsOff("sign-in");
    return { ok: false, error: MSG.soon[lang] };
  }
  // per IP, and per IP and account
  const ip = await ipKey();
  const who = sha256(phone || email).slice(0, 24);
  if (!(await allow(`signin:${ip}`, 600, 12)) || !(await allow(`signin:${ip}:${who}`, 900, 6))) return { ok: false, error: MSG.rate[lang] };
  const q = c.from(USERS).select(`${PROFILE_COLUMNS}, password_hash`);
  const { data, error } = await (phone ? q.eq("phone", phone) : q.eq("email", email)).limit(1).maybeSingle();
  if (error) {
    if (isMissingTable(error)) {
      accountsOff("sign-in", []);
      return { ok: false, error: MSG.soon[lang] };
    }
    console.error("[account] sign-in", error.message);
    return { ok: false, error: MSG.db[lang] };
  }
  const user = data as (Account & { password_hash: string | null }) | null;
  // a looser per-account ceiling counts failures only; a browser that signed in here before with the current
  // password has a ceiling of its own (higher, not none), so strangers cannot lock its owner out
  const failKey = `signin-fail:${who}`;
  const knownKey = user && (await isKnownDevice(user.id, user.password_hash)) ? `signin-fail-dev:${who}` : "";
  if (knownKey ? await limited(knownKey, 3600, 100) : await limited(failKey, 3600, 40)) return { ok: false, error: MSG.rate[lang] };
  // an account without a password gets the same answer (and timing) as a wrong password
  if (!(await checkPassword(password, user?.password_hash)) || !user) {
    await allow(failKey, 3600, 40);
    if (knownKey) await allow(knownKey, 3600, 100);
    return { ok: false, error: MSG.wrong[lang] };
  }
  if (user.disabled) return { ok: false, error: MSG.disabled[lang] };
  await c.from(USERS).update({ last_sign_in_at: new Date().toISOString() }).eq("id", user.id);
  const pro = (await proStatus(user.id)).active;
  await startUserSession(user, pro);
  await markKnownDevice(user.id, user.password_hash);
  return { ok: true, next: nextAfterSignIn(input.next, lang, user), pro };
}

/**
 * Failed code attempts from everywhere together. With 9,000 numbers, the per-address limits do not stop someone
 * guessing from many addresses; these do: once one is used up, code entry is paused for everyone until its window ends
 * (an hour, or a day, from the window's first code attempt — any attempt opens it, failed or not) — signing in with a password is not affected, and a
 * browser that proved an account may still enter that account's code (VOUCHED_ALLOWANCE) — and the team is told once
 * per window. A slot is taken before a code is looked at and given back, to the window it went into, when the answer
 * is not a failure, so requests sent side by side never get more tries than the budget (also across a window's end).
 */
const CODE_FAIL_BUDGETS = [
  { key: "code-fail:global:h", window: 3600, max: 30, span: "یک ساعت" },
  { key: "code-fail:global:d", window: 86400, max: 150, span: "یک روز" },
] as const;

/** While code entry is paused: the failures a day a browser that proved an account may still make (signed in to it, or its code-device mark). */
const VOUCHED_ALLOWANCE = { window: 86400, max: 5 };

/** When entering a code opens again, while a failed-attempt budget is used up; null while it is open. */
async function codesPausedUntil(): Promise<number | null> {
  const ends = (await Promise.all(CODE_FAIL_BUDGETS.map((b) => limitedUntil(b.key, b.window, b.max)))).filter((e): e is number => e !== null);
  return ends.length ? Math.max(...ends) : null;
}

/** A budget that a failed attempt (or a refused slot) found used up tells the team, once per window, after the answer and never in its way. */
async function tellTeamIfPaused(): Promise<void> {
  for (const b of CODE_FAIL_BUDGETS) {
    const until = await limitedUntil(b.key, b.window, b.max);
    // the key names the window: only the first request that finds it used up sends the message
    if (until === null || !(await allow(`code-fail:told:${b.key}:${until}`, b.window, 1))) continue;
    after(async () => {
      try {
        await notifyTeam(
          `ورود با کد عضویت به‌خاطر تلاش‌های ناموفق زیاد تا ${formatDate(new Date(until).toISOString(), "fa", true)} متوقف شد؛ ورود با رمز عبور کار می‌کند، و مرورگری که پیش‌تر با کد همان حساب وارد شده هم می‌تواند وارد شود.\n${num(b.max, "fa")} تلاش ناموفق با کد در ${b.span}، از همه‌ی نشانی‌ها با هم.`,
        );
      } catch (e) {
        console.error("[account] code pause message", e);
      }
    });
  }
}

/**
 * The account a browser proves while code entry is paused: the one it is signed in to, else the one whose code signed
 * in here before (codeDevice), while that account may sign in with a code (not admin, not disabled); null otherwise.
 */
async function vouchedAccount(me: Account | null): Promise<string | null> {
  if (me) return me.id;
  const mark = await codeDevice();
  if (!mark) return null;
  const { data, error } = await db()!.from(USERS).select("role, disabled").eq("id", mark.id).maybeSingle();
  const u = data as Pick<Account, "role" | "disabled"> | null;
  return !error && u && !isAdminRow(u) && !u.disabled ? mark.id : null;
}

/**
 * Enters a membership or Pro code (4 digits, or an older 12-digit one). Signed in: unlocks stock and prices on this
 * account (the code must be its own). Signed out: the code also signs its account in — the way in for accounts the
 * admin created without a password (the owner's choice: the code alone, no phone number). Four digits can be
 * guessed, so attempts are limited per IP (10 in 15 minutes, 30 a day; an IPv6 /64 is one address) and from
 * everywhere together (60 a minute), failed attempts from everywhere together pause code entry (30 an hour, 150 a
 * day: CODE_FAIL_BUDGETS; a slot is taken before the lookup), and the answers do not map the numbers: signed out, a
 * revoked code, an admin account's and a disabled account's code answer exactly like an unknown one (only an expired
 * code says so); signed in, so does another account's code. Four digits that start an older 12-digit code that is not
 * revoked answer `more` (the member is typing it; the field asks for the rest) — that answer and a success are the
 * only ones not counted as failed.
 * The pause is checked first (a member trying again while it lasts uses up none of their own limits) and answered the
 * same for everyone (MSG.paused), except for a browser that proves an account (vouchedAccount): it may enter that
 * account's code, with VOUCHED_ALLOWANCE failures a day of its own and none of everyone's budget; any other code from
 * a signed-out browser gets the pause answer too. A signed-in request never gets the pause answer (it says to sign in):
 * a wrong code gets the usual answer, counted against that allowance, and MSG.acctDay once it is used up. The per-IP
 * daily limit answers MSG.ipDay (it lasts until 24 hours after the address's first counted try; looked at before the
 * 15-minute one, so an address whose day is used up never hears «a few minutes» again; signed in, MSG.ipDayIn, without
 * the advice to sign in), the others MSG.rate.
 */
export async function enterCode(input: Record<string, unknown>): Promise<Result<{ next: string; signedIn: boolean }> | { ok: false; more: true; error?: undefined; field?: undefined }> {
  const lang = langOf(input.lang);
  const norm = normalizeCode(text(input.code, 40));
  const c = db();
  if (!c) {
    accountsOff("pro code");
    return { ok: false, error: MSG.soon[lang] };
  }
  const paused = { ok: false as const, error: MSG.paused[lang] };
  const me = await currentUser();
  let vouched = (await codesPausedUntil()) !== null ? await vouchedAccount(me) : undefined;
  if (vouched === null) return paused;
  const ip = await ipKey();
  // an address whose day is used up hears so on every try (never «a few minutes»), and its tries no longer fill the
  // 15-minute window; a member signed in is not told to sign in
  const ipDay = { ok: false as const, error: (me ? MSG.ipDayIn : MSG.ipDay)[lang] };
  if (await limited(`code-day:${ip}`, 86400, 30)) return ipDay;
  if (!(await allow(`code:${ip}`, 900, 10))) return { ok: false, error: MSG.rate[lang] };
  if (!(await allow(`code-day:${ip}`, 86400, 30))) return ipDay;
  if (!(await allow("code:global", 60, 60))) return { ok: false, error: MSG.rate[lang] };
  // a slot of each budget before the code is looked at (celin_hit_rate_limit counts and answers in one step); given
  // back only to the window it went into (takeSlot notes which one that is)
  const allowance = (id: string) => [{ key: `code-fail:acct:${id}`, ...VOUCHED_ALLOWANCE }];
  const held: Slot[] = [];
  const giveBack = () => Promise.all(held.splice(0).map((s) => release(s).catch((e) => console.error("[account] code slot", e))));
  const take = async (slots: readonly { key: string; window: number; max: number }[]) => {
    for (const s of slots) {
      const { allowed, slot } = await takeSlot(s.key, s.window, s.max);
      if (!allowed) return false;
      held.push(slot);
    }
    return true;
  };
  if (!(await take(vouched ? allowance(vouched) : CODE_FAIL_BUDGETS))) {
    await giveBack();
    if (!vouched) await tellTeamIfPaused();
    // signed in, never the pause answer (it says to sign in): the account's own allowance, also when the pause begins
    // with this very request
    if (!me) return paused;
    if (vouched || !(await take(allowance(me.id)))) return { ok: false, error: MSG.acctDay[lang] };
    vouched = me.id;
  }
  const failed = async (error: string = MSG.codeBad[lang]) => {
    if (!vouched) await tellTeamIfPaused();
    return { ok: false as const, error, field: "code" };
  };
  // while paused, a signed-out browser's code that is not its vouched account's is answered like the pause itself (and
  // uses its allowance); signed in, it gets the usual answers
  const pausedFor = vouched && !me;
  if (!norm) return pausedFor ? paused : failed();
  let row;
  try {
    row = await findCode(norm);
  } catch (e) {
    console.error("[account] code lookup", e);
    await giveBack();
    return { ok: false, error: MSG.db[lang] };
  }
  if (pausedFor && row && row.user_id !== vouched) return paused;
  if (!row) {
    // the first group of an older 12-digit code that is not revoked: the field sent it by itself, the member types on
    let more = false;
    try {
      more = await startsLiveLegacyCode(norm, vouched);
    } catch (e) {
      console.error("[account] older code lookup", e);
    }
    if (more) {
      await giveBack();
      return { ok: false, more: true };
    }
    return pausedFor ? paused : failed();
  }

  if (me && me.id !== row.user_id) return failed();
  const state = codeState(row);
  if (state === "revoked") return failed(me ? MSG.codeRevoked[lang] : MSG.codeBad[lang]);
  if (state === "expired") return failed(MSG.codeExpired[lang]);
  let user: Account | null = me;
  if (!user) {
    const { data, error } = await c.from(USERS).select(`${PROFILE_COLUMNS}, password_hash`).eq("id", row.user_id).maybeSingle();
    if (error) {
      await giveBack();
      return { ok: false, error: MSG.db[lang] };
    }
    const found = data as (Account & { password_hash: string | null }) | null;
    // never an admin account (the panel is opened with the password only; a code travels by SMS, WhatsApp…) and never
    // a disabled one — answered like an unknown code, so trying numbers tells nothing about the accounts
    if (!found || isAdminRow(found) || found.disabled) return failed();
    const { password_hash: _, ...rest } = found;
    user = rest;
  }
  if (user.disabled) return failed(MSG.disabled[lang]);
  try {
    await touchCode(row);
  } catch (e) {
    // revoked or replaced a moment ago: refused, so no session outlives the revocation
    if (e instanceof CodeRevokedError) return failed(me ? MSG.codeRevoked[lang] : MSG.codeBad[lang]);
    console.error("[account] code touch", e);
    await giveBack();
    return { ok: false, error: MSG.failed[lang] };
  }
  if (me) {
    // already signed in: the session stays as it is, only the price layer is told
    await setProHint(true);
  } else {
    await c.from(USERS).update({ last_sign_in_at: new Date().toISOString() }).eq("id", user.id);
    await startUserSession(user, true, "code");
  }
  // this browser has proved the account: it may enter its code while code entry is paused
  await markCodeDevice(user);
  await giveBack();
  return { ok: true, message: MSG.proOn[lang], next: safeNext(input.next, lang), signedIn: !me };
}

/** Signs out of the account (and of an admin password session in this browser); the page then reloads. */
export async function signOut(): Promise<void> {
  await endUserSession();
  await endSession();
}

async function signedIn(lang: Lang): Promise<Account | { ok: false; error: string }> {
  const me = await currentUser();
  return me ?? { ok: false, error: MSG.signedOut[lang] };
}

export async function updateProfile(input: Record<string, unknown>): Promise<Result> {
  const lang = langOf(input.lang);
  const me = await signedIn(lang);
  if ("ok" in me) return me;
  const name = text(input.name, 80);
  const email = text(input.email, 160).toLowerCase();
  if (name.length < 2) return { ok: false, error: MSG.name[lang], field: "name" };
  if (email && !EMAIL_RE.test(email)) return { ok: false, error: MSG.email[lang], field: "email" };
  // «this e-mail is used by another account» must not become a free lookup
  if (!(await allow(`profile:${me.id}`, 3600, 30))) return { ok: false, error: MSG.rate[lang] };
  const { error } = await db()!
    .from(USERS)
    .update({
      name,
      email,
      business: text(input.business, 120),
      city: text(input.city, 80),
      address: text(input.address, 400),
      postal_code: text(input.postal_code, 20),
      updated_at: new Date().toISOString(),
    })
    .eq("id", me.id);
  if (error) {
    if (error.code === "23505") return { ok: false, error: MSG.emailTaken[lang], field: "email" };
    console.error("[account] update profile", error.message);
    return { ok: false, error: MSG.failed[lang] };
  }
  return { ok: true, message: MSG.saved[lang] };
}

/**
 * Sets a new password. Accounts without one (created by the admin, signed in with their code) set it
 * without the current password; such a password stays tied to the code: when the admin revokes or replaces
 * the code, it is removed again (members.ts), so a leaked code cannot be turned into a lasting password.
 */
export async function changePassword(input: Record<string, unknown>): Promise<Result> {
  const lang = langOf(input.lang);
  const s = await sessionState();
  if (s.state !== "ok") return { ok: false, error: MSG.signedOut[lang] };
  const me = s.user;
  const current = typeof input.current === "string" ? input.current : "";
  const next = typeof input.password === "string" ? input.password : "";
  if (!goodPassword(next)) return { ok: false, error: MSG.password[lang], field: "password" };
  if (!(await allow(`password:${me.id}`, 900, 6))) return { ok: false, error: MSG.rate[lang] };
  const c = db()!;
  let row = await c.from(USERS).select("password_hash, password_from_code").eq("id", me.id).maybeSingle();
  if (isMissingColumn(row.error)) row = await c.from(USERS).select("password_hash").eq("id", me.id).maybeSingle();
  if (row.error) {
    console.error("[account] read password", row.error.message);
    return { ok: false, error: MSG.failed[lang] };
  }
  const data = row.data as { password_hash: string | null; password_from_code?: boolean } | null;
  const stored = data?.password_hash ?? null;
  if (stored && !(await checkPassword(current, stored))) return { ok: false, error: MSG.currentWrong[lang], field: "current" };
  if (!stored && isAdminRow(me)) return { ok: false, error: MSG.adminPassword[lang] };
  const ver = me.session_version + 1;
  const fields = { password_hash: await hashPassword(next), session_version: ver, updated_at: new Date().toISOString() };
  const fromCode = !stored || data?.password_from_code === true;
  const write = (f: Record<string, unknown>) => c.from(USERS).update(f).eq("id", me.id).eq("session_version", me.session_version);
  let { error } = await write({ ...fields, password_from_code: fromCode });
  if (isMissingColumn(error)) ({ error } = await write(fields)); // before the hardening migration
  if (error) {
    console.error("[account] set password", error.message);
    return { ok: false, error: MSG.failed[lang] };
  }
  await startUserSession({ ...me, session_version: ver }, (await proStatus(me.id)).active, stored || s.via === "pw" ? "pw" : "code");
  // the old password's known-device cookie no longer counts; this browser, which just proved the account, does
  if (stored || s.via === "pw") await markKnownDevice(me.id, fields.password_hash);
  return { ok: true, message: MSG.passwordChanged[lang] };
}

export async function requestPro(input: Record<string, unknown>): Promise<Result> {
  const lang = langOf(input.lang);
  const me = await signedIn(lang);
  if ("ok" in me) return me;
  const status = await proStatus(me.id);
  if (status.active) return { ok: false, error: (status.level === "pro" ? MSG.alreadyProAccount : MSG.alreadyPro)[lang] };
  const c = db()!;
  const { data: open } = await c.from(REQUESTS).select("id").eq("user_id", me.id).eq("status", "pending").limit(1).maybeSingle();
  if (open) return { ok: false, error: MSG.pending[lang] };
  if (!(await allow(`pro-request:${me.id}`, 86400, 3))) return { ok: false, error: MSG.rate[lang] };
  const business = text(input.business, 120);
  if (business.length < 2) return { ok: false, error: MSG.business[lang], field: "business" };
  const kinds = ["retail", "online", "wholesale", "personal", "other"];
  const row = {
    user_id: me.id,
    business,
    city: text(input.city, 80),
    instagram: text(input.instagram, 120),
    kind: kinds.includes(String(input.kind)) ? String(input.kind) : "other",
    note: text(input.note, 1000),
  };
  const { error } = await c.from(REQUESTS).insert(row);
  if (error) {
    console.error("[account] pro request", error.message);
    return { ok: false, error: MSG.failed[lang] };
  }
  // keep the business details on the account too, for orders
  if (!me.business || !me.city) await c.from(USERS).update({ business: me.business || business, city: me.city || row.city }).eq("id", me.id);
  after(async () => {
    const s = await getSettings();
    if (s.notify.onRequest) await notifyTeam(`درخواست تازه‌ی عضویت\n${me.name} — ${me.phone}\n${business}${row.city ? ` (${row.city})` : ""}${row.instagram ? `\nاینستاگرام: ${row.instagram}` : ""}${row.note ? `\n${row.note}` : ""}`, s.notify);
  });
  return { ok: true, message: MSG.requested[lang] };
}

export async function readAllMessages(): Promise<Result> {
  const me = await currentUser();
  if (!me) return { ok: false, error: MSG.signedOut.fa };
  await markAllRead(me.id);
  return { ok: true };
}

/** Re-checks Pro for this browser (e.g. after the admin revoked it) and fixes the readable hint. */
export async function refreshPro(): Promise<{ pro: boolean }> {
  const me = await currentUser();
  const pro = me ? (await proStatus(me.id)).active : false;
  await setProHint(pro);
  return { pro };
}
