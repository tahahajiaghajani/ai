import type { Metadata } from "next";
import Link from "next/link";
import { Suspense } from "react";
import { requireAdminPage } from "@/lib/admin-auth";
import { channels } from "@/lib/contact";
import { hasDb, pendingMigrations } from "@/lib/db";
import { listRows, type AdminRow } from "@/lib/entities";
import { env } from "@/lib/env";
import { date, faNum, money } from "@/lib/i18n";
import { adminMemberCount } from "@/lib/members";
import { notifyView } from "@/lib/notify";
import { adminOrders } from "@/lib/orders";
import { KIND_LABELS, adminRequests } from "@/lib/requests";
import { ITEM_KIND_LABELS } from "@/lib/schema";
import { readSetting } from "@/lib/settings";
import { vaultHealth } from "@/lib/vault";
import { Block, ChevronIcon, Empty, NoDb, OrderPill, Page, RequestPill } from "@/components/admin/ui";

export const metadata: Metadata = { title: "پیشخوان" };

type Step = { href: string; title: string; text: string };

/**
 * What is still missing before the site is fully set up — only the open points, each with its page. It asks the
 * settings, the migrations and the vault (which may be a store on another host), so it arrives after the numbers.
 */
async function FirstSteps({ noItems }: { noItems: boolean }) {
  // a probe that fails says nothing (its page will): the list is advice and must never take the dashboard down
  const quiet = <T,>(p: Promise<T>) => p.catch(() => null);
  const [contact, notify, pending, vault] = await Promise.all([quiet(readSetting("contact")), quiet(notifyView()), quiet(pendingMigrations()), quiet(vaultHealth())]);
  const steps: Step[] = [];
  if (contact && !channels(contact, "fa").length) steps.push({ href: "/admin/settings/contact", title: "راه‌های تماس را بنویسید", text: "نشانی، تلفن و شبکه‌های اجتماعی هنوز خالی‌اند و در سایت جایی برایشان نیست." });
  if (noItems) steps.push({ href: "/admin/items/new", title: "نخستین کالا یا خدمت را بیفزایید", text: "فروشگاه سایت هنوز خالی است." });
  if (notify && !notify.telegram.connected && !notify.bale.connected) steps.push({ href: "/admin/settings/bots", title: "یک ربات اطلاع‌رسان وصل کنید", text: "تا هر سفارش و درخواست تازه در تلگرام یا بله به دستتان برسد." });
  if (pending?.length) steps.push({ href: "/admin/settings/system", title: "ساختار پایگاه‌داده به‌روز نیست", text: `${faNum(pending.length)} تغییر هنوز اجرا نشده است.` });
  if (vault && !vault.ok) steps.push({ href: "/admin/settings/system", title: "مخزن پرونده‌های دیجیتال پاسخ نمی‌دهد", text: vault.detail });
  // with no APP_SECRET the signing key falls back to the admin password (lib/env.ts): the two are then the same
  if (env.appSecret === env.adminPassword) steps.push({ href: "/admin/settings/system", title: "کلید APP_SECRET را تعیین کنید", text: "اکنون نشست اعضا و توکن ربات‌ها به گذرواژۀ مدیریت بسته است؛ با عوض‌شدن گذرواژه همه از کار می‌افتند." });
  if (!steps.length) return null;
  return (
    <Block title="گام‌های نخست" note={`${faNum(steps.length)} کار مانده`}>
      <ol className="ad-steps">
        {steps.map((s) => (
          <li key={s.title}>
            <Link href={s.href}>
              <b>{s.title}</b>
              <ChevronIcon />
              <small>{s.text}</small>
            </Link>
          </li>
        ))}
      </ol>
    </Block>
  );
}

