import type { ReactNode } from "react";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { adminOrders } from "@/lib/orders";
import { adminRequests } from "@/lib/requests";
import { Shell, type Counts } from "@/components/admin/shell";

/**
 * How many new orders and new requests wait (the small counters of the navigation). The library has no count of
 * its own, so the «new» lists are read and counted. A database that is missing or down must not take the frame
 * with it: the counters are then simply absent and each page says what is wrong.
 */
async function waiting(): Promise<Counts> {
  if (!hasDb()) return { orders: 0, requests: 0 };
  try {
    const [orders, requests] = await Promise.all([adminOrders("new"), adminRequests("new")]);
    return { orders: orders.length, requests: requests.length };
  } catch {
    return { orders: 0, requests: 0 };
  }
}

/** Every page of the panel except the sign-in page lives in this group and is drawn inside the shell. */
export default async function PanelLayout({ children }: { children: ReactNode }) {
  await requireAdminPage();
  return <Shell counts={await waiting()}>{children}</Shell>;
}
