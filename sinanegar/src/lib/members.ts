import "server-only";
import { cache } from "react";
import { cookies } from "next/headers";
import { redirect } from "next/navigation";
import { randomBytes, scrypt, timingSafeEqual } from "node:crypto";
import { db, hasDb, iso, type Row } from "@/lib/db";
import { assertAdmin } from "@/lib/admin-auth";
import { randomCode, safeEqual, sign } from "@/lib/crypto";
import { env } from "@/lib/env";
import { href, latinDigits, phone as normalPhone, type Lang } from "@/lib/i18n";
import { isUuid } from "@/lib/media";
import type { Member, Result } from "@/lib/types";

/**
 * Membership. A reader signs up with a name, a mobile number and a password (an e-mail is optional), and from
 * then on has «کتابخانۀ من»: the digital works the manager has opened for them. There is no SMS or e-mail
 * service behind it, so a number is not verified and a lost password is replaced by the manager in the panel.
 * Passwords are kept only as salted scrypt hashes. The session is a signed cookie carrying the member's id and
 * «epoch»; raising the epoch (new password, blocking) ends every open session at once.
 */
const COOKIE = "sn_member";
/** not a secret and not trusted: lets the static pages' header say «کتابخانۀ من» instead of «ورود» */
const HINT = "sn_in";
const LIFE = 60 * 24 * 3600;

export function membersEnabled(): boolean {
  return hasDb() && !!env.appSecret;
}

// ───────── passwords ─────────

const COST = { n: 1 << 15, r: 8, p: 3 };

function derive(password: string, salt: Buffer, n: number, r: number, p: number): Promise<Buffer> {
  return new Promise((ok, fail) =>
    scrypt(password.normalize("NFKC"), salt, 32, { N: n, r, p, maxmem: 256 * n * r }, (e, key) => (e ? fail(e) : ok(key))),
  );
}

export async function hashPassword(password: string): Promise<string> {
  const salt = randomBytes(16);
  const key = await derive(password, salt, COST.n, COST.r, COST.p);
  return `s1$${COST.n}$${COST.r}$${COST.p}$${salt.toString("base64url")}$${key.toString("base64url")}`;
}

export async function verifyPassword(password: string, stored: string): Promise<boolean> {
  const [v, n, r, p, salt, key] = stored.split("$");
  const N = Number(n);
  const R = Number(r);
  const P = Number(p);
  if (v !== "s1" || !salt || !key || !(N >= 1024 && N <= 1 << 20 && (N & (N - 1)) === 0) || !(R >= 1 && R <= 32) || !(P >= 1 && P <= 16)) return false;
  try {
    const want = Buffer.from(key, "base64url");
    const got = await derive(password, Buffer.from(salt, "base64url"), N, R, P);
    return got.length === want.length && timingSafeEqual(got, want);
  } catch {
    return false;
  }
}

/** spent when the account does not exist, so the answer takes as long as a wrong password */
const DUMMY = "s1$32768$8$3$c2luYW5lZ2FyLWR1bW15LXNhbHQ$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

// ───────── the session ─────────

export function memberToken(id: string, epoch: number, now = Date.now()): string {
  const body = `${id}.${epoch}.${Math.floor(now / 1000) + LIFE}`;
  return `${body}.${sign(body, "member-session")}`;
}

export function readMemberToken(token: string, now = Date.now()): { id: string; epoch: number } | null {
  const parts = token.split(".");
  if (parts.length !== 4) return null;
  const [id, epoch, exp, mac] = parts;
  if (!isUuid(id) || !/^\d{1,9}$/.test(epoch) || !/^\d{9,12}$/.test(exp) || Number(exp) * 1000 < now) return null;
  try {
    if (!safeEqual(mac, sign(`${id}.${epoch}.${exp}`, "member-session"))) return null;
  } catch {
    return null;
  }
  return { id, epoch: Number(epoch) };
}

async function openMemberSession(id: string, epoch: number) {
  const jar = await cookies();
  const secure = process.env.NODE_ENV === "production";
  jar.set(COOKIE, memberToken(id, epoch), { httpOnly: true, secure, sameSite: "lax", path: "/", maxAge: LIFE });
  jar.set(HINT, "1", { httpOnly: false, secure, sameSite: "lax", path: "/", maxAge: LIFE });
}

