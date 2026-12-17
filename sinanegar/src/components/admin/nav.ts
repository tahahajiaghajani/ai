import type { EntityKey } from "@/lib/schema";

/**
 * The panel's map. The side navigation is drawn from it, so a page that is built later only has to exist at its
 * address. `count` names the counter shown beside a link; `also` lists other addresses that belong to the same
 * place (an attachment of a request lives under /admin/files).
 */
export type NavLink = { href: string; label: string; count?: "orders" | "requests"; also?: string[] };
export type NavGroup = { title: string; links: NavLink[] };

export const NAV_HOME: NavLink = { href: "/admin", label: "پیشخوان" };

export const NAV: NavGroup[] = [
  {
    title: "فروشگاه",
    links: [
      { href: "/admin/items", label: "کالاها و خدمات" },
      { href: "/admin/digital", label: "آثار دیجیتال" },
      { href: "/admin/orders", label: "سفارش‌ها", count: "orders" },
    ],
  },
  {
    title: "محتوا",
    links: [
      { href: "/admin/works", label: "آثار منتشرشده" },
      { href: "/admin/posts", label: "رویدادها" },
      { href: "/admin/settings/photos", label: "قاب‌ها و عکس‌ها" },
    ],
  },
  {
    title: "مخاطبان",
    links: [
      { href: "/admin/members", label: "اعضا" },
      { href: "/admin/requests", label: "درخواست‌ها و پیام‌ها", count: "requests", also: ["/admin/files"] },
    ],
  },
  {
    title: "تنظیمات",
    links: [
      { href: "/admin/settings/contact", label: "تماس با ما" },
      { href: "/admin/settings/shop", label: "فروشگاه" },
      { href: "/admin/settings/bots", label: "ربات‌های اطلاع‌رسان" },
      { href: "/admin/settings/system", label: "وضعیت سامانه" },
    ],
  },
];

/** is `pathname` this link's page, or a page under it? (the dashboard only matches itself) */
export function isCurrent(link: NavLink, pathname: string): boolean {
  if (link.href === "/admin") return pathname === "/admin";
  return [link.href, ...(link.also ?? [])].some((h) => pathname === h || pathname.startsWith(`${h}/`));
}

/** how the three managed collections are named in the panel and where the site shows a row of each */
export const ENTITY_PLACES: Record<EntityKey, { group: string; label: string; add: string; site: string; none: string }> = {
  items: { group: "فروشگاه", label: "کالاها و خدمات", add: "افزودن کالا یا خدمت", site: "/shop", none: "هنوز کالا یا خدمتی در فروشگاه نیست." },
  works: { group: "محتوا", label: "آثار منتشرشده", add: "افزودن اثر", site: "/works", none: "هنوز اثری افزوده نشده است." },
  posts: { group: "محتوا", label: "رویدادها", add: "افزودن رویداد", site: "/events", none: "هنوز رویدادی نوشته نشده است." },
};
