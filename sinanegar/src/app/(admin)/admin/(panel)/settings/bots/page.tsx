import type { Metadata } from "next";
import Link from "next/link";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { notifyView } from "@/lib/notify";
import { BotCard, FlagRow } from "@/components/admin/settings/bots";
import { Block, NoDb, Notice, Page } from "@/components/admin/ui";

export const metadata: Metadata = { title: "ربات‌های اطلاع‌رسان" };

/**
 * A Telegram bot and a Bale bot that send each new order and each new request or message to the manager. They
 * are an extra: everything is stored in the panel whether a bot is connected or not.
 */
export default async function BotsSettings() {
  await requireAdminPage();
  if (!hasDb())
    return (
      <Page group="تنظیمات" title="ربات‌های اطلاع‌رسان">
        <NoDb />
      </Page>
    );
  const v = await notifyView();
  const any = v.telegram.on || v.bale.on;
  return (
    <Page group="تنظیمات" title="ربات‌های اطلاع‌رسان">
      <Notice title="سفارش‌ها و درخواست‌ها همیشه در همین پنل نگه داشته می‌شوند.">
        ربات تنها رونوشتی از هر سفارش، درخواست همکاری یا پیام تازه را همان دم برای شما می‌فرستد. اگر پیام‌رسان در دسترس نباشد چیزی از دست نمی‌رود: همه در{" "}
        <Link className="ad-link" href="/admin/orders">
          سفارش‌ها
        </Link>{" "}
        و{" "}
        <Link className="ad-link" href="/admin/requests">
          درخواست‌ها و پیام‌ها
        </Link>{" "}
        هست.
      </Notice>

      <div className="ad-st-bots">
        <BotCard kind="telegram" view={v.telegram} />
        <BotCard kind="bale" view={v.bale} />
      </div>

      <Block title="چه چیزهایی فرستاده شود" note={any ? undefined : "هنوز رباتی روشن نیست"}>
        <FlagRow which="orders" on={v.orders} title="سفارش‌های تازه" text="هر سفارشی که در فروشگاه ثبت می‌شود." />
        <FlagRow which="requests" on={v.requests} title="درخواست‌ها و پیام‌های تازه" text="درخواست‌های همکاری و پیام‌های صفحۀ تماس." />
      </Block>
    </Page>
  );
}