/**
 * Signing out raises the epoch, so a copy of the cookie (taken on a shared computer, say) stops working as well;
 * the member's other devices are signed out with it.
 */
export async function closeMemberSession() {
  const jar = await cookies();
  const raw = jar.get(COOKIE)?.value;
  jar.delete(COOKIE);
  jar.delete(HINT);
  const t = raw && membersEnabled() ? readMemberToken(raw) : null;
  if (!t) return;
  try {
    const d = await db();
    await d.query("update sinanegar_members set epoch = epoch + 1 where id = $1 and epoch = $2", [t.id, t.epoch]);
  } catch {
    // the cookie is gone from this browser all the same
  }
}

type MemberRow = Row & { id: string; name: string; phone: string; email: string; pass: string; status: string; epoch: number };

const toMember = (r: Row): Member => ({ id: String(r.id), name: String(r.name), phone: String(r.phone), email: String(r.email || "") });

/**
 * The signed-in member of this request, or null. Never throws: a broken cookie or database reads as «not signed in».
 *
 * The cookies are read before anything else, on purpose: reading them is what tells Next.js that the page
 * belongs to one visitor. Were `membersEnabled()` asked first, a site built before its variables were set
 * would bake «not signed in» into the member pages and send every member to the sign-in page for ever.
 */
export const currentMember = cache(async (): Promise<Member | null> => {
  const jar = await cookies();
  if (!membersEnabled()) return null;
  try {
    const raw = jar.get(COOKIE)?.value;
    const t = raw ? readMemberToken(raw) : null;
    if (!t) return null;
    const d = await db();
    const rows = await d.query<MemberRow & { stale: boolean }>(
      "select id, name, phone, email, status, epoch, (seen_at is null or seen_at < now() - interval '1 day') as stale from sinanegar_members where id = $1",
      [t.id],
    );
    const m = rows[0];
    if (!m || m.status !== "active" || Number(m.epoch) !== t.epoch) return null;
    if (m.stale) await d.query("update sinanegar_members set seen_at = now() where id = $1", [m.id]).catch(() => undefined);
    return toMember(m);
  } catch {
    return null;
  }
});

/** every member page starts with this: a visitor is sent to the sign-in page and back again afterwards */
export async function requireMember(lang: Lang, next: string): Promise<Member> {
  const m = await currentMember();
  if (!m) redirect(`${href(lang, "/account/login")}?next=${encodeURIComponent(next)}`);
  return m;
}

/** only a path of this site may follow a sign-in (never another host) */
export function safeNext(next: unknown, fallback: string): string {
  const s = typeof next === "string" ? next : "";
  return /^\/(?!\/)[^\s\\]*$/.test(s) && !s.startsWith("/admin") && !s.startsWith("/api") ? s : fallback;
}

// ───────── joining and signing in ─────────

const EMAIL = /^[^\s@]{1,64}@[^\s@]{1,190}\.[^\s@]{2,24}$/;
const clean = (v: unknown, max: number) => (typeof v === "string" ? v.replace(/[\u0000-\u001f\u007f]/g, " ").replace(/\s+/g, " ").trim().slice(0, max) : "");

export type JoinInput = { name: string; phone: string; email: string; password: string; lang: Lang };

/** what signing in looks the account up by: the normalised number, or the e-mail in lower case (the limiter's subject too) */
export function loginKey(login: string): { email: string } | { phone: string } {
  const raw = clean(login, 254);
  return raw.includes("@") ? { email: raw.toLowerCase() } : { phone: normalPhone(raw) };
}

