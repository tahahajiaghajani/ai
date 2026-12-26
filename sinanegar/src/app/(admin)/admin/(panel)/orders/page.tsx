import type { Metadata } from "next";
import Form from "next/form";
import Link from "next/link";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { date, faNum } from "@/lib/i18n";
import { adminOrderCounts, adminOrders, ORDERS_PAGE } from "@/lib/orders";
import { isDigital, ORDER_STATUSES } from "@/lib/types";
import { Flash } from "@/components/admin/client";
import { Total } from "@/components/admin/orders/total";
import { str } from "@/components/admin/orders/words";
import { Empty, NoDb, ORDER_STATUS, OrderPill, Page, Pill, SearchIcon, Tabs, type TabItem } from "@/components/admin/ui";

export const metadata: Metadata = { title: "سفارش‌ها" };

type Props = { searchParams: Promise<Record<string, string | string[] | undefined>> };

const MOST = 200;

/** Every registered order, newest first: tabs by status, search by code, phone or name. */
export default async function Orders({ searchParams }: Props) {
  await requireAdminPage();
  const sp = await searchParams;
  if (!hasDb())
    return (
      <Page group="فروشگاه" title="سفارش‌ها">
        <NoDb />
      </Page>
    );

  const tab = (ORDER_STATUSES as readonly string[]).includes(str(sp.status)) ? str(sp.status) : "";
  const q = str(sp.q).trim().slice(0, 80);
  const here = (status: string, query = q) => {
    const p = new URLSearchParams();
    if (status) p.set("status", status);
    if (query) p.set("q", query);
    const s = p.toString();
    return `/admin/orders${s ? `?${s}` : ""}`;
  };

  // the search and the tabs are answered by the database over every order, not only the newest ones
  const [list, counts, all] = await Promise.all([adminOrders(tab, q), adminOrderCounts(q), q ? adminOrderCounts() : null]);
  const rows = { length: (all ?? counts).all };
  const found = list.length >= ORDERS_PAGE ? counts[(tab || "all") as keyof typeof counts] : list.length;
  const tabs: TabItem[] = [
    { href: here(""), label: "همه", count: counts.all, current: !tab },
    ...ORDER_STATUSES.map((s) => ({ href: here(s), label: ORDER_STATUS[s].label, count: counts[s], current: tab === s })),
  ];

  return (
    <Page group="فروشگاه" title="سفارش‌ها" tabs={<Tabs label="وضعیت سفارش" items={tabs} />}>
      <Flash param="deleted" text="سفارش پاک شد." />
      {rows.length ? (
        <div className="ad-tools">
          <Form action="/admin/orders" className="ad-search" role="search">
            {tab ? <input type="hidden" name="status" value={tab} /> : null}
            <input className="ad-input" type="search" name="q" defaultValue={q} placeholder="شناسۀ سفارش، تلفن یا نام" aria-label="جست‌وجو با شناسۀ سفارش، تلفن یا نام" enterKeyHint="search" />
            <button type="submit" className="ad-btn ad-btn-line" aria-label="جست‌وجو">
              <SearchIcon />
            </button>
          </Form>
          {q ? (
            <span className="ad-tools-note">
              {faNum(found)} یافته برای «{q}» ·{" "}
              <Link href={here(tab, "")} className="ad-link">
                پاک‌کردن جست‌وجو
              </Link>
            </span>
          ) : null}
        </div>
      ) : null}

      {!rows.length ? (
        <Empty title="هنوز سفارشی نرسیده است.">هر سفارشی که در فروشگاه ثبت شود، همین‌جا می‌آید.</Empty>
      ) : !list.length ? (
        <Empty title={q ? `سفارشی با «${q}» پیدا نشد.` : `سفارشی با وضعیت «${ORDER_STATUS[tab as keyof typeof ORDER_STATUS].label}» نیست.`} />
      ) : (
        <>
          <table className="ad-table" role="table">
            <thead role="rowgroup">
              <tr role="row">
                {["سفارش", "تاریخ", "تلفن", "اقلام", "جمع", "وضعیت"].map((h) => (
                  <th key={h} role="columnheader" scope="col">
                    {h}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody role="rowgroup">
              {list.slice(0, MOST).map((o) => (
                <tr key={o.id} role="row">
                  <td role="cell" className="ad-cell-main">
                    <Link href={`/admin/orders/${o.id}`}>
                      <span>
                        <b>
                          <span className="ad-mono">{o.code}</span>
                        </b>
                        <small dir="auto">{o.name}</small>
                      </span>
                    </Link>
                  </td>
                  <td role="cell" data-label="تاریخ" className="ad-num">
                    {date("fa", o.createdAt)}
                  </td>
                  <td role="cell" data-label="تلفن">
                    <span className="ad-mono">{o.phone}</span>
                  </td>
                  <td role="cell" data-label="اقلام">
                    <span className="ad-pp-marks">
                      <span className="ad-num">{faNum(o.lines.length)}</span>
                      {o.lines.some((x) => isDigital(x.kind)) ? <Pill tone="line">دیجیتال</Pill> : null}
                      {o.memberId ? <Pill>عضو</Pill> : null}
                    </span>
                  </td>
                  <td role="cell" data-label="جمع">
                    <span>
                      <Total o={o} />
                    </span>
                  </td>
                  <td role="cell" data-label="وضعیت" className="ad-shrink">
                    <OrderPill status={o.status} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          {list.length > MOST ? <p className="ad-tools-note">تنها {faNum(MOST)} سفارش نخست نمایش داده شد؛ برای یافتن بقیه جست‌وجو کنید.</p> : null}
        </>
      )}
    </Page>
  );
}
