"use server";

import { refresh } from "next/cache";
import { redirect } from "next/navigation";
import { adminSetAccess } from "@/lib/access";
import { assertAdmin } from "@/lib/admin-auth";
import { adminCreateMember, adminDeleteMember, adminMember, adminResetPassword, adminUpdateMember } from "@/lib/members";
import type { Result } from "@/lib/types";
import { DOWN, EXPIRED, str, type MemberState } from "@/components/admin/orders/words";

/**
 * Members and what is open for them. Reads of access are live (no cache tag): a change only redraws the page.
 * A temporary password travels back in the answer once and is kept nowhere else.
 */

const guard = async (): Promise<boolean> => assertAdmin().then(() => true, () => false);

/** «افزودن عضو»: answers the temporary password, to be shown once */
export async function createMember(_: MemberState, form: FormData): Promise<MemberState> {
  const at = Date.now();
  if (!(await guard())) return { ok: false, error: EXPIRED, at };
  const typed = { name: str(form.get("name")), phone: str(form.get("phone")), email: str(form.get("email")) };
  try {
    const res = await adminCreateMember({ name: typed.name, phone: typed.phone, email: typed.email });
    if (!res.ok) return { ...res, typed, at };
    refresh();
    return { ...res, name: typed.name.trim(), phone: typed.phone.trim(), at };
  } catch {
    return { ok: false, error: DOWN, typed, at };
  }
}

/** name, mobile, e-mail and the manager's note; the status is kept as it is (blocking has its own button) */
export async function saveMember(_: MemberState, form: FormData): Promise<MemberState> {
  const at = Date.now();
  if (!(await guard())) return { ok: false, error: EXPIRED, at };
  const id = str(form.get("id"));
  const typed = { name: str(form.get("name")), phone: str(form.get("phone")), email: str(form.get("email")), note: str(form.get("note")) };
  try {
    const now = await adminMember(id);
    if (!now) return { ok: false, error: "این عضو دیگر وجود ندارد.", at };
    const res = await adminUpdateMember(id, { ...typed, status: now.status });
    if (!res.ok) return { ...res, typed, at };
    refresh();
    return { ...res, at };
  } catch {
    return { ok: false, error: DOWN, typed, at };
  }
}

/** blocking ends the member's sessions at once; what was opened for them is kept */
export async function setMemberBlocked(_: MemberState, form: FormData): Promise<MemberState> {
  const at = Date.now();
  if (!(await guard())) return { ok: false, error: EXPIRED, at };
  const id = str(form.get("id"));
  const blocked = form.get("blocked") === "1";
  try {
    const m = await adminMember(id);
    if (!m) return { ok: false, error: "این عضو دیگر وجود ندارد.", at };
    const res = await adminUpdateMember(id, { name: m.name, phone: m.phone, email: m.email, note: m.note, status: blocked ? "blocked" : "active" });
    if (!res.ok) return { ...res, at };
    refresh();
    return { ok: true, message: blocked ? "حساب این عضو بسته شد." : "حساب این عضو دوباره باز شد.", at };
  } catch {
    return { ok: false, error: DOWN, at };
  }
}

/** «رمز تازه»: a temporary password, shown once; every open session of the member ends */
export async function resetMemberPassword(_: MemberState, form: FormData): Promise<MemberState> {
  const at = Date.now();
  if (!(await guard())) return { ok: false, error: EXPIRED, at };
  try {
    return { ...(await adminResetPassword(str(form.get("id")))), at };
  } catch {
    return { ok: false, error: DOWN, at };
  }
}

export async function removeMember(id: string): Promise<Result> {
  if (!(await guard())) return { ok: false, error: EXPIRED };
  let res: Result;
  try {
    res = await adminDeleteMember(id);
  } catch {
    return { ok: false, error: DOWN };
  }
  if (!res.ok) return res;
  redirect("/admin/members?deleted=1");
}

/** one switch of «آثار باز برای این عضو»: the form says which work and whether it is to be open */
export async function setMemberAccess(_: MemberState, form: FormData): Promise<MemberState> {
  const at = Date.now();
  if (!(await guard())) return { ok: false, error: EXPIRED, at };
  try {
    const res = await adminSetAccess(str(form.get("member")), str(form.get("item")), form.get("open") === "1");
    if (res.ok) refresh();
    return { ...res, at };
  } catch {
    return { ok: false, error: DOWN, at };
  }
}
