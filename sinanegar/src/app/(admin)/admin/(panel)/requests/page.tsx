import type { Metadata } from "next";
import Form from "next/form";
import Link from "next/link";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { date, faNum } from "@/lib/i18n";
import { adminRequestCounts, adminRequests, KIND_LABELS, REQUESTS_PAGE } from "@/lib/requests";
import { REQUEST_KINDS, REQUEST_STATUSES, type RequestKind } from "@/lib/types";
import { Flash } from "@/components/admin/client";
import { str } from "@/components/admin/orders/words";
import { ClipIcon, Empty, NoDb, Page, REQUEST_STATUS, RequestPill, SearchIcon, Tabs, type TabItem } from "@/components/admin/ui";

export const metadata: Metadata = { title: "درخواست‌ها و پیام‌ها" };

type Props = { searchParams: Promise<Record<string, string | string[] | undefined>> };

const MOST = 200;

/** Collaboration requests and the messages of «تماس با ما», newest first: tabs by status, a filter by kind, a search. */
export default async function Requests({ searchParams }: Props) {
  await requireAdminPage();
  const sp = await searchParams;
  if (!hasDb())
    return (
      <Page group="مخاطبان" title="درخواست‌ها و پیام‌ها">
        <NoDb />
      </Page>
    );

  const tab = (REQUEST_STATUSES as readonly string[]).includes(str(sp.status)) ? str(sp.status) : "";
  const kind = (REQUEST_KINDS as readonly string[]).includes(str(sp.kind)) ? (str(sp.kind) as RequestKind) : "";
  const q = str(sp.q).trim().slice(0, 80);
  const here = (status: string, k: string = kind, query = q) => {
    const p = new URLSearchParams();
    if (status) p.set("status", status);
    if (k) p.set("kind", k);
    if (query) p.set("q", query);
    const s = p.toString();
    return `/admin/requests${s ? `?${s}` : ""}`;
  };

  // the kind, the search and the tabs are answered by the database over every request, not only the newest ones
  const filter = { kind, q };
  const [list, counts, all] = await Promise.all([adminRequests(tab, filter), adminRequestCounts(filter), q || kind ? adminRequestCounts() : null]);
  const rows = { length: (all ?? counts).all };
  const found = list.length >= REQUESTS_PAGE ? counts[(tab || "all") as keyof typeof counts] : list.length;
  const tabs: TabItem[] = [
    { href: here(""), label: "همه", count: counts.all, current: !tab },
    ...REQUEST_STATUSES.map((s) => ({ href: here(s), label: REQUEST_STATUS[s].label, count: counts[s], current: tab === s })),
  ];
  // only the kinds that have come in are offered (and the one being looked at)
  const kinds = REQUEST_KINDS.filter((k) => k === kind || (all ?? counts).kinds.includes(k));

  return (
    <Page group="مخاطبان" title="درخواست‌ها و پیام‌ها" tabs={<Tabs label="وضعیت" items={tabs} />}>
      <Flash param="deleted" text="پاک شد." />
      {rows.length ? (
        <div className="ad-tools">
          <Form action="/admin/requests" className="ad-pp-filter" role="search">
            {tab ? <input type="hidden" name="status" value={tab} /> : null}
            <select className="ad-input" name="kind" defaultValue={kind} aria-label="نوع">
              <option value="">همۀ انواع</option>
              {kinds.map((k) => (
                <option key={k} value={k}>
                  {KIND_LABELS[k]}
                </option>
              ))}
            </select>
            <span className="ad-search">
              <input className="ad-input" type="search" name="q" defaultValue={q} placeholder="نام، تلفن، عنوان یا شناسه" aria-label="جست‌وجو با نام، تلفن، عنوان یا شناسه" enterKeyHint="search" />
              <button type="submit" className="ad-btn ad-btn-line" aria-label="نمایش">
                <SearchIcon />
              </button>
            </span>
          </Form>
          {q || kind ? (
            <span className="ad-tools-note">
              {faNum(found as number)} یافته{kind ? ` در «${KIND_LABELS[kind]}»` : ""}
              {q ? ` برای «${q}»` : ""} ·{" "}
              <Link href={here(tab, "", "")} className="ad-link">
                نمایش همه
              </Link>
            </span>
          ) : null}
        </div>
      ) : null}

      {!rows.length ? (
        <Empty title="هنوز درخواست یا پیامی نرسیده است.">درخواست‌های همکاری و پیام‌های صفحۀ «تماس با ما» همین‌جا می‌آید.</Empty>
      ) : !list.length ? (
        <Empty title={q ? `چیزی با «${q}» پیدا نشد.` : "با این گزینش چیزی نیست."} />
      ) : (
        <>
          <table className="ad-table" role="table">
            <thead role="rowgroup">
              <tr role="row">
                {["فرستنده و عنوان", "نوع", "شناسه", "تاریخ", "وضعیت"].map((h) => (
                  <th key={h} role="columnheader" scope="col">
                    {h}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody role="rowgroup">
              {list.slice(0, MOST).map((r) => (
                <tr key={r.id} role="row" data-new={r.status === "new" ? "" : undefined}>
                  <td role="cell" className="ad-cell-main">
                    <Link href={`/admin/requests/${r.id}`}>
                      <span>
                        <b dir="auto">
                          {r.name}
                          {r.org ? <span className="ad-muted"> · {r.org}</span> : null}
                        </b>
                        <small dir="auto" className="ad-pp-clamp">
                          {r.subject || r.message.replace(/\s+/g, " ").slice(0, 140)}
                        </small>
                      </span>
                    </Link>
                  </td>
                  <td role="cell" data-label="نوع">
                    <span className="ad-pp-marks">
                      {KIND_LABELS[r.kind] ?? r.kind}
                      {r.file ? (
                        <span className="ad-pp-clip" title="پیوست دارد">
                          <ClipIcon />
                          <span className="sr">پیوست دارد</span>
                        </span>
                      ) : null}
                    </span>
                  </td>
                  <td role="cell" data-label="شناسه">
                    <span className="ad-mono">{r.code}</span>
                  </td>
                  <td role="cell" data-label="تاریخ" className="ad-num">
                    {date("fa", r.createdAt)}
                  </td>
                  <td role="cell" data-label="وضعیت" className="ad-shrink">
                    <RequestPill status={r.status} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          {list.length > MOST ? <p className="ad-tools-note">تنها {faNum(MOST)} ردیف نخست نمایش داده شد؛ برای یافتن بقیه جست‌وجو کنید.</p> : null}
        </>
      )}
    </Page>
  );
}