export default async function Dashboard() {
  await requireAdminPage();
  if (!hasDb())
    return (
      <Page title="پیشخوان">
        <NoDb />
      </Page>
    );

  const [newOrders, orders, newRequests, requests, members, items, works, posts] = await Promise.all([adminOrders("new"), adminOrders(), adminRequests("new"), adminRequests(), adminMemberCount(), listRows("items"), listRows("works"), listRows("posts")]);
  const messages = newRequests.filter((r) => r.kind === "message").length;
  const shown = (rows: AdminRow[]) => rows.filter((r) => r.published === true).length;
  const perKind = ITEM_KIND_LABELS.map(([kind, label]) => ({ kind, label, n: items.rows.filter((r) => r.kind === kind).length }));
  // the library reads at most 500 orders (and requests) at a time, so a full page is «500 or more»
  const count = (n: number) => (n >= 500 ? `${faNum(n)}+` : faNum(n));

  return (
    <Page title="پیشخوان">
      <div className="ad-stats">
        <Link href="/admin/orders?status=new" className="ad-stat" data-hot={newOrders.length ? "" : undefined}>
          <b>{count(newOrders.length)}</b>
          <span>سفارش تازه</span>
          <small>{count(orders.length)} سفارش در کل</small>
        </Link>
        <Link href="/admin/requests?status=new" className="ad-stat" data-hot={newRequests.length ? "" : undefined}>
          <b>{count(newRequests.length)}</b>
          <span>درخواست و پیام تازه</span>
          <small>
            {faNum(newRequests.length - messages)} درخواست همکاری · {faNum(messages)} پیام تماس
          </small>
        </Link>
        <Link href="/admin/members" className="ad-stat">
          <b>{faNum(members)}</b>
          <span>عضو</span>
          <small>کتابخانۀ اعضا</small>
        </Link>
        <Link href="/admin/items" className="ad-stat">
          <b>{faNum(items.rows.length)}</b>
          <span>کالا و خدمت</span>
          <small>{faNum(shown(items.rows))} در سایت</small>
        </Link>
      </div>

      <div className="ad-cols">
        <div>
          <Block title="تازه‌ترین سفارش‌ها" more={{ href: "/admin/orders", label: "همۀ سفارش‌ها" }}>
            {orders.length ? (
              <ul className="ad-rows">
                {orders.slice(0, 5).map((o) => (
                  <li key={o.id}>
                    <Link href={`/admin/orders/${o.id}`}>
                      <b>{o.name}</b>
                      <OrderPill status={o.status} />
                      <small>
                        <span className="ad-mono">{o.code}</span>
                        <span>{date("fa", o.createdAt)}</span>
                        <span>
                          {faNum(o.lines.reduce((n, l) => n + l.qty, 0))} قلم
                          {o.total > 0 ? ` · ${money("fa", o.total)}` : ""}
                        </span>
                      </small>
                    </Link>
                  </li>
                ))}
              </ul>
            ) : (
              <Empty title="هنوز سفارشی نرسیده است." />
            )}
          </Block>

          <Block title="تازه‌ترین درخواست‌ها و پیام‌ها" more={{ href: "/admin/requests", label: "همه" }}>
            {requests.length ? (
              <ul className="ad-rows">
                {requests.slice(0, 5).map((r) => (
                  <li key={r.id}>
                    <Link href={`/admin/requests/${r.id}`}>
                      <b>{r.subject || r.name}</b>
                      <RequestPill status={r.status} />
                      <small>
                        <span>{KIND_LABELS[r.kind] ?? r.kind}</span>
                        {r.subject ? <span>{r.name}</span> : null}
                        <span>{date("fa", r.createdAt)}</span>
                      </small>
                    </Link>
                  </li>
                ))}
              </ul>
            ) : (
              <Empty title="هنوز درخواست یا پیامی نرسیده است." />
            )}
          </Block>
        </div>

        <div>
          <Suspense fallback={null}>
            <FirstSteps noItems={items.rows.length === 0} />
          </Suspense>

          <Block title="فروشگاه" more={{ href: "/admin/items", label: "کالاها و خدمات" }}>
            <ul className="ad-leaders">
              {perKind.map((k) => (
                <li key={k.kind}>
                  <Link href={`/admin/items?kind=${k.kind}`}>
                    <span>{k.label}</span>
                    <i aria-hidden="true" />
                    <b>{faNum(k.n)}</b>
                  </Link>
                </li>
              ))}
            </ul>
          </Block>

          <Block title="محتوا">
            <ul className="ad-leaders">
              <li>
                <Link href="/admin/works">
                  <span>آثار منتشرشده</span>
                  <i aria-hidden="true" />
                  <b>{faNum(works.rows.length)}</b>
                </Link>
              </li>
              <li>
                <Link href="/admin/posts">
                  <span>رویدادها</span>
                  <i aria-hidden="true" />
                  <b>{faNum(posts.rows.length)}</b>
                </Link>
              </li>
            </ul>
          </Block>
        </div>
      </div>
    </Page>
  );
}
