"use server";

import { refresh, updateTag } from "next/cache";
import { redirect } from "next/navigation";
import { adminOpenOrder } from "@/lib/access";
import { assertAdmin } from "@/lib/admin-auth";
import { adminDeleteOrder, setOrderNote, setOrderStatus } from "@/lib/orders";
import type { Result } from "@/lib/types";
import { DOWN, EXPIRED, str, type OrderState } from "@/components/admin/orders/words";

/**
 * The order page's two actions. Both are sent by a form (they work as a plain post too) and answer a Result with
 * `at`, so the same sentence can be said twice in a row.
 */

/** the status and the manager's own note, saved together */
export async function saveOrder(_: OrderState, form: FormData): Promise<OrderState> {
  const at = Date.now();
  try {
    await assertAdmin();
  } catch {
    return { ok: false, error: EXPIRED, at };
  }
  const id = str(form.get("id"));
  try {
    const status = await setOrderStatus(id, str(form.get("status")));
    if (!status.ok) return { ...status, at };
    const note = await setOrderNote(id, str(form.get("note")));
    if (!note.ok) return { ...note, at };
  } catch {
    return { ok: false, error: DOWN, at };
  }
  // cancelling gives counted stock back, and the shop says «ناموجود» from that count
  updateTag("shop");
  refresh();
  return { ok: true, message: "ذخیره شد.", at };
}

/** «بازکردن آثار دیجیتال این سفارش برای عضو» */
export async function openOrderWorks(_: OrderState, form: FormData): Promise<OrderState> {
  const at = Date.now();
  try {
    await assertAdmin();
  } catch {
    return { ok: false, error: EXPIRED, at };
  }
  try {
    const res = await adminOpenOrder(str(form.get("id")));
    if (res.ok) refresh();
    return { ...res, at };
  } catch {
    return { ok: false, error: DOWN, at };
  }
}

/** «پاک‌کردن سفارش» (spam and test orders): stock and opened works follow the rule of lib/orders.ts adminDeleteOrder */
export async function removeOrder(id: string): Promise<Result> {
  try {
    await assertAdmin();
  } catch {
    return { ok: false, error: EXPIRED };
  }
  let res: Result;
  try {
    res = await adminDeleteOrder(typeof id === "string" ? id : "");
  } catch {
    return { ok: false, error: DOWN };
  }
  if (!res.ok) return res;
  updateTag("shop");
  redirect("/admin/orders?deleted=1");
}
