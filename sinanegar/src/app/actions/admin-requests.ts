"use server";

import { refresh } from "next/cache";
import { redirect } from "next/navigation";
import { assertAdmin } from "@/lib/admin-auth";
import { deleteRequest, updateRequest } from "@/lib/requests";
import type { Result } from "@/lib/types";
import { DOWN, EXPIRED, str, type RequestState } from "@/components/admin/orders/words";

/** the status of a request or message and the manager's own note */
export async function saveRequest(_: RequestState, form: FormData): Promise<RequestState> {
  const at = Date.now();
  try {
    await assertAdmin();
  } catch {
    return { ok: false, error: EXPIRED, at };
  }
  try {
    const res = await updateRequest(str(form.get("id")), str(form.get("status")), str(form.get("note")));
    if (res.ok) refresh();
    return { ...res, at };
  } catch {
    return { ok: false, error: DOWN, at };
  }
}

/** the request goes, and its attachment with it */
export async function removeRequest(id: string): Promise<Result> {
  try {
    await assertAdmin();
  } catch {
    return { ok: false, error: EXPIRED };
  }
  let res: Result;
  try {
    res = await deleteRequest(id);
  } catch {
    return { ok: false, error: DOWN };
  }
  if (!res.ok) return res;
  redirect("/admin/requests?deleted=1");
}
