import type { Metadata } from "next";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { readSetting } from "@/lib/settings";
import { ShopForm } from "@/components/admin/settings/shop-form";
import { NoDb, OutIcon, Page } from "@/components/admin/ui";

export const metadata: Metadata = { title: "تنظیمات فروشگاه" };

/** Whether the shop takes orders, and the sentence it shows while it does not. */
export default async function ShopSettingsPage() {
  await requireAdminPage();
  if (!hasDb())
    return (
      <Page group="تنظیمات" title="فروشگاه" narrow>
        <NoDb />
      </Page>
    );
  const shop = await readSetting("shop");
  return (
    <Page
      group="تنظیمات"
      title="فروشگاه"
      narrow
      actions={
        <a className="ad-btn ad-btn-line" href="/shop" target="_blank" rel="noopener">
          <OutIcon />
          فروشگاه در سایت
        </a>
      }
    >
      <ShopForm initial={shop} />
    </Page>
  );
}