const T = {
  name: { fa: "نام خود را بنویسید.", en: "Please write your name." },
  phone: { fa: "شمارۀ همراه درست نیست.", en: "The mobile number is not valid." },
  email: { fa: "ایمیل درست نیست.", en: "The email is not valid." },
  password: { fa: "گذرواژه باید دست‌کم هشت نویسه باشد.", en: "The password needs at least eight characters." },
  phoneTaken: { fa: "با این شماره پیش‌تر عضو شده‌اید؛ وارد شوید.", en: "This number is already registered; please sign in." },
  emailTaken: { fa: "این ایمیل پیش‌تر به نام عضو دیگری ثبت شده است.", en: "This email already belongs to another member." },
  wrong: { fa: "شماره (یا ایمیل) یا گذرواژه درست نیست.", en: "The number, email or password is not correct." },
  blocked: { fa: "این حساب بسته شده است؛ با ما تماس بگیرید.", en: "This account is closed; please contact us." },
  current: { fa: "گذرواژۀ کنونی درست نیست.", en: "The current password is not correct." },
  off: { fa: "عضویت هنوز راه‌اندازی نشده است.", en: "Membership is not set up yet." },
  failed: { fa: "انجام نشد. کمی بعد دوباره بیازمایید.", en: "It could not be done. Please try again shortly." },
  saved: { fa: "ذخیره شد.", en: "Saved." },
  passwordSaved: { fa: "گذرواژۀ تازه ذخیره شد.", en: "The new password is saved." },
};
const say = (k: keyof typeof T, lang: Lang) => T[k][lang];
const isTaken = (e: unknown, what: string) => e instanceof Error && /duplicate key|unique/i.test(e.message) && e.message.includes(what);

/** the joining form's own mistakes (asked before the limiter counts a try, so a typo costs none) */
export function joinProblem(input: JoinInput): Extract<Result, { ok: false }> | null {
  const lang = input.lang;
  const password = typeof input.password === "string" ? input.password : "";
  if (clean(input.name, 80).length < 2) return { ok: false, error: say("name", lang), field: "name" };
  if (!normalPhone(clean(input.phone, 30))) return { ok: false, error: say("phone", lang), field: "phone" };
  const email = clean(input.email, 254).toLowerCase();
  if (email && !EMAIL.test(email)) return { ok: false, error: say("email", lang), field: "email" };
  if (password.length < 8 || password.length > 200) return { ok: false, error: say("password", lang), field: "password" };
  return null;
}

export async function joinMember(input: JoinInput): Promise<Result<{ member: Member }>> {
  const lang = input.lang;
  if (!membersEnabled()) return { ok: false, error: say("off", lang) };
  const problem = joinProblem(input);
  if (problem) return problem;
  const name = clean(input.name, 80);
  const phone = normalPhone(clean(input.phone, 30));
  const email = clean(input.email, 254).toLowerCase();
  const password = input.password;
  try {
    const d = await db();
    if ((await d.query("select 1 from sinanegar_members where phone = $1", [phone])).length) return { ok: false, error: say("phoneTaken", lang), field: "phone" };
    if (email && (await d.query("select 1 from sinanegar_members where lower(email) = $1", [email])).length) return { ok: false, error: say("emailTaken", lang), field: "email" };
    const pass = await hashPassword(password);
    const rows = await d.query<MemberRow>(
      "insert into sinanegar_members (name, phone, email, pass, lang, seen_at) values ($1, $2, $3, $4, $5, now()) returning id, name, phone, email, epoch",
      [name, phone, email, pass, lang],
    );
    await openMemberSession(String(rows[0].id), Number(rows[0].epoch));
    return { ok: true, member: toMember(rows[0]) };
  } catch (e) {
    if (isTaken(e, "phone")) return { ok: false, error: say("phoneTaken", lang), field: "phone" };
    if (isTaken(e, "email")) return { ok: false, error: say("emailTaken", lang), field: "email" };
    console.error("[sinanegar] join:", e instanceof Error ? e.message : e);
    return { ok: false, error: say("failed", lang) };
  }
}

/** `login` is the mobile number or the e-mail of the account */
export async function signInMember(login: string, password: string, lang: Lang): Promise<Result<{ member: Member }>> {
  if (!membersEnabled()) return { ok: false, error: say("off", lang) };
  const key = loginKey(login);
  const pw = typeof password === "string" ? password.slice(0, 200) : "";
  try {
    const d = await db();
    const rows =
      "email" in key
        ? await d.query<MemberRow>("select * from sinanegar_members where lower(email) = $1", [key.email])
        : key.phone
          ? await d.query<MemberRow>("select * from sinanegar_members where phone = $1", [key.phone])
          : [];
    const m = rows[0];
    const good = await verifyPassword(pw, m ? String(m.pass) : DUMMY);
    if (!m || !good) return { ok: false, error: say("wrong", lang) };
    if (m.status !== "active") return { ok: false, error: say("blocked", lang) };
    await d.query("update sinanegar_members set seen_at = now() where id = $1", [m.id]);
    await openMemberSession(String(m.id), Number(m.epoch));
    return { ok: true, member: toMember(m) };
  } catch (e) {
    console.error("[sinanegar] sign-in:", e instanceof Error ? e.message : e);
    return { ok: false, error: say("failed", lang) };
  }
}

