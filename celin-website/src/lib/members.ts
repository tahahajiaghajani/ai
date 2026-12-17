import "server-only";
import { after } from "next/server";
import { adminActor, adminConfigured, assertAdmin, promotionBlock } from "@/lib/admin-auth";
import { EMAIL_RE, hashPassword, PASSWORD_MAX, PASSWORD_MIN, PROFILE_COLUMNS, USERS, type Account } from "@/lib/auth";
import { allRows, db, isMissingColumn, isMissingTable, requireDb, UserError } from "@/lib/db";
import { mailHtml, sendEmail } from "@/lib/email";
import { env } from "@/lib/env";
import { formatPrice, normalizePhone, num } from "@/lib/format";
import { codeMark, postMessage, untilMark } from "@/lib/messages";
import { CODE_COLUMNS, CODES, carriedUse, CodeSupersededError, codeState, issueCode, proSince, REQUESTS, retireCodes, revealCode, storedAfter, wasUsed, type CodeRow, type CodeState, type CodeUse } from "@/lib/pro";
import { notifyTeam } from "@/lib/notify";
import { ACCEPTED_STATUSES } from "@/lib/order-meta";
import { getSettings, getSettingsFresh } from "@/lib/settings";
import { sendSms } from "@/lib/sms";

/** Admin side of accounts, membership and Pro. Every exported function checks the admin session first. */

export interface MemberRow extends Account {
  created_at: string;
  last_sign_in_at: string | null;
  created_by_admin: boolean;
  admin_note: string;
  has_password: boolean;
  /** "" when Users → «مدیر کردن» may make this account admin, otherwise why not (promotionBlock) */
  promote_block: string;
  /**
   * the account's newest code (`hint`: its last digits, shown with codeMask); `code_id` is null when there is nothing
   * to show, extend or revoke: none, revoked, or retired a year after its expiry (it still reads as expired);
   * `carried`: its use came with the code it replaced (a Pro upgrade, carriedUse) — it was not entered itself
   */
  pro: { state: CodeState | "none"; expires_at: string | null; code_id: string | null; hint: string; carried: boolean };
  /** which prices: members' (an active code) or Pro (pro_at) — src/lib/pricing.ts */
  level: "member" | "pro" | null;
  pro_at: string | null;
  /** "auto" (reached the threshold) or "admin" */
  pro_by: string;
  orders: number;
  spent: number;
  /** accepted orders within the Pro window (settings.pro.proDays) */
  recent: number;
  pending_request: boolean;
}

export interface RequestRow {
  id: string;
  user_id: string;
  business: string;
  city: string;
  instagram: string;
  kind: string;
  note: string;
  status: "pending" | "approved" | "rejected";
  reply: string;
  created_at: string;
  decided_at: string | null;
  user: Pick<Account, "name" | "phone" | "email" | "business" | "city"> | null;
}

export interface CodeListRow extends Omit<CodeRow, "code_enc"> {
  state: CodeState;
  user: Pick<Account, "name" | "phone"> | null;
}

const text = (v: unknown, max: number) => (typeof v === "string" ? v.replace(/\u0000/g, "").trim().slice(0, max) : "");

export async function listMembers(): Promise<MemberRow[] | null> {
  await assertAdmin();
  const c = db();
  if (!c) return null;
  let users: (Account & { created_at: string; last_sign_in_at: string | null; created_by_admin: boolean; admin_note: string; password_hash: string | null; password_from_code?: boolean; pro_at?: string | null; pro_by?: string; pro_off_at?: string | null })[];
  const read = (extra: string) => allRows<(typeof users)[number]>((a, b) => c.from(USERS).select(`${PROFILE_COLUMNS}, created_at, last_sign_in_at, created_by_admin, admin_note, password_hash${extra}`).order("created_at", { ascending: false }).range(a, b));
  try {
    // each step back is a database from before a later SQL file (round five: pro_at; hardening: password_from_code)
    const tryRead = async (extra: string) => {
      try {
        return await read(extra);
      } catch (e) {
        if (isMissingColumn(e as { code?: string })) return null;
        throw e;
      }
    };
    users = (await tryRead(", password_from_code, pro_at, pro_by, pro_off_at")) ?? (await tryRead(", password_from_code")) ?? (await read(""));
  } catch (e) {
    if (isMissingTable(e as { code?: string })) return null;
    throw e;
  }
  const settings = await getSettings();
  const windowStart = Date.now() - settings.pro.proDays * 86400_000;
  // every code row (light columns): an account's newest one tells its state — a code that expired more than a year ago
  // is retired (pro.ts retireExpired) and still reads as expired, so the open rows alone would not do
  type ListCode = Pick<CodeRow, "id" | "user_id" | "hint" | "expires_at" | "redeemed_at" | "last_used_at" | "revoked_at" | "created_at">;
  const [codes, orders, requests] = await Promise.all([
    allRows<ListCode>((a, b) => c.from(CODES).select("id, user_id, hint, expires_at, redeemed_at, last_used_at, revoked_at, created_at").order("created_at", { ascending: false }).order("id").range(a, b)),
    allRows<{ user_id: string; total: number; subtotal: number; discount: number; status: string; created_at: string }>((a, b) => c.from("celin_orders").select("user_id, total, subtotal, discount, status, created_at").order("created_at").range(a, b)),
    allRows<{ user_id: string }>((a, b) => c.from(REQUESTS).select("user_id").eq("status", "pending").range(a, b)),
  ]);
  const codeOf = new Map<string, ListCode>();
  for (const k of codes) if (!codeOf.has(k.user_id)) codeOf.set(k.user_id, k);
  // the count towards Pro starts again when the admin takes Pro away (goodsBought)
  const offAt = new Map(users.map((u) => [u.id, u.pro_off_at ? Date.parse(u.pro_off_at) : 0]));
  const stats = new Map<string, { n: number; spent: number; recent: number }>();
  for (const o of orders) {
    const s = stats.get(o.user_id) ?? { n: 0, spent: 0, recent: 0 };
    s.n++;
    if (o.status !== "cancelled") s.spent += Number(o.total);
    const from = Math.max(windowStart, offAt.get(o.user_id) ?? 0);
    if (ACCEPTED_STATUSES.includes(o.status as never) && Date.parse(o.created_at) >= from) s.recent += Math.max(0, Number(o.subtotal) - Number(o.discount));
    stats.set(o.user_id, s);
  }
  const pending = new Set(requests.map((r) => r.user_id));
  return users.map(({ password_hash, password_from_code, pro_at, pro_by, pro_off_at: _off, ...u }) => {
    const newest = codeOf.get(u.id);
    const k = newest && codeState(newest) !== "revoked" ? newest : undefined;
    const memberActive = k ? codeState(k) === "active" : false;
    return {
      ...u,
      level: pro_at ? "pro" : memberActive ? "member" : null,
      pro_at: pro_at ?? null,
      pro_by: pro_by ?? "",
      has_password: Boolean(password_hash),
      promote_block: u.role === "admin" ? "" : promotionBlock({ ...u, password_hash, password_from_code }),
      pro: k ? { state: codeState(k), expires_at: k.expires_at, code_id: k.revoked_at ? null : k.id, hint: k.hint, carried: carriedUse(k) } : { state: "none", expires_at: null, code_id: null, hint: "", carried: false },
      orders: stats.get(u.id)?.n ?? 0,
      spent: stats.get(u.id)?.spent ?? 0,
      recent: stats.get(u.id)?.recent ?? 0,
      pending_request: pending.has(u.id),
    };
  });
}

