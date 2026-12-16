"use server";

import { refresh, updateTag } from "next/cache";
import { adminOpenOrder } from "@/lib/access";
import { assertAdmin } from "@/lib/admin-auth";
import { setOrderNote, setOrderStatus } from "@/lib/orders";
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