export async function updateMemberProfile(id: string, input: { name: string; email: string }, lang: Lang): Promise<Result> {
  const name = clean(input.name, 80);
  const email = clean(input.email, 254).toLowerCase();
  if (name.length < 2) return { ok: false, error: say("name", lang), field: "name" };
  if (email && !EMAIL.test(email)) return { ok: false, error: say("email", lang), field: "email" };
  try {
    const d = await db();
    await d.query("update sinanegar_members set name = $1, email = $2 where id = $3", [name, email, id]);
    return { ok: true, message: say("saved", lang) };
  } catch (e) {
    if (isTaken(e, "email")) return { ok: false, error: say("emailTaken", lang), field: "email" };
    return { ok: false, error: say("failed", lang) };
  }
}

/** a new password ends every other open session of the member and keeps this one */
export async function changeMemberPassword(id: string, current: string, next: string, lang: Lang): Promise<Result> {
  if (typeof next !== "string" || next.length < 8 || next.length > 200) return { ok: false, error: say("password", lang), field: "next" };
  try {
    const d = await db();
    const rows = await d.query<MemberRow>("select * from sinanegar_members where id = $1", [id]);
    if (!rows[0] || !(await verifyPassword(typeof current === "string" ? current : "", String(rows[0].pass)))) return { ok: false, error: say("current", lang), field: "current" };
    const pass = await hashPassword(next);
    const up = await d.query<{ epoch: number }>("update sinanegar_members set pass = $1, epoch = epoch + 1 where id = $2 returning epoch", [pass, id]);
    await openMemberSession(id, Number(up[0].epoch));
    return { ok: true, message: say("passwordSaved", lang) };
  } catch {
    return { ok: false, error: say("failed", lang) };
  }
}

// ───────── the panel ─────────

export type AdminMember = Member & { status: "active" | "blocked"; note: string; lang: Lang; createdAt: string; seenAt: string; works: number; orders: number };

function toAdmin(r: Row): AdminMember {
  return {
    ...toMember(r),
    status: r.status === "blocked" ? "blocked" : "active",
    note: String(r.note || ""),
    lang: r.lang === "en" ? "en" : "fa",
    createdAt: iso(r.created_at),
    seenAt: r.seen_at ? iso(r.seen_at) : "",
    works: Number(r.works || 0),
    orders: Number(r.orders || 0),
  };
}

const COUNTS = `(select count(*) from sinanegar_access a where a.member_id = m.id) as works,
  (select count(*) from sinanegar_orders o where o.member_id = m.id) as orders`;

/** the newest members, or those whose name, number or e-mail contains `q` */
export async function adminMembers(q = ""): Promise<AdminMember[]> {
  await assertAdmin();
  const d = await db();
  // Persian digits as a Persian keyboard types them: the numbers are stored in Latin ones
  const text = latinDigits(clean(q, 80));
  if (!text) return (await d.query(`select m.*, ${COUNTS} from sinanegar_members m order by m.created_at desc limit 300`)).map(toAdmin);
  const like = `%${text.replace(/[\\%_]/g, (c) => `\\${c}`)}%`;
  const phone = normalPhone(text) || text.replace(/[\s\-().]/g, "");
  return (
    await d.query(
      `select m.*, ${COUNTS} from sinanegar_members m
       where m.name ilike $1 or m.email ilike $1 or m.phone like $2 order by m.created_at desc limit 300`,
      [like, `%${phone.replace(/[\\%_]/g, (c) => `\\${c}`)}%`],
    )
  ).map(toAdmin);
}

export async function adminMember(id: string): Promise<AdminMember | null> {
  await assertAdmin();
  if (!isUuid(id)) return null;
  const d = await db();
  const rows = await d.query(`select m.*, ${COUNTS} from sinanegar_members m where m.id = $1`, [id]);
  return rows[0] ? toAdmin(rows[0]) : null;
}

