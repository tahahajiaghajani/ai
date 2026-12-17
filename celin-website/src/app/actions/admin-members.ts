"use server";

import { refresh as refreshRouter } from "next/cache";
import { guard } from "@/lib/admin-action";
import {
  approveRequest,
  createMember,
  deleteMember,
  extendMemberCode,
  issueForMember,
  rejectRequest,
  revealMemberCode,
  revokeMemberCode,
  setMemberDisabled,
  setMemberPassword,
  setMemberPro,
  setMemberRole,
  updateMember,
  type Delivered,
  type Revoked,
} from "@/lib/members";
import { CodeSupersededError } from "@/lib/pro";
import { text, type Result } from "@/lib/action";

/** Admin: accounts, membership requests and codes, Pro. Every action runs through guard() (session check first). */

/** The panel page the action came from is rendered again into its answer. */
function refresh() {
  refreshRouter();
}

/** A code issue that another issue for the account replaced at the same moment: the dialog says so and offers no second try. */
type Superseded = { ok: false; error: string; superseded: true };

/**
 * Runs an issue; when another issue for the account at the same moment replaced its code (CodeSupersededError), the
 * page is drawn again (the codes and the request changed) and the answer says so.
 */
async function issuing<T>(fn: () => Promise<T>): Promise<{ r: T } | Superseded> {
  try {
    return { r: await fn() };
  } catch (e) {
    if (!(e instanceof CodeSupersededError)) throw e;
    refresh();
    return { ok: false, error: e.message, superseded: true };
  }
}

/** What actually carried the code to the member; `warn` when nothing did (the admin sends it with the buttons). */
function deliveredNote(d: Delivered | null): { note: string; warn: boolean } {
  if (!d) return { note: "", warn: false };
  const ways = [d.inbox ? "در پیام‌های حساب عضو قرار گرفت" : "", d.sms ? "پیامک شد" : "", d.email ? "ایمیل شد" : ""].filter(Boolean);
  const smsFailed = d.smsError && d.smsError !== "not configured" ? ` (پیامک فرستاده نشد: ${d.smsError})` : "";
  if (!ways.length) return { note: `کد برای عضو فرستاده نشد${smsFailed}؛ با دکمه‌های زیر برایش بفرستید.`, warn: true };
  return { note: `کد ${ways.join("، ")}.${smsFailed}`, warn: Boolean(smsFailed) };
}

export async function adminCreateMember(input: Record<string, unknown>): Promise<Result<{ id: string; code: string | null; note: string; warn: boolean }>> {
  return guard(async () => {
    const r = await createMember({ ...input, name: input.name, phone: input.phone });
    refresh();
    const message = r.code ? "حساب ساخته شد و کد عضویت صادر شد." : r.superseded ? "حساب ساخته شد؛ کدی که در همین لحظه از جای دیگری برایش صادر شد، کد آن است." : "حساب ساخته شد.";
    return { ok: true, message, id: r.id, code: r.code, ...deliveredNote(r.delivered) };
  });
}

export async function adminUpdateMember(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    await updateMember(text(input.id, 40), input);
    refresh();
    return { ok: true, message: "ذخیره شد." };
  });
}

export async function adminSetPassword(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    await setMemberPassword(text(input.id, 40), typeof input.password === "string" ? input.password : "");
    refresh();
    return { ok: true, message: "رمز تازه ذخیره شد؛ کاربر از همه‌ی دستگاه‌ها خارج شد." };
  });
}

export async function adminSetDisabled(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    const disabled = input.disabled === true;
    await setMemberDisabled(text(input.id, 40), disabled);
    refresh();
    return { ok: true, message: disabled ? "حساب غیرفعال شد." : "حساب فعال شد." };
  });
}

export async function adminSetRole(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    const role = input.role === "admin" ? "admin" : "user";
    const r = await setMemberRole(text(input.id, 40), role);
    refresh();
    if (!r.changed) return { ok: true, message: role === "admin" ? "این حساب از قبل مدیر است." : "این حساب مدیر نیست." };
    return { ok: true, message: role === "admin" ? "این حساب اکنون مدیر است؛ از این پس با شماره و رمز خودش وارد پنل می‌شود." : "دسترسی مدیر برداشته شد و حساب از همه‌ی دستگاه‌ها خارج شد." };
  });
}

export async function adminDeleteMember(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    await deleteMember(text(input.id, 40));
    refresh();
    return { ok: true, message: "حساب حذف شد." };
  });
}

/**
 * Same as adminDeleteMember, but without revalidating: called from the member's own page, which would
 * otherwise re-render as "not found" before the browser moves on to the list (the list loads fresh anyway).
 */
export async function adminDeleteMemberFromPage(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    await deleteMember(text(input.id, 40));
    return { ok: true, message: "حساب حذف شد." };
  });
}

export async function adminApproveRequest(input: Record<string, unknown>): Promise<Result<{ code: string; note: string; warn: boolean; name: string; phone: string }> | Superseded> {
  return guard(async () => {
    const done = await issuing(() => approveRequest(text(input.id, 40), input.days));
    if (!("r" in done)) return done;
    const { r } = done;
    refresh();
    return { ok: true, message: "درخواست عضویت تأیید شد و کد عضویت صادر شد.", code: r.code, ...deliveredNote(r.delivered), name: r.user.name, phone: r.user.phone };
  });
}

export async function adminRejectRequest(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    await rejectRequest(text(input.id, 40), text(input.reply, 800));
    refresh();
    return { ok: true, message: "درخواست رد شد و به کاربر اطلاع داده شد." };
  });
}