/** How a new code reached the member (for the admin's note). */
export interface Delivered {
  /** the code is readable in the member's inbox on the site */
  inbox: boolean;
  sms: boolean;
  /** why the SMS was not sent ("" when it was, or SMS is off) */
  smsError: string;
  email: boolean;
}

/**
 * Sends a freshly issued code to the member: inbox (the code is shown there if the setting allows — stored
 * only as a placeholder naming this code, see messages.ts), SMS, e-mail. Module-private: callers check the
 * admin session.
 */
async function deliverCode(user: Pick<Account, "id" | "name" | "phone" | "email">, issued: { code: string; id: string; expiresAt: string | null }, reason: "request" | "admin" | "pro-new"): Promise<Delivered> {
  await assertAdmin();
  const { code } = issued;
  const mark = codeMark(issued.id);
  const s = await getSettings();
  const site = env.siteUrl.replace(/^https?:\/\//, "");
  // inside Persian text the digit groups of an older code ("1234 5678 9012") would be laid out right-to-left; a leading
  // LRM keeps their order (harmless before a 4-digit code)
  const faCode = `\u200e${code}`;
  if (reason === "pro-new") return deliverNewProCode(user, issued, s, faCode, mark, site);
  // «اعتبار تا …» is drawn from the code row when the message is read (renewals, revokes and new expiries change it)
  const until = untilMark(issued.id);
  await postMessage(user.id, {
    kind: "pro",
    title_fa: "کد عضویت شما صادر شد",
    title_en: "Your membership code has been issued",
    body_fa: s.pro.codeInInbox
      ? `کد اختصاصی شما: ${mark}\nاین کد را در بخش «عضویت و Pro» یا هنگام ورود وارد کنید تا قیمت محصولات نمایش داده شود و بتوانید سفارش ثبت کنید.${until}`
      : "کد اختصاصی شما از طریق پیامک یا تماس فروشگاه برایتان ارسال می‌شود. پس از دریافت، آن را در بخش «عضویت و Pro» وارد کنید.",
    body_en: s.pro.codeInInbox
      ? `Your personal code: ${mark}\nEnter it under “Membership & Pro” or when signing in to see prices and to place orders.${until}`
      : "Your personal code will reach you by text message or a call from the store. Enter it under “Membership & Pro” once you have it.",
    link: "/account/pro",
  });
  let sms = false;
  let smsError = "";
  if (s.sms.onCode && s.sms.provider !== "none") {
    const r = await sendSms(user.phone, { kind: "code", code, text: `سلین | کد عضویت شما: ${faCode}\nورود: ${site}/pro` }, s.sms);
    sms = r.ok;
    smsError = r.ok ? "" : String((r as { error?: string }).error ?? "failed");
  }
  let email = false;
  if (user.email) {
    const lead = reason === "request" ? "درخواست عضویت شما تأیید شد." : "عضویت شما در سلین فعال شد.";
    const html = mailHtml(
      "fa",
      [`${user.name ? `${user.name} عزیز، ` : ""}${lead}`, `کد اختصاصی شما: ${faCode}`, "این کد را در سایت، بخش «عضویت و Pro» یا هنگام ورود وارد کنید تا قیمت‌ها را ببینید و سفارش ثبت کنید."],
      { href: `${env.siteUrl}/pro`, label: "ورود کد در سایت" },
    );
    email = (await sendEmail(user.email, "کد عضویت سلین", html)).ok;
  }
  return { inbox: s.pro.codeInInbox, sms, smsError, email };
}

/**
 * The message, SMS and e-mail of an account that became Pro: it pays the admin's prices from now on. With its new Pro
 * code — or the membership code another issue gave it at that very moment, kept as its Pro code (`kept`, makePro:
 * «همان کدی است که همین الان برایتان فرستاده شد»), or, when no Pro code could be had, with the account's newest open
 * code («کد شما»: a membership code signs a Pro account in at its prices too), or without a code when none is open.
 * Module-private: callers check the admin session.
 */
async function deliverProCode(user: Pick<Account, "id" | "name" | "phone" | "email">, issued: ProCode | null): Promise<Delivered> {
  await assertAdmin();
  const s = await getSettings();
  const site = env.siteUrl.replace(/^https?:\/\//, "");
  const lead = {
    fa: "از این پس موجودی آثار و همه‌ی قیمت‌ها را با قیمت عمده می‌بینید و سفارش‌هایتان با همین قیمت ثبت می‌شود.",
    en: "From now on you see the stock and every price at the wholesale price, and your orders are placed at it.",
  };
  const pro = issued?.kind === "pro";
  const label = pro ? { fa: "کد Pro شما", en: "Your Pro code" } : { fa: "کد شما", en: "Your code" };
  const use = !pro
    ? { fa: "برای ورود به حساب با کد، همین کد را به کار ببرید.", en: "Sign in with this code." }
    : issued.kept
      ? { fa: "این همان کدی است که همین الان برایتان فرستاده شد و از این پس کد Pro شماست؛ برای ورود به حساب با کد، همین را به کار ببرید.", en: "It is the code just sent to you, and it is now your Pro code; sign in with it." }
      : { fa: "برای ورود به حساب با کد، همین کد را به کار ببرید؛ کد عضویت قبلی دیگر کار نمی‌کند.", en: "From now on, sign in with this code; your previous membership code no longer works." };
  // see deliverCode: an LRM keeps an older code's digit groups in order inside Persian text
  const faCode = issued ? `\u200e${issued.code}` : "";
  const mark = issued ? codeMark(issued.id) : "";
  await postMessage(user.id, {
    kind: "pro",
    title_fa: "حساب شما Pro شد",
    title_en: "Your account is now Pro",
    body_fa: !issued
      ? lead.fa
      : s.pro.codeInInbox
        ? `${lead.fa}\n${label.fa}: ${mark}\n${use.fa}`
        : `${lead.fa} ${label.fa} از طریق پیامک یا تماس فروشگاه برایتان ارسال می‌شود.`,
    body_en: !issued
      ? lead.en
      : s.pro.codeInInbox
        ? `${lead.en}\n${label.en}: ${mark}\n${use.en}`
        : `${lead.en} ${label.en} will reach you by text message or a call from the store.`,
    link: "/account/pro",
  });
  let sms = false;
  let smsError = "";
  // the text message carries a code (its template, if any, is the code's): none without one
  if (issued && s.sms.onCode && s.sms.provider !== "none") {
    const r = await sendSms(user.phone, { kind: "code", code: issued.code, text: `سلین | حساب شما Pro شد. ${label.fa}: ${faCode}\n${site}/account/pro` }, s.sms);
    sms = r.ok;
    smsError = r.ok ? "" : String((r as { error?: string }).error ?? "failed");
  }
  let email = false;
  if (user.email) {
    const html = mailHtml(
      "fa",
      [`${user.name ? `${user.name} عزیز، ` : ""}حساب شما در سلین Pro شد.`, lead.fa, ...(issued ? [`${label.fa}: ${faCode}`, use.fa] : [])],
      { href: `${env.siteUrl}/account/pro`, label: "حساب من" },
    );
    email = (await sendEmail(user.email, "حساب Pro سلین", html)).ok;
  }
  return { inbox: s.pro.codeInInbox, sms, smsError, email };
}

/** A new Pro code for an account that is Pro already (the admin's «کد تازه»): the code changes, the prices do not. */
async function deliverNewProCode(
  user: Pick<Account, "id" | "name" | "phone" | "email">,
  issued: { code: string; id: string },
  s: Awaited<ReturnType<typeof getSettings>>,
  faCode: string,
  mark: string,
  site: string,
): Promise<Delivered> {
  await postMessage(user.id, {
    kind: "pro",
    title_fa: "کد Pro تازه‌ی شما",
    title_en: "Your new Pro code",
    body_fa: s.pro.codeInInbox ? `کد Pro تازه‌ی شما: ${mark}\nاز این پس برای ورود با کد، همین کد را به کار ببرید؛ کد قبلی دیگر کار نمی‌کند.` : "کد Pro تازه‌ی شما از طریق پیامک یا تماس فروشگاه برایتان ارسال می‌شود.",
    body_en: s.pro.codeInInbox ? `Your new Pro code: ${mark}\nFrom now on, sign in with this code; the previous one no longer works.` : "Your new Pro code will reach you by text message or a call from the store.",
    link: "/account/pro",
  });
  let sms = false;
  let smsError = "";
  if (s.sms.onCode && s.sms.provider !== "none") {
    const r = await sendSms(user.phone, { kind: "code", code: issued.code, text: `سلین | کد Pro تازه‌ی شما: ${faCode}\n${site}/account/pro` }, s.sms);
    sms = r.ok;
    smsError = r.ok ? "" : String((r as { error?: string }).error ?? "failed");
  }
  let email = false;
  if (user.email) {
    const html = mailHtml("fa", [`${user.name ? `${user.name} عزیز، ` : ""}کد Pro تازه‌ی شما: ${faCode}`, "از این پس برای ورود با کد، همین کد را به کار ببرید؛ کد قبلی دیگر کار نمی‌کند."], { href: `${env.siteUrl}/account/pro`, label: "حساب من" });
    email = (await sendEmail(user.email, "کد Pro سلین", html)).ok;
  }
  return { inbox: s.pro.codeInInbox, sms, smsError, email };
}

/** What an account's Pro state rests on (null columns: round five's database file has not run yet). */
async function proRow(userId: string): Promise<{ pro_at: string | null; pro_by: string; pro_off_at: string | null; name: string; phone: string } | null> {
  const { data, error } = await requireDb().from(USERS).select("name, phone, pro_at, pro_by, pro_off_at").eq("id", userId).maybeSingle();
  if (error) {
    if (isMissingColumn(error)) throw new UserError(MIGRATION_NEEDED);
    throw new Error(error.message);
  }
  return (data as { pro_at: string | null; pro_by: string; pro_off_at: string | null; name: string; phone: string } | null) ?? null;
}

const MIGRATION_NEEDED = "فایل SQL تازه (20261111100000_celin_membership_pro) هنوز در Supabase اجرا نشده است؛ «اتصالات» را ببینید.";

/**
 * The goods (subtotal − the admin's discount; never shipping) of an account's accepted orders placed within the last
 * `days` days — and after `after` (when the admin last took Pro away), so the orders that earned a removed Pro do
 * not give it straight back.
 */
export async function acceptedTotal(userId: string, days: number, after?: string | null): Promise<number> {
  await assertAdmin();
  return goodsBought(userId, days, after);
}

export async function goodsBought(userId: string, days: number, after?: string | null): Promise<number> {
  const windowStart = Date.now() - days * 86400_000;
  const since = new Date(Math.max(windowStart, after ? Date.parse(after) : 0)).toISOString();
  const rows = await allRows<{ subtotal: number; discount: number }>((a, b) => requireDb().from("celin_orders").select("subtotal, discount").eq("user_id", userId).in("status", [...ACCEPTED_STATUSES]).gte("created_at", since).range(a, b));
  return rows.reduce((sum, r) => sum + Math.max(0, Number(r.subtotal ?? 0) - Number(r.discount ?? 0)), 0);
}

/** The code the Pro message carried (makePro): a Pro code, the account's membership code (no Pro code could be issued), or none. */
export type ProCodeSent = "pro" | "member" | "none";

/** The code the Pro message carries (makePro): `kept` — the membership code another issue had just shown, now the Pro code. */
type ProCode = { code: string; id: string; kind: "pro" | "member"; kept?: boolean };

/**
 * Makes an account Pro now (only if it is not already): it pays the admin's prices from then on and gets its own
 * Pro code, which replaces the membership code — nobody is signed out. When the replaced code had been used, the Pro
 * code carries that use (carryUse), so «کد تازه», «باطل کردن» or an approval later still end what that code opened.
 * Null when it was Pro already (another change got there first), else the code the Pro message carried (the admin's
 * answer says so). If the code cannot be issued, Pro is taken back so the account keeps exactly what it had — except
 * when another issue at the same moment replaced it (CodeSupersededError: an approval, «کد تازه», another admin): Pro
 * needs no code, so the account stays Pro; a used code this issue was to replace still ends what was opened with it,
 * as that other issue would have done had it revoked the code itself (issueReplacing); and the account still gets a
 * Pro code (proCodeAfterAll).
 */
async function makePro(userId: string, by: "auto" | "admin"): Promise<ProCodeSent | null> {
  await assertAdmin();
  const c = requireDb();
  const now = new Date().toISOString();
  const { data, error } = await c.from(USERS).update({ pro_at: now, pro_by: by, updated_at: now }).eq("id", userId).is("pro_at", null).select("id, name, phone, email");
  if (error) {
    if (isMissingColumn(error)) throw new UserError(MIGRATION_NEEDED);
    throw new Error(error.message);
  }
  const user = ((data ?? []) as Pick<Account, "id" | "name" | "phone" | "email">[])[0];
  if (!user) return null;
  let issued: ProCode | null;
  let fresh: Awaited<ReturnType<typeof issueCode>> | null = null;
  try {
    fresh = await issueReplacing(user.id, { kind: "pro", days: null });
  } catch (e) {
    if (!(e instanceof CodeSupersededError)) {
      await c.from(USERS).update({ pro_at: null, pro_by: "", updated_at: new Date().toISOString() }).eq("id", user.id);
      throw e;
    }
  }
  if (fresh) {
    await carryUse(user.id, fresh);
    issued = { code: fresh.code, id: fresh.id, kind: "pro" };
  } else issued = await proCodeAfterAll(user.id);
  try {
    await deliverProCode(user, issued);
  } catch (e) {
    // the account is Pro and its code exists (the admin can show or resend it); only the message failed
    console.error("[pro] deliver", e);
  }
  return issued?.kind ?? "none";
}

/**
 * A used code that makePro's Pro code replaced: nobody is signed out by a Pro upgrade, so the Pro code carries that use
 * — its last use, as last_used_at only: redeemed_at stays empty, so the Pro code still reads as issued (codeState), never
 * as a membership someone entered (a session that never had the Pro code gets no members' prices from it once Pro is
 * taken back); the panel says the member signed in earlier with the code before it (carriedUse). «کد تازه», «باطل
 * کردن» or an approval that later replaces or revokes it then ends what the used code opened, as they would have before.
 * Written only while the Pro code is still open and not entered: replaced or revoked meanwhile (whoever did it may not
 * have seen a use), or not written at all, what the used code opened ends now instead (endCodeAccess). Never throws
 * (logged).
 */
async function carryUse(userId: string, issued: { id: string; replacedUse: CodeUse | null }): Promise<void> {
  if (!issued.replacedUse) return;
  const { data, error } = await requireDb().from(CODES).update({ last_used_at: issued.replacedUse.last_used_at }).eq("id", issued.id).is("revoked_at", null).is("redeemed_at", null).select("id");
  if (!error && (data as unknown[] | null)?.length) return;
  if (error) console.error("[pro] the Pro code could not carry the replaced code's use", error.message);
  try {
    await endCodeAccess(userId);
  } catch (e) {
    console.error("[pro] end code access", e);
  }
}

/**
 * makePro's code when another issue at the same moment replaced its Pro code. The account's newest open code: a Pro
 * code (a «کد تازه» that already saw the account as Pro, and has just shown and sent it: `kept`) is the Pro code; a
 * membership code that has not expired — the
 * code an approval or «کد تازه» has just shown and sent — becomes the Pro code in place (kind 'pro', no expiry: Pro
 * never ends with a date), keeping its number, so the code that was shown keeps working; only when no code is open
 * (or the newest has expired) is a Pro code issued once more (and only while none is open: ifNoneOpen). If none can be
 * had, the newest open code, or none (the admin is told no Pro code was issued).
 */
async function proCodeAfterAll(userId: string): Promise<ProCode | null> {
  const c = requireDb();
  for (let attempt = 0; attempt < 4; attempt++) {
    const newest = await newestOpenCode(userId);
    // the Pro code a «کد تازه» that already saw the account as Pro has just shown and sent
    if (newest?.kind === "pro") return { ...newest, kept: true };
    if (newest && codeState(newest) !== "expired") {
      const { data, error } = await c.from(CODES).update({ kind: "pro", expires_at: null }).eq("id", newest.id).is("revoked_at", null).select("id");
      if (error) {
        console.error("[pro] a membership code could not become the Pro code", error.message);
        return newest;
      }
      if ((data as unknown[] | null)?.length) return { ...newest, kind: "pro", kept: true };
      // revoked a moment ago: look again
      continue;
    }
    try {
      const fresh = await issueReplacing(userId, { kind: "pro", days: null, ifNoneOpen: !newest });
      await carryUse(userId, fresh);
      return { code: fresh.code, id: fresh.id, kind: "pro" };
    } catch (e) {
      // another code was issued (or shown) for the account at that moment: look again
      if (e instanceof CodeSupersededError) continue;
      console.error("[pro] a Pro code issued once more", e);
      break;
    }
  }
  return newestOpenCode(userId);
}

/** The account's newest open code, read back (plain) for the member's message; null when none is open or it cannot be read. */
async function newestOpenCode(userId: string): Promise<(ProCode & Pick<CodeRow, "expires_at" | "redeemed_at" | "revoked_at">) | null> {
  const { data, error } = await requireDb().from(CODES).select("id, code_enc, kind, expires_at, redeemed_at, revoked_at").eq("user_id", userId).is("revoked_at", null).order("created_at", { ascending: false }).order("id", { ascending: false }).limit(1).maybeSingle();
  if (error) {
    console.error("[pro] newest code", error.message);
    return null;
  }
  const row = data as ({ id: string; code_enc: string; kind?: string } & Pick<CodeRow, "expires_at" | "redeemed_at" | "revoked_at">) | null;
  return row ? { code: revealCode(row), id: row.id, kind: row.kind === "pro" ? "pro" : "member", expires_at: row.expires_at, redeemed_at: row.redeemed_at, revoked_at: row.revoked_at } : null;
}

/**
 * Pro, automatically: once the goods of an account's accepted orders of the last `proDays` days reach
 * `proThreshold` Toman, it becomes Pro (makePro). Called after the admin accepts an order or raises its amount;
 * never throws (the order change itself has already happened): a failure comes back as `error` for the admin.
 */
export async function checkPro(userId: string): Promise<{ promoted: boolean; total: number; sent?: ProCodeSent; error?: string }> {
  await assertAdmin();
  try {
    const s = (await getSettings()).pro;
    if (s.proThreshold <= 0) return { promoted: false, total: 0 };
    const row = await proRow(userId);
    if (!row || row.pro_at) return { promoted: false, total: 0 };
    const total = await goodsBought(userId, s.proDays, row.pro_off_at);
    if (total < s.proThreshold) return { promoted: false, total };
    const sent = await makePro(userId, "auto");
    if (!sent) return { promoted: false, total };
    await notifyTeam(`حساب ${row.name || "بی‌نام"} — ${row.phone} با ${formatPrice(total, "fa")} خرید تأییدشده در ${num(s.proDays, "fa")} روز گذشته Pro شد.\n${env.siteUrl}/admin/users/${userId}`);
    return { promoted: true, total, sent };
  } catch (e) {
    console.error("[pro] check", e);
    return { promoted: false, total: 0, error: e instanceof UserError ? e.message : "بررسی Pro انجام نشد؛ جزئیات در لاگ سرور است." };
  }
}

/**
 * After an accepted order of an automatically Pro account is cancelled: whether its remaining purchases still reach
 * the threshold (false: the admin is told, and may take Pro back by hand — it is never taken back on its own).
 */
export async function proStillEarned(userId: string): Promise<boolean> {
  await assertAdmin();
  try {
    const row = await proRow(userId);
    if (!row?.pro_at || row.pro_by !== "auto") return true;
    const s = (await getSettings()).pro;
    return (await goodsBought(userId, s.proDays, row.pro_off_at)) >= s.proThreshold;
  } catch {
    return true;
  }
}

/**
 * Admin: makes an account Pro by hand, or takes Pro back (its code then works as a membership code). Taking it back
 * also restarts the count: only orders placed after that moment can make the account Pro again on their own. `left`
 * (taken back): the account's open code — "active" (entered: it sees members' prices), "issued" (not entered yet, a Pro
 * code that only carries the use of the code before it too: no prices until it is), "none"; null when unread.
 */
export async function setMemberPro(userId: string, on: boolean): Promise<{ changed: boolean; sent?: ProCodeSent; left?: "active" | "issued" | "none" | null }> {
  await assertAdmin();
  if (on) {
    const sent = await makePro(userId, "admin");
    return sent ? { changed: true, sent } : { changed: false };
  }
  const now = new Date().toISOString();
  const { data, error } = await requireDb().from(USERS).update({ pro_at: null, pro_by: "", pro_off_at: now, updated_at: now }).eq("id", userId).not("pro_at", "is", null).select("id");
  if (error) {
    if (isMissingColumn(error)) throw new UserError(MIGRATION_NEEDED);
    throw new Error(error.message);
  }
  if (!(data as unknown[] | null)?.length) return { changed: false };
  return { changed: true, left: await codeLeft(userId) };
}

/** Which prices an account sees from its open codes once it is not Pro (setMemberPro): as proStatus reads them. */
async function codeLeft(userId: string): Promise<"active" | "issued" | "none" | null> {
  const { data, error } = await requireDb().from(CODES).select("expires_at, redeemed_at, revoked_at").eq("user_id", userId).is("revoked_at", null);
  if (error) {
    console.error("[pro] the account's codes could not be read after Pro was taken back", error.message);
    return null;
  }
  const states = ((data ?? []) as Pick<CodeRow, "expires_at" | "redeemed_at" | "revoked_at">[]).map((k) => codeState(k));
  return states.includes("active") ? "active" : states.includes("issued") ? "issued" : "none";
}

/**
 * What was opened with a code ends with it: every session of the account (session_version) and a password
 * the member set from a code session (password_from_code). Called when a used code is revoked or replaced. A use an
 * open code of the account carries (clearCarried) is over then too.
 */
async function endCodeAccess(userId: string): Promise<{ passwordCleared: boolean }> {
  const c = requireDb();
  let row = await c.from(USERS).select("session_version, password_from_code").eq("id", userId).maybeSingle();
  if (isMissingColumn(row.error)) row = await c.from(USERS).select("session_version").eq("id", userId).maybeSingle();
  if (row.error) throw new Error(row.error.message);
  const u = row.data as { session_version: number; password_from_code?: boolean } | null;
  if (!u) return { passwordCleared: false };
  const clear = u.password_from_code === true;
  const at = new Date().toISOString();
  const { error } = await c
    .from(USERS)
    .update({ session_version: u.session_version + 1, updated_at: at, ...(clear ? { password_hash: null, password_from_code: false } : {}) })
    .eq("id", userId);
  if (error) throw new Error(error.message);
  await clearCarried(userId, at);
  return { passwordCleared: clear };
}

/**
 * Once every session of an account has ended (endCodeAccess at `endedAt`): a use an open code of it carries (carriedUse
 * — a Pro upgrade moved an earlier code's use there) is over too, so the stamp goes — the panel then says the code was
 * not entered, and a later «کد تازه» or «باطل کردن» does not sign the member out once more for it. Only a stamp older
 * than that sign-out, and only while it is still the one read (an entry meanwhile writes its own). A stamp makePro writes
 * a moment after this (it was storing its Pro code just then) stays: the next «کد تازه» then signs out once more, which
 * does no harm. Never throws (logged): the sign-out has happened.
 */
async function clearCarried(userId: string, endedAt: string): Promise<void> {
  const c = requireDb();
  const { data, error } = await c.from(CODES).select("id, created_at, redeemed_at, last_used_at").eq("user_id", userId).is("revoked_at", null);
  if (error) {
    console.error("[pro] the account's codes could not be read after a sign-out", error.message);
    return;
  }
  for (const r of (data ?? []) as Pick<CodeRow, "id" | "created_at" | "redeemed_at" | "last_used_at">[]) {
    if (!carriedUse(r) || Date.parse(r.last_used_at!) >= Date.parse(endedAt)) continue;
    const { error: e } = await c.from(CODES).update({ last_used_at: null }).eq("id", r.id).is("redeemed_at", null).eq("last_used_at", r.last_used_at!);
    if (e) console.error("[pro] a carried use could not be cleared", e.message);
  }
}

export interface CreateMemberInput {
  name: unknown;
  phone: unknown;
  email?: unknown;
  business?: unknown;
  city?: unknown;
  address?: unknown;
  password?: unknown;
  admin_note?: unknown;
  issue?: unknown;
  days?: unknown;
}

/**
 * Admin creates an account by hand (optionally with a password) and, if asked, issues its membership code. When another
 * issue for the new account at the same moment replaced that code (CodeSupersededError), the account is still created
 * and has that other code: `superseded`, no code to show.
 */
export async function createMember(input: CreateMemberInput): Promise<{ id: string; code: string | null; delivered: Delivered | null; superseded?: boolean }> {
  await assertAdmin();
  const c = requireDb();
  const name = text(input.name, 80);
  const phone = normalizePhone(text(input.phone, 30));
  const email = text(input.email, 160).toLowerCase();
  const password = typeof input.password === "string" ? input.password : "";
  if (name.length < 2) throw new UserError("نام را بنویسید.");
  if (!phone) throw new UserError("شماره‌ی موبایل معتبر نیست (مثلاً ۰۹۱۲۳۴۵۶۷۸۹).");
  if (email && !EMAIL_RE.test(email)) throw new UserError("ایمیل معتبر نیست.");
  if (password && (password.length < PASSWORD_MIN || password.length > PASSWORD_MAX)) throw new UserError("رمز عبور باید دست‌کم ۸ نویسه باشد.");
  const row = {
    name,
    phone,
    email,
    business: text(input.business, 120),
    city: text(input.city, 80),
    address: text(input.address, 400),
    admin_note: text(input.admin_note, 1000),
    password_hash: password ? await hashPassword(password) : null,
    created_by_admin: true,
  };
  const { data, error } = await c.from(USERS).insert(row).select("id").single();
  if (error) {
    if (error.code === "23505") throw new UserError("حسابی با این شماره یا ایمیل از قبل وجود دارد.");
    throw new Error(error.message);
  }
  const id = (data as { id: string }).id;
  if (input.issue === true || input.issue === "on" || input.issue === "true") {
    const days = Math.max(0, Math.round(Number(input.days ?? (await getSettings()).pro.defaultDays) || 0));
    let issued;
    try {
      issued = await issueCode(id, { days });
    } catch (e) {
      if (e instanceof CodeSupersededError) return { id, code: null, delivered: null, superseded: true };
      throw e;
    }
    const delivered = await deliverCode({ id, name, phone, email }, issued, "admin");
    return { id, code: issued.code, delivered };
  }
  return { id, code: null, delivered: null };
}

export async function updateMember(id: string, input: Record<string, unknown>): Promise<void> {
  await assertAdmin();
  const c = requireDb();
  const fields: Record<string, unknown> = { updated_at: new Date().toISOString() };
  if ("name" in input) {
    const name = text(input.name, 80);
    if (name.length < 2) throw new UserError("نام را بنویسید.");
    fields.name = name;
  }
  if ("phone" in input) {
    const phone = normalizePhone(text(input.phone, 30));
    if (!phone) throw new UserError("شماره‌ی موبایل معتبر نیست.");
    fields.phone = phone;
  }
  if ("email" in input) {
    const email = text(input.email, 160).toLowerCase();
    if (email && !EMAIL_RE.test(email)) throw new UserError("ایمیل معتبر نیست.");
    fields.email = email;
  }
  for (const k of ["business", "city", "address", "postal_code", "admin_note"] as const) if (k in input) fields[k] = text(input[k], k === "admin_note" ? 1000 : 400);
  const { error } = await c.from(USERS).update(fields).eq("id", id);
  if (error) {
    if (error.code === "23505") throw new UserError("این شماره یا ایمیل برای حساب دیگری ثبت شده است.");
    throw new Error(error.message);
  }
}

async function bumpSession(id: string, extra: Record<string, unknown>): Promise<void> {
  const c = requireDb();
  const { data, error } = await c.from(USERS).select("session_version").eq("id", id).maybeSingle();
  if (error) throw new Error(error.message);
  if (!data) throw new UserError("حساب پیدا نشد.");
  const { error: ue } = await c
    .from(USERS)
    .update({ ...extra, session_version: (data as { session_version: number }).session_version + 1, updated_at: new Date().toISOString() })
    .eq("id", id);
  if (ue) throw Object.assign(new Error(ue.message), { code: ue.code });
}

export async function setMemberPassword(id: string, password: string): Promise<void> {
  await assertAdmin();
  if (password.length < PASSWORD_MIN || password.length > PASSWORD_MAX) throw new UserError("رمز عبور باید دست‌کم ۸ نویسه باشد.");
  const password_hash = await hashPassword(password);
  // a password the admin sets is the account's own, not tied to a membership or Pro code
  try {
    await bumpSession(id, { password_hash, password_from_code: false });
  } catch (e) {
    if (!isMissingColumn(e as { code?: string })) throw e;
    await bumpSession(id, { password_hash });
  }
}

export async function setMemberDisabled(id: string, disabled: boolean): Promise<void> {
  await assertAdmin();
  await bumpSession(id, { disabled });
}

/**
 * Users → «مدیر کردن» / «برداشتن دسترسی مدیر». Making an account admin follows the same rules as the activation
 * on /admin/login (promotionBlock: the ADMIN_PHONES allow-list, an own password — an admin never signs in with
 * a code), it is logged with who did it and the team is told; every session of the account ends either way.
 * The last admin account cannot lose the role while ADMIN_PASSWORD is not set (nobody could open the panel).
 */
export async function setMemberRole(id: string, role: "user" | "admin"): Promise<{ changed: boolean; who: Pick<Account, "name" | "phone"> }> {
  await assertAdmin();
  const c = requireDb();
  let r = await c.from(USERS).select("id, name, phone, role, disabled, password_hash, password_from_code").eq("id", id).maybeSingle();
  if (isMissingColumn(r.error)) r = await c.from(USERS).select("id, name, phone, role, disabled, password_hash").eq("id", id).maybeSingle();
  if (r.error) throw new Error(r.error.message);
  const u = r.data as (Pick<Account, "id" | "name" | "phone" | "role" | "disabled"> & { password_hash: string | null; password_from_code?: boolean }) | null;
  if (!u) throw new UserError("حساب پیدا نشد.");
  const who = { name: u.name, phone: u.phone };
  if (u.role === role) return { changed: false, who };
  if (role === "admin") {
    const why = promotionBlock(u);
    if (why) throw new UserError(why);
  } else if (!adminConfigured()) {
    const { count } = await c.from(USERS).select("id", { count: "exact", head: true }).eq("role", "admin").neq("id", id);
    if (!count) throw new UserError("این تنها حساب مدیر است و ADMIN_PASSWORD تنظیم نشده؛ با برداشتن دسترسی، دیگر کسی نمی‌تواند وارد پنل شود.");
  }
  await bumpSession(id, { role });
  const actor = await adminActor();
  console.info(`[admin] account ${u.id} (${u.phone}) ${role === "admin" ? "made admin" : "is no longer admin"} — by ${actor}`);
  after(async () => {
    const s = await getSettingsFresh().catch(() => null);
    if (s) await notifyTeam(`${role === "admin" ? "یک حساب در پنل سلین مدیر شد" : "دسترسی مدیر یک حساب در پنل سلین برداشته شد"}\n${u.name || "—"} — ${u.phone}\nانجام‌دهنده: ${actor}`, s.notify);
  });
  return { changed: true, who };
}

/**
 * Deletes an account. Every code of it that someone may still type is kept as a tombstone first (pro.ts retireCodes),
 * so its number goes to nobody else for a year — if that cannot be written, nothing is deleted. Then its code rows are
 * deleted (with what was deleted read back: a code issued for the account since the first read gets its tombstone
 * too), and only then the account. Once 20261215100000_celin_short_codes.sql has run, the database itself writes the
 * tombstone of every code row deleted, in the delete's own transaction — also of one issued in the last moment, which
 * the account's delete takes with it (on delete cascade); the site's own tombstones stay for databases without it.
 */
export async function deleteMember(id: string): Promise<void> {
  await assertAdmin();
  const c = requireDb();
  type Gone = Pick<CodeRow, "id" | "code_enc" | "revoked_at" | "expires_at"> & { code_hash: string };
  const cols = "id, code_hash, code_enc, revoked_at, expires_at";
  const codes = await allRows<Gone>((a, b) => c.from(CODES).select(cols).eq("user_id", id).order("created_at").order("id").range(a, b));
  await retireCodes(codes);
  const { data, error: codesError } = await c.from(CODES).delete().eq("user_id", id).select(cols);
  if (codesError) throw new Error(codesError.message);
  const seen = new Set(codes.map((r) => r.id));
  await retireCodes(((data ?? []) as Gone[]).filter((r) => !seen.has(r.id)));
  const { error } = await c.from(USERS).delete().eq("id", id);
  if (error) throw new Error(error.message);
}

// ------------------------------------------------------------------ membership requests & codes

export async function listRequests(): Promise<RequestRow[] | null> {
  await assertAdmin();
  const c = db();
  if (!c) return null;
  const { data, error } = await c.from(REQUESTS).select("id, user_id, business, city, instagram, kind, note, status, reply, created_at, decided_at").order("created_at", { ascending: false }).limit(1000);
  if (error) {
    if (isMissingTable(error)) return null;
    throw new Error(error.message);
  }
  const rows = (data ?? []) as Omit<RequestRow, "user">[];
  const ids = [...new Set(rows.map((r) => r.user_id))];
  const users = new Map<string, RequestRow["user"]>();
  for (let i = 0; i < ids.length; i += 150) {
    const { data: us } = await c.from(USERS).select("id, name, phone, email, business, city").in("id", ids.slice(i, i + 150));
    for (const u of (us ?? []) as (NonNullable<RequestRow["user"]> & { id: string })[]) users.set(u.id, u);
  }
  return rows.map((r) => ({ ...r, user: users.get(r.user_id) ?? null }));
}

const DECIDED = "این درخواست قبلاً بررسی شده است؛ صفحه را دوباره باز کنید.";

export async function approveRequest(requestId: string, daysInput?: unknown): Promise<{ code: string; delivered: Delivered; user: Pick<Account, "name" | "phone"> }> {
  await assertAdmin();
  const c = requireDb();
  // claim the request first (one approval only, even from two tabs or two admins)
  const { data, error } = await c.from(REQUESTS).update({ status: "approved", decided_at: new Date().toISOString(), reply: "" }).eq("id", requestId).eq("status", "pending").select("id, user_id").maybeSingle();
  if (error) throw new Error(error.message);
  const req = data as { id: string; user_id: string } | null;
  if (!req) {
    const { data: exists } = await c.from(REQUESTS).select("id").eq("id", requestId).maybeSingle();
    throw new UserError(exists ? DECIDED : "درخواست پیدا نشد.");
  }
  const { data: u, error: ue } = await c.from(USERS).select("id, name, phone, email, disabled").eq("id", req.user_id).maybeSingle();
  if (ue) throw new Error(ue.message);
  const user = u as (Pick<Account, "id" | "name" | "phone" | "email"> & { disabled: boolean }) | null;
  if (!user) throw new UserError("حساب این درخواست دیگر وجود ندارد.");
  const days = Math.max(0, Math.round(Number(daysInput ?? (await getSettings()).pro.defaultDays) || 0));
  let issued;
  try {
    issued = await issueReplacing(user.id, { days, requestId: req.id });
  } catch (e) {
    // another issue for the account at the same moment («کد تازه», a second tab) gave the member a working code: the
    // request is answered by it and stays approved; this approval's code was neither shown nor sent
    if (e instanceof CodeSupersededError) throw new CodeSupersededError(e.replacedLive, "درخواست تأیید شد، اما در همین لحظه کد دیگری برای همین حساب صادر شد و همان کد معتبر است؛ کد این تأیید فرستاده نشد.");
    // give the request back, so it can be approved again
    await c.from(REQUESTS).update({ status: "pending", decided_at: null }).eq("id", req.id);
    throw e;
  }
  if (issued.replacedLive) await endCodeAccess(user.id);
  const delivered = await deliverCode(user, issued, "request");
  return { code: issued.code, delivered, user: { name: user.name, phone: user.phone } };
}

export async function rejectRequest(requestId: string, reply: string): Promise<void> {
  await assertAdmin();
  const c = requireDb();
  const { data, error } = await c
    .from(REQUESTS)
    .update({ status: "rejected", reply: reply.trim().slice(0, 800), decided_at: new Date().toISOString() })
    .eq("id", requestId)
    .eq("status", "pending")
    .select("user_id")
    .maybeSingle();
  if (error) throw new Error(error.message);
  if (!data) {
    const { data: exists } = await c.from(REQUESTS).select("id").eq("id", requestId).maybeSingle();
    throw new UserError(exists ? DECIDED : "درخواست پیدا نشد.");
  }
  await postMessage((data as { user_id: string }).user_id, {
    kind: "pro",
    title_fa: "درباره‌ی درخواست عضویت",
    title_en: "About your membership request",
    body_fa: reply.trim() ? reply.trim().slice(0, 800) : "درخواست عضویت شما در حال حاضر تأیید نشد. برای اطلاعات بیشتر با فروشگاه در تماس باشید.",
    body_en: reply.trim() ? reply.trim().slice(0, 800) : "Your membership request was not approved at this time. Please contact the store for details.",
    link: "/account/pro",
  });
}

/**
 * issueCode for an admin's renewal or approval, and for makePro: when another issue for the account at the same moment
 * replaced this code (CodeSupersededError, which goes on to the caller), a used code this issue was to replace — revoked
 * by it or by that other issue — still ends what was opened with it (endCodeAccess): the other issue may be makePro,
 * which signs nobody out, and ending it twice does no harm.
 */
async function issueReplacing(userId: string, opts: Parameters<typeof issueCode>[1]): Promise<Awaited<ReturnType<typeof issueCode>>> {
  try {
    return await issueCode(userId, opts);
  } catch (e) {
    if (e instanceof CodeSupersededError && e.replacedLive) await endCodeAccess(userId);
    throw e;
  }
}

/**
 * Issues (or re-issues) a code for an account directly, without a request. `ended`: the replaced code was used and what
 * it opened ended; `carried`: that use was only carried by it (a Pro code never entered, carriedUse — the member had
 * signed in with the code before it).
 */
export async function issueForMember(userId: string, daysInput?: unknown): Promise<{ code: string; delivered: Delivered; ended: boolean; carried: boolean; passwordCleared: boolean; pro: boolean }> {
  await assertAdmin();
  const c = requireDb();
  const { data, error } = await c.from(USERS).select("id, name, phone, email").eq("id", userId).maybeSingle();
  if (error) throw new Error(error.message);
  const user = data as Pick<Account, "id" | "name" | "phone" | "email"> | null;
  if (!user) throw new UserError("حساب پیدا نشد.");
  // a Pro account gets a new Pro code (no expiry); everyone else a membership code
  const pro = Boolean(await proSince(user.id));
  const days = pro ? 0 : Math.max(0, Math.round(Number(daysInput ?? (await getSettings()).pro.defaultDays) || 0));
  const issued = await issueReplacing(user.id, pro ? { kind: "pro", days: null } : { days });
  // the replaced code was used (still working or expired since — a renewal): whoever used it is signed out and a
  // password made with it is removed (a leaked code is the usual reason to replace one)
  const { passwordCleared } = issued.replacedLive ? await endCodeAccess(user.id) : { passwordCleared: false };
  // an open request of this member is answered by this code
  await c.from(REQUESTS).update({ status: "approved", decided_at: new Date().toISOString() }).eq("user_id", user.id).eq("status", "pending");
  const delivered = await deliverCode(user, issued, pro ? "pro-new" : "admin");
  return { code: issued.code, delivered, ended: issued.replacedLive, carried: issued.replacedLive && issued.replacedCarried, passwordCleared, pro };
}

export async function listCodes(): Promise<CodeListRow[] | null> {
  await assertAdmin();
  const c = db();
  if (!c) return null;
  const { data, error } = await c.from(CODES).select(CODE_COLUMNS).order("created_at", { ascending: false }).limit(2000);
  if (error) {
    if (isMissingTable(error)) return null;
    throw new Error(error.message);
  }
  const rows = (data ?? []) as CodeRow[];
  const ids = [...new Set(rows.map((r) => r.user_id))];
  const users = new Map<string, Pick<Account, "name" | "phone">>();
  for (let i = 0; i < ids.length; i += 150) {
    const { data: us } = await c.from(USERS).select("id, name, phone").in("id", ids.slice(i, i + 150));
    for (const u of (us ?? []) as (Pick<Account, "name" | "phone"> & { id: string })[]) users.set(u.id, { name: u.name, phone: u.phone });
  }
  return rows.map(({ code_enc: _, ...r }) => ({ ...r, state: codeState(r), user: users.get(r.user_id) ?? null }));
}

export async function revealMemberCode(codeId: string): Promise<string> {
  await assertAdmin();
  const { data, error } = await requireDb().from(CODES).select("code_enc").eq("id", codeId).maybeSingle();
  if (error) throw new Error(error.message);
  if (!data) throw new UserError("کد پیدا نشد.");
  const code = revealCode(data as { code_enc: string });
  if (!code) throw new UserError("این کد با کلید فعلی خوانده نمی‌شود (APP_SECRET عوض شده است)؛ کد تازه صادر کنید.");
  return code;
}

/** What «باطل کردن» did (the admin's answer words it). */
export interface Revoked {
  /** the code was used: every session of the account ended (and a code-made password went: passwordCleared) */
  ended: boolean;
  passwordCleared: boolean;
  /** the account is Pro (it keeps its prices without a code) */
  pro: boolean;
  /** the code was an active membership (entered, not expired): the account saw members' prices with it */
  active: boolean;
  /** its use was only carried (a Pro code never entered, carriedUse: the member had signed in with the code before it) */
  carried: boolean;
  /** it was no longer open (replaced or revoked before — a page loaded earlier, or at that very moment): nothing revoked */
  already: boolean;
}

/**
 * Revokes a code. If it was in use, every session of the account ends and a password set from a code
 * session is removed (whoever had the code loses the account too); the member gets an inbox note. A code that is no
 * longer open is not revoked again (revokedBefore).
 */
export async function revokeMemberCode(codeId: string): Promise<Revoked> {
  await assertAdmin();
  const c = requireDb();
  // the returned row is the one after the update: a use of the code that got in before it shows in
  // redeemed_at / last_used_at, and one that comes after it is refused (touchCode needs revoked_at null)
  const { data, error } = await c.from(CODES).update({ revoked_at: new Date().toISOString() }).eq("id", codeId).is("revoked_at", null).select("user_id, redeemed_at, last_used_at, expires_at, created_at").maybeSingle();
  if (error) throw new Error(error.message);
  const row = data as { user_id: string; redeemed_at: string | null; last_used_at: string | null; expires_at: string | null; created_at: string } | null;
  if (!row) return revokedBefore(codeId);
  const used = wasUsed([row]);
  const state = codeState({ ...row, revoked_at: null });
  const carried = carriedUse(row);
  const { passwordCleared } = used ? await endCodeAccess(row.user_id) : { passwordCleared: false };
  // a Pro account keeps its prices without a code (only «برداشتن Pro» ends Pro)
  const pro = Boolean(await proSince(row.user_id));
  if (pro) {
    await postMessage(row.user_id, {
      kind: "pro",
      title_fa: "کد Pro شما باطل شد",
      title_en: "Your Pro code has been revoked",
      body_fa: "کد Pro شما از سوی فروشگاه باطل شد و دیگر برای ورود با کد کار نمی‌کند. حساب شما همچنان Pro است؛ برای کد تازه با فروشگاه تماس بگیرید.",
      body_en: "Your Pro code was revoked by the store and no longer signs you in. Your account is still Pro — contact the store for a new code.",
      link: "/account/pro",
    });
  } else if (used && (state === "active" || (state === "issued" && carried))) {
    // a membership entered with this code, or with the code before it (a Pro code that carries that use, Pro taken back
    // since): the member was signed in with it and is signed out now
    await postMessage(row.user_id, {
      kind: "pro",
      title_fa: "عضویت شما پایان یافت",
      title_en: "Your membership has ended",
      body_fa: "کد عضویت شما از سوی فروشگاه باطل شد و قیمت‌ها دیگر نمایش داده نمی‌شود. برای تمدید یا کد تازه، از بخش «عضویت و Pro» درخواست دهید یا با فروشگاه تماس بگیرید.",
      body_en: "Your membership code was revoked by the store, so prices are no longer shown. To renew, send a request under “Membership & Pro” or contact the store.",
      link: "/account/pro",
    });
  }
  return { ended: used, passwordCleared, pro, active: state === "active", carried, already: false };
}

/**
 * «باطل کردن» of a code that is no longer open (a page loaded before it was replaced or revoked, or a revoke at the
 * very moment of a Pro upgrade): nothing is revoked, and the member gets no note. Every replacement or revoke of a used
 * code ended what it opened — except a Pro upgrade's, which signs nobody out: a used code it replaced has what it opened
 * open still until something ends it, and then this revoke ends it (endCodeAccess), as it would have a moment earlier.
 * Open still: an open code of the account carries its very use (carriedUse with its last use: makePro moved it there,
 * and every sign-out since removed it — clearCarried), or the upgrade replaced it (stored before the account became
 * Pro, revoked at or after it) and the code that replaced it is the only code stored after it and still open — also
 * when the member has entered that Pro code since, which overwrote the carried use. Once that Pro code was replaced
 * («کد تازه», an approval) or revoked, that already ended what the used code opened (the Pro code carried its use, was
 * entered, or carryUse ended it at once), so nothing changes.
 */
async function revokedBefore(codeId: string): Promise<Revoked> {
  const c = requireDb();
  const { data, error } = await c.from(CODES).select("id, user_id, redeemed_at, last_used_at, revoked_at, created_at").eq("id", codeId).maybeSingle();
  if (error) throw new Error(error.message);
  const row = data as Pick<CodeRow, "id" | "user_id" | "redeemed_at" | "last_used_at" | "revoked_at" | "created_at"> | null;
  if (!row) throw new UserError("این کد دیگر وجود ندارد؛ صفحه را دوباره باز کنید.");
  const since = await proSince(row.user_id);
  const nothing: Revoked = { ended: false, passwordCleared: false, pro: Boolean(since), active: false, carried: false, already: true };
  const last = row.last_used_at ?? row.redeemed_at;
  if (!last) return nothing;
  const at = (t: string | null) => (t ? Date.parse(t) : NaN);
  const { data: codes, error: e } = await c.from(CODES).select("id, created_at, redeemed_at, last_used_at, revoked_at").eq("user_id", row.user_id);
  if (e) throw new Error(e.message);
  const all = (codes ?? []) as Pick<CodeRow, "id" | "created_at" | "redeemed_at" | "last_used_at" | "revoked_at">[];
  let open = all.some((k) => !k.revoked_at && carriedUse(k) && at(k.last_used_at) === at(last));
  if (!open && since && at(row.created_at) < at(since) && at(row.revoked_at) >= at(since)) {
    const later = all.filter((k) => storedAfter(k, row));
    open = later.length === 1 && !later[0].revoked_at;
  }
  if (!open) return nothing;
  const { passwordCleared } = await endCodeAccess(row.user_id);
  return { ...nothing, ended: true, passwordCleared };
}

/**
 * Sets a new expiry: `days` from today (0 = never expires). A revoked code, or one retired a year after its expiry
 * (its number may be someone else's by now), is not extended.
 */
export async function extendMemberCode(codeId: string, daysInput: unknown): Promise<void> {
  await assertAdmin();
  const days = Math.max(0, Math.round(Number(daysInput) || 0));
  const expires_at = days ? new Date(Date.now() + days * 86400_000).toISOString() : null;
  const { data, error } = await requireDb().from(CODES).update({ expires_at }).eq("id", codeId).is("revoked_at", null).select("id");
  if (error) throw new Error(error.message);
  if (!(data as unknown[] | null)?.length) throw new UserError("این کد دیگر تمدید نمی‌شود (باطل شده، یا بیش از یک سال از پایان اعتبارش گذشته است)؛ کد تازه صادر کنید.");
}