export async function adminMemberCount(): Promise<number> {
  await assertAdmin();
  const d = await db();
  return Number((await d.query<{ n: number }>("select count(*) as n from sinanegar_members"))[0]?.n || 0);
}

const tempPassword = () => randomCode(10, "abcdefghjkmnpqrstuvwxyz23456789");

/** the manager makes an account for someone who ordered by phone; the temporary password is shown once */
export async function adminCreateMember(input: { name: string; phone: string; email: string }): Promise<Result<{ id: string; password: string }>> {
  await assertAdmin();
  const name = clean(input.name, 80);
  const phone = normalPhone(clean(input.phone, 30));
  const email = clean(input.email, 254).toLowerCase();
  if (name.length < 2) return { ok: false, error: "نام عضو را بنویسید.", field: "name" };
  if (!phone) return { ok: false, error: "شمارۀ همراه درست نیست.", field: "phone" };
  if (email && !EMAIL.test(email)) return { ok: false, error: "ایمیل درست نیست.", field: "email" };
  const password = tempPassword();
  try {
    const d = await db();
    const rows = await d.query<{ id: string }>("insert into sinanegar_members (name, phone, email, pass) values ($1, $2, $3, $4) returning id", [name, phone, email, await hashPassword(password)]);
    return { ok: true, id: String(rows[0].id), password, message: "عضو ساخته شد." };
  } catch (e) {
    if (isTaken(e, "phone")) return { ok: false, error: "عضوی با این شماره هست.", field: "phone" };
    if (isTaken(e, "email")) return { ok: false, error: "عضوی با این ایمیل هست.", field: "email" };
    throw e;
  }
}

/** blocking ends the member's sessions at once; their opened works are kept for the day the account is opened again */
export async function adminUpdateMember(id: string, input: { name: string; phone: string; email: string; note: string; status: string }): Promise<Result> {
  await assertAdmin();
  if (!isUuid(id)) return { ok: false, error: "درخواست نادرست است." };
  const name = clean(input.name, 80);
  const phone = normalPhone(clean(input.phone, 30));
  const email = clean(input.email, 254).toLowerCase();
  const status = input.status === "blocked" ? "blocked" : "active";
  if (name.length < 2) return { ok: false, error: "نام عضو را بنویسید.", field: "name" };
  if (!phone) return { ok: false, error: "شمارۀ همراه درست نیست.", field: "phone" };
  if (email && !EMAIL.test(email)) return { ok: false, error: "ایمیل درست نیست.", field: "email" };
  try {
    const d = await db();
    const rows = await d.query(
      `update sinanegar_members set name = $1, phone = $2, email = $3, note = $4,
         epoch = epoch + case when status <> $5 and $5 = 'blocked' then 1 else 0 end, status = $5
       where id = $6 returning id`,
      [name, phone, email, typeof input.note === "string" ? input.note.slice(0, 2000) : "", status, id],
    );
    if (!rows[0]) return { ok: false, error: "این عضو دیگر وجود ندارد." };
    return { ok: true, message: "ذخیره شد." };
  } catch (e) {
    if (isTaken(e, "phone")) return { ok: false, error: "عضو دیگری با این شماره هست.", field: "phone" };
    if (isTaken(e, "email")) return { ok: false, error: "عضو دیگری با این ایمیل هست.", field: "email" };
    throw e;
  }
}

/** for a member who lost the password: a temporary one, shown to the manager once; every open session ends */
export async function adminResetPassword(id: string): Promise<Result<{ password: string }>> {
  await assertAdmin();
  if (!isUuid(id)) return { ok: false, error: "درخواست نادرست است." };
  const password = tempPassword();
  const d = await db();
  const rows = await d.query("update sinanegar_members set pass = $1, epoch = epoch + 1 where id = $2 returning id", [await hashPassword(password), id]);
  if (!rows[0]) return { ok: false, error: "این عضو دیگر وجود ندارد." };
  return { ok: true, password, message: "گذرواژۀ موقت ساخته شد." };
}

/** the account and what was opened for it go; the member's orders stay, without a name on them */
export async function adminDeleteMember(id: string): Promise<Result> {
  await assertAdmin();
  if (!isUuid(id)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  await d.query("delete from sinanegar_members where id = $1", [id]);
  return { ok: true, message: "عضو پاک شد." };
}
