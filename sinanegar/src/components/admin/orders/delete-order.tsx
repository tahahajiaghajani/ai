"use client";

import { removeOrder } from "@/app/actions/admin-orders";
import { ConfirmButton } from "@/components/admin/client";
import { TrashIcon } from "@/components/admin/ui";
import type { OrderStatus } from "@/lib/types";

/** For spam and test orders: what happens to the stock and to the works it opened depends on how far it went (lib/orders.ts). */
export function DeleteOrder({ id, status }: { id: string; status: OrderStatus }) {
  const early = status === "new" || status === "confirmed" || status === "processing";
  return (
    <div className="ad-pp-foot">
      <span className="ad-spacer" />
      <ConfirmButton
        label={
          <>
            <TrashIcon />
            پاک‌کردن سفارش
          </>
        }
        title="این سفارش پاک شود؟"
        text={
          early
            ? "سفارش برای همیشه پاک می‌شود؛ موجودی شمرده‌شدۀ آن به فروشگاه برمی‌گردد و اثرهای دیجیتالی که با آن باز شده بود، از کتابخانۀ عضو برداشته می‌شود."
            : status === "cancelled"
              ? "این سفارش لغو شده است و تنها خودِ آن برای همیشه پاک می‌شود."
              : "سفارش برای همیشه پاک می‌شود؛ چون فرستاده یا انجام شده است، موجودی برنمی‌گردد و اثرهای باز‌شده در کتابخانۀ عضو می‌مانند."
        }
        confirm="پاک شود"
        action={() => removeOrder(id)}
      />
    </div>
  );
}
