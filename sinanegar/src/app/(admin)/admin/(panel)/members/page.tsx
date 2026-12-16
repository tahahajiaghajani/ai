import type { Metadata } from "next";
import Form from "next/form";
import Link from "next/link";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { date, faNum } from "@/lib/i18n";
import { adminMembers } from "@/lib/members";
import { Flash } from "@/components/admin/client";
import { AddMember } from "@/components/admin/members/add-member";
import { str } from "@/components/admin/orders/words";
import { Block, Empty, NoDb, Page, Pill, PlusIcon, SearchIcon } from "@/components/admin/ui";

export const metadata: Metadata = { title: "اعضا" };

type Props = { searchParams: Promise<Record<string, string | string[] | undefined>> };

/** The members of the site: search, «افزودن عضو», and the door to each member's page, where works are opened. */
export default async function Members({ searchParams }: Props) {
  await requireAdminPage();
  const sp = await searchParams;
  if (!hasDb())
    return (
      <Page group="مخاطبان" title="اعضا">
        <NoDb />
      </Page>
    );

  const q = str(sp.q).trim().slice(0, 80);
  const adding = str(sp.add) === "1";
  const rows = await adminMembers(q);
  const add = (
    <Link href="/admin/members?add=1" className="ad-btn" scroll={false}>
      <PlusIcon />
      افزودن عضو
    </Link>
  );

  return (
    <Page group="مخاطبان" title="اعضا" actions={adding ? undefined : add}>
      <Flash param="deleted" text="عضو پاک شد." />
      {adding ? (
        <div className="ad-pp-add">
          <Block title="افزودن عضو" note="گذرواژه‌ای موقت ساخته و یک بار نمایش داده می‌شود">
            <AddMember />
          </Block>
        </div>
      ) : null}

      {rows.length || q ? (
        <div className="ad-tools">
          <Form action="/admin/members" className="ad-search" role="search">
            <input className="ad-input" type="search" name="q" defaultValue={q} placeholder="نام، شمارۀ همراه یا ایمیل" aria-label="جست‌وجو با نام، شمارۀ همراه یا ایمیل" enterKeyHint="search" />
            <button type="submit" className="ad-btn ad-btn-line" aria-label="جست‌وجو">
              <SearchIcon />
            </button>
          </Form>
          {q ? (
            <span className="ad-tools-note">
              {faNum(rows.length)} یافته برای «{q}» ·{" "}
              <Link href="/admin/members" className="ad-link">
                پاک‌کردن جست‌وجو
              </Link>
            </span>
          ) : rows.length >= 300 ? (
            <span className="ad-tools-note">تازه‌ترین {faNum(300)} عضو نمایش داده شده است؛ برای یافتن دیگران جست‌وجو کنید.</span>
          ) : null}
        </div>
      ) : null}

      {!rows.length ? (
        q ? (
          <Empty title={`عضوی با «${q}» پیدا نشد.`} />
        ) : (
          <Empty title="هنوز کسی عضو نشده است." action={adding ? undefined : add}>
            هر کس در سایت عضو شود این‌جا می‌آید؛ خودتان هم می‌توانید برای کسی حساب بسازید.
          </Empty>
        )
      ) : (
        <table className="ad-table" role="table">
          <thead role="rowgroup">
            <tr role="row">
              {["عضو", "شمارۀ همراه", "ایمیل", "آثار باز", "عضویت", "آخرین بازدید", "وضعیت"].map((h) => (
                <th key={h} role="columnheader" scope="col">
                  {h}
                </th>
              ))}
            </tr>
          </thead>
          <tbody role="rowgroup">
            {rows.map((m) => (
              <tr key={m.id} role="row">
                <td role="cell" className="ad-cell-main">
                  <Link href={`/admin/members/${m.id}`}>
                    <span>
                      <b dir="auto">{m.name}</b>
                      {m.note ? (
                        <small dir="auto" className="ad-pp-clamp">
                          {m.note}
                        </small>
                      ) : null}
                    </span>
                  </Link>
                </td>
                <td role="cell" data-label="شمارۀ همراه">
                  <span className="ad-mono">{m.phone}</span>
                </td>
                <td role="cell" data-label="ایمیل">
                  {m.email ? <span className="ad-mono ad-pp-wrap">{m.email}</span> : <span className="ad-muted">—</span>}
                </td>
                <td role="cell" data-label="آثار باز" className="ad-num">
                  {m.works ? faNum(m.works) : <span className="ad-muted">—</span>}
                </td>
                <td role="cell" data-label="عضویت" className="ad-num">
                  {date("fa", m.createdAt)}
                </td>
                <td role="cell" data-label="آخرین بازدید" className="ad-num">
                  {m.seenAt ? date("fa", m.seenAt) : <span className="ad-muted">—</span>}
                </td>
                <td role="cell" data-label="وضعیت" className="ad-shrink">
                  {m.status === "blocked" ? <Pill tone="accent">بسته</Pill> : <Pill>فعال</Pill>}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </Page>
  );
}
