"use server";

import { refresh } from "next/cache";
import { redirect } from "next/navigation";
import { COPY } from "@/content/copy";
import { accessSet, claimFree } from "@/lib/access";
import { guarded, overLimit } from "@/lib/guard";
import { href, phone, type Lang } from "@/lib/i18n";
import { changeMemberPassword, closeMemberSession, currentMember, joinMember, membersEnabled, safeNext, signInMember, updateMemberProfile } from "@/lib/members";
import type { Result } from "@/lib/types";
import type { FormState } from "@/components/member/util";

/**
 * Membership: joining, signing in and out, the member's own details, and the two questions the islands of the
 * public pages ask (what is on my shelf? may I take this free work?). The library functions validate and answer
 * in the visitor's language; this file only guards the door and decides where to go next.
 */

const langOf = (form: FormData): Lang => (form.get("lang") === "en" ? "en" : "fa");
const text = (form: FormData, key: string, max = 254): string => {
  const v = form.get(key);
  return typeof v === "string" ? v.trim().slice(0, max) : "";
};
const secret = (form: FormData, key: string): string => {
  const v = form.get(key);
  return typeof v === "string" ? v : "";
};

/**
 * <Guard /> measures how long a form took with a script. A form sent without JavaScript (or before the page woke
 * up) carries no such measure, so the moment the server drew the form (`shown`) stands in for it.
 */
function automated(form: FormData): boolean {
  if (form.get("elapsed") == null) {
    const shown = Number(form.get("shown"));
    if (Number.isFinite(shown) && shown > 0) form.set("elapsed", String(Date.now() - shown));
  }
  return guarded(form);
}

const loginPath = (lang: Lang, next: string) => `${href(lang, "/account/login")}?next=${encodeURIComponent(href(lang, next))}`;

export async function joinAction(_prev: FormState, form: FormData): Promise<FormState> {
  const lang = langOf(form);
  const c = COPY[lang];
  const values = { name: text(form, "name", 80), phone: text(form, "phone", 30), email: text(form, "email") };
  if (!membersEnabled()) return { error: c.account.off, values };
  if (automated(form)) return { error: c.account.again, values };
  if (await overLimit("member-join", 5, 3600)) return { error: c.common.tooMany, values };
  const r = await joinMember({ ...values, password: secret(form, "password"), lang });
  if (!r.ok) return { error: r.error, field: r.field, values };
  redirect(safeNext(form.get("next"), href(lang, "/library")));
}

export async function signInAction(_prev: FormState, form: FormData): Promise<FormState> {
  const lang = langOf(form);
  const c = COPY[lang];
  const login = text(form, "login");
  const values = { login };
  if (!membersEnabled()) return { error: c.account.off, values };
  if (automated(form)) return { error: c.account.again, values };
  // the account being tried has a counter of its own, however the number is typed
  if (await overLimit("member-signin", 10, 600, phone(login) || login.toLowerCase())) return { error: c.common.tooMany, values };
  const r = await signInMember(login, secret(form, "password"), lang);
  if (!r.ok) return { error: r.error, values };
  redirect(safeNext(form.get("next"), href(lang, "/library")));
}

/** a plain form action (no state): the session ends and the visitor is back at the door */
export async function signOutAction(form: FormData): Promise<void> {
  const lang = langOf(form);
  await closeMemberSession();
  redirect(href(lang, "/account/login"));
}

export async function profileAction(_prev: FormState, form: FormData): Promise<FormState> {
  const lang = langOf(form);
  const c = COPY[lang];
  const values = { name: text(form, "name", 80), email: text(form, "email") };
  const member = await currentMember();
  if (!member) redirect(loginPath(lang, "/account"));
  if (automated(form)) return { error: c.account.again, values };
  if (await overLimit("member-profile", 20, 3600, member.id)) return { error: c.common.tooMany, values };
  const r = await updateMemberProfile(member.id, values, lang);
  if (!r.ok) return { error: r.error, field: r.field, values };
  refresh();
  return { message: r.message, values };
}

export async function passwordAction(_prev: FormState, form: FormData): Promise<FormState> {
  const lang = langOf(form);
  const c = COPY[lang];
  const member = await currentMember();
  if (!member) redirect(loginPath(lang, "/account"));
  if (automated(form)) return { error: c.account.again };
  if (await overLimit("member-password", 6, 3600, member.id)) return { error: c.common.tooMany };
  const r = await changeMemberPassword(member.id, secret(form, "current"), secret(form, "next"), lang);
  if (!r.ok) return { error: r.error, field: r.field };
  return { message: r.message };
}

/** for islands on the cached public pages: the ids of the works open for whoever is looking (none when signed out) */
export async function myShelfAction(): Promise<string[]> {
  try {
    const member = await currentMember();
    return member ? [...(await accessSet(member.id))] : [];
  } catch {
    return [];
  }
}

/** a signed-in member takes a free digital work into their own library */
export async function claimFreeAction(itemId: string, lang: Lang): Promise<Result> {
  const l: Lang = lang === "en" ? "en" : "fa";
  const c = COPY[l];
  const member = await currentMember();
  if (!member) return { ok: false, error: c.shop.needLogin };
  if (await overLimit("member-claim", 30, 3600, member.id)) return { ok: false, error: c.common.tooMany };
  try {
    return await claimFree(member.id, typeof itemId === "string" ? itemId : "", l);
  } catch {
    return { ok: false, error: c.library.failed };
  }
}