export async function adminIssueCode(input: Record<string, unknown>): Promise<Result<{ code: string; note: string; warn: boolean; pro: boolean }> | Superseded> {
  return guard(async () => {
    const done = await issuing(() => issueForMember(text(input.userId, 40), input.days));
    if (!("r" in done)) return done;
    const { r } = done;
    refresh();
    const d = deliveredNote(r.delivered);
    // a replaced Pro code that only carried the use of the code before it was never entered itself (carriedUse)
    const ended = !r.ended
      ? ""
      : r.carried
        ? ` عضو کد قبلی را وارد نکرده بود، اما پیش‌تر با کد پیش از آن وارد شده بود؛ از همه‌ی دستگاه‌ها خارج شد${r.passwordCleared ? " و رمزی که با کد ساخته بود پاک شد" : ""}.`
        : ` کد قبلی (که استفاده شده بود) باطل شد و عضو از همه‌ی دستگاه‌ها خارج شد${r.passwordCleared ? "؛ رمزی هم که با آن کد ساخته شده بود پاک شد" : ""}.`;
    return { ok: true, message: r.pro ? "کد Pro تازه صادر شد (کدهای قبلی این حساب باطل شدند)." : "کد عضویت تازه صادر شد (کدهای قبلی این حساب باطل شدند).", code: r.code, note: `${d.note}${ended}`, warn: d.warn, pro: r.pro };
  });
}

/** The admin's answer to «باطل کردن» (revokeMemberCode). */
function revokedMessage(r: Revoked): string {
  const pw = r.passwordCleared ? (r.carried || r.already ? " و رمزی که با کد ساخته بود پاک شد" : " و رمزی که با این کد ساخته بود پاک شد") : "";
  const proNote = "این حساب Pro است و قیمت عمده را همچنان می‌بیند (برای پایان Pro، «برداشتن Pro»).";
  if (r.already) {
    // a page loaded before the code was replaced: only a Pro upgrade's replacement leaves what it opened open, until
    // that Pro code is replaced or revoked too (revokedBefore)
    if (!r.ended) return "این کد پیش‌تر باطل شده بود یا جایش را به کد تازه‌تری داده بود؛ چیزی تغییر نکرد.";
    return `این کد پیش‌تر جایش را به کد Pro داده بود؛ چون استفاده شده بود، عضو حالا از همه‌ی دستگاه‌ها خارج شد${pw}.${r.pro ? ` ${proNote}` : ""}`;
  }
  const extra = !r.ended ? "" : r.carried ? ` عضو این کد را وارد نکرده بود، اما پیش‌تر با کد قبلی وارد شده بود؛ از همه‌ی دستگاه‌ها خارج شد${pw}.` : ` عضو از همه‌ی دستگاه‌ها خارج شد${pw}.`;
  // the members' prices end only with a code the member had entered (one never entered showed none)
  return r.pro ? `کد باطل شد؛ ${proNote}${extra}` : r.active ? `کد باطل شد؛ قیمت‌ها برای این حساب دیگر نمایش داده نمی‌شود.${extra}` : `کد باطل شد.${extra}`;
}

export async function adminRevealCode(input: Record<string, unknown>): Promise<Result<{ code: string }>> {
  return guard(async () => ({ ok: true, code: await revealMemberCode(text(input.id, 40)) }));
}

export async function adminRevokeCode(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    const r = await revokeMemberCode(text(input.id, 40));
    refresh();
    return { ok: true, message: revokedMessage(r) };
  });
}

/** The answer to «برداشتن Pro», by the account's open code (setMemberPro's `left`). */
const TAKEN_BACK = {
  active: "Pro برداشته شد؛ این حساب از این پس قیمت اعضا را می‌بیند (کدش کار می‌کند).",
  issued: "Pro برداشته شد؛ عضو تا کدش را وارد نکند قیمتی نمی‌بیند (کدش کار می‌کند).",
  none: "Pro برداشته شد؛ این حساب کد معتبری ندارد و قیمتی نمی‌بیند. برای قیمت اعضا، کد تازه صادر کنید.",
  unknown: "Pro برداشته شد.",
} as const;

/** Pro by hand: on → Pro now with its own code (as when the threshold is reached); off → back to the members' prices, with a code the member has entered. */
export async function adminSetPro(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    const on = input.on === true;
    const r = await setMemberPro(text(input.id, 40), on);
    refresh();
    if (!r.changed) return { ok: true, message: on ? "این حساب از قبل Pro بود." : "این حساب Pro نبود." };
    // members' prices only with a code the member has entered (a Pro code that only carries the use of the code before
    // it was not entered: setMemberPro's `left`)
    if (!on) return { ok: true, message: TAKEN_BACK[r.left ?? "unknown"] };
    // a Pro code nearly always; only when none could be issued, the member's current code (or none) went with the message
    const message =
      r.sent === "pro"
        ? "حساب Pro شد؛ کد Pro برای عضو فرستاده شد."
        : r.sent === "member"
          ? "حساب Pro شد، اما کد Pro صادر نشد؛ پیام Pro با کد فعلی عضو فرستاده شد. برای کد Pro، کد تازه صادر کنید."
          : "حساب Pro شد، اما کد Pro صادر نشد و عضو کد فعالی ندارد؛ برای کد Pro، کد تازه صادر کنید.";
    return { ok: true, message };
  });
}

export async function adminExtendCode(input: Record<string, unknown>): Promise<Result> {
  return guard(async () => {
    await extendMemberCode(text(input.id, 40), input.days);
    refresh();
    return { ok: true, message: "اعتبار کد به‌روز شد." };
  });
}
