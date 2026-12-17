"use server";

import { refresh } from "next/cache";
import { redirect } from "next/navigation";
import { COPY } from "@/content/copy";
import { accessSet, claimFree } from "@/lib/access";
import { blocked, failed, guarded, MEMBER_SIGNIN, overLimit, succeeded, trapped } from "@/lib/guard";
import { href, type Lang } from "@/lib/i18n";
import { changeMemberPassword, closeMemberSession, currentMember, joinMember, joinProblem, loginKey, membersEnabled, safeNext, signInMember, updateMemberProfile } from "@/lib/members";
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

const loginPath = (lang: Lang, next: string) => `${href(lang, "/account/login")}?next=${encodeURIComponent(href(lang, next))}`;

export async function joinAction(_prev: FormState, form: FormData): Promise<FormState> {
  const lang = langOf(form);
  const c = COPY[lang];
  const values = { name: text(form, "name", 80), phone: text(form, "phone", 30), email: text(form, "email") };
  if (!membersEnabled()) return { error: c.account.off, values };
  if (guarded(form)) return { error: c.account.again, values };
  const input = { ...values, password: secret(form, "password"), lang };
  // a mistyped field is answered before the limiter counts a try
  const problem = joinProblem(input);
  if (problem) return { error: problem.error, field: problem.field, values };
  if (await overLimit("member-join", 5, 3600)) return { error: c.common.tooManyHour, values };
  const r = await joinMember(input);
  if (!r.ok) return { error: r.error, field: r.field, values };
  redirect(safeNext(form.get("next"), href(lang, "/library")));
}

export async function signInAction(_prev: FormState, form: FormData): Promise<FormState> {
  const lang = langOf(form);
  const c = COPY[lang];
  const login = text(form, "login");
  const values = { login };
  if (!membersEnabled()) return { error: c.account.off, values };
  // a browser that fills the form in by itself sends it at once: only the hidden field is asked here
  if (trapped(form)) return { error: c.account.again, values };
  // only wrong passwords are counted: per visitor, and per account (looked up exactly as signInMember looks it up)
  const key = loginKey(login);
  const subject = "email" in key ? key.email : key.phone;
  if (await blocked(MEMBER_SIGNIN, subject)) return { error: c.common.tooMany, values };
  const r = await signInMember(login, secret(form, "password"), lang);
  if (!r.ok) {
    await failed(MEMBER_SIGNIN, subject);
    return { error: r.error, values };
  }
  await succeeded(MEMBER_SIGNIN, subject);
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
  // a member's own forms need a session already: only the hidden field is asked (a browser may fill them at once)
  if (trapped(form)) return { error: c.account.again, values };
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
  if (trapped(form)) return { error: c.account.again };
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
