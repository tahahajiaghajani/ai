import type { Metadata } from "next";
import Link from "next/link";
import { adminDigitalItems } from "@/lib/access";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { listRows } from "@/lib/entities";
import { faNum, money } from "@/lib/i18n";
import { picOf } from "@/lib/media";
import { partsFor } from "@/lib/parts";
import { kindLabel } from "@/components/admin/orders/words";
import { lengthFa } from "@/components/admin/digital/words";
import { Empty, NoDb, Notice, Page, Pill, PlusIcon } from "@/components/admin/ui";

export const metadata: Metadata = { title: "آثار دیجیتال" };

/**
 * Every digital work of the shop with what a member gets from it: how many parts, how long, and for how many
 * members it is open. The work itself (title, price, cover) is made and edited in «کالاها و خدمات».
 */
export default async function DigitalList() {
  await requireAdminPage();
  const add = (
    <Link href="/admin/items/new?kind=audio" className="ad-btn">
      <PlusIcon />
      افزودن اثر دیجیتال
    </Link>
  );
  if (!hasDb())
    return (
      <Page group="فروشگاه" title="آثار دیجیتال">
        <NoDb />
      </Page>
    );

  const [works, { rows, media }] = await Promise.all([adminDigitalItems(), listRows("items")]);
  const parts = await partsFor(works.map((w) => w.id));
  const coverOf = new Map(rows.map((r) => [r.id, typeof r.cover === "string" ? media[r.cover] : undefined]));
  const bare = works.filter((w) => !w.parts).length;

  return (
    <Page group="فروشگاه" title="آثار دیجیتال" actions={add}>
      {!works.length ? (
        <Empty title="هنوز اثر دیجیتالی در فروشگاه نیست." action={add}>
          اثر دیجیتال در «کالاها و خدمات» ساخته می‌شود: نوع آن را «کتاب صوتی»، «پادکست»، «کتاب دیجیتال» یا «اثر دیجیتال دیگر» بگذارید؛ سپس همین‌جا بخش‌های شنیدنی و خواندنی‌اش را می‌افزایید.
        </Empty>
      ) : (
        <>
          {bare ? (
            <div className="ad-dg-top">
              <Notice tone="warn" title={`${faNum(bare)} اثر هنوز بخشی ندارد.`}>
                عضوی که چنین اثری برایش باز شود چیزی برای شنیدن یا خواندن نمی‌یابد. اثر را باز کنید و بخش‌هایش را بیفزایید.
              </Notice>
            </div>
          ) : null}
          <table className="ad-table" role="table">
            <thead role="rowgroup">
              <tr role="row">
                <th role="columnheader" scope="col">
                  اثر
                </th>
                <th role="columnheader" scope="col">
                  نوع
                </th>
                <th role="columnheader" scope="col">
                  قیمت
                </th>
                <th role="columnheader" scope="col">
                  محتوا
                </th>
                <th role="columnheader" scope="col">
                  باز برای
                </th>
                <th role="columnheader" scope="col">
                  <span className="sr">کارها</span>
                </th>
              </tr>
            </thead>
            <tbody role="rowgroup">
              {works.map((w) => {
                const m = coverOf.get(w.id);
                const pic = m ? picOf(m) : null;
                const total = (parts.get(w.id) ?? []).reduce((sum, p) => sum + p.seconds, 0);
                const to = `/admin/digital/${w.id}`;
                return (
                  <tr key={w.id} role="row">
                    <td role="cell" className="ad-cell-main">
                      <Link href={to}>
                        <span className="ad-thumb" data-empty={pic ? undefined : ""} style={pic?.blur ? { backgroundImage: `url(${pic.blur})` } : undefined}>
                          {pic ? <img src={pic.src} srcSet={pic.srcset} sizes="2.4rem" alt="" loading="lazy" decoding="async" /> : null}
                        </span>
                        <span>
                          <b>{w.title.fa || "بی‌عنوان"}</b>
                          {w.title.en ? <small dir="auto">{w.title.en}</small> : null}
                          {w.published ? null : <small>در سایت پنهان است</small>}
                        </span>
                      </Link>
                    </td>
                    <td role="cell" data-label="نوع">
                      {kindLabel(w.kind)}
                    </td>
                    <td role="cell" data-label="قیمت">
                      <Link href={`/admin/items/${w.id}`} className="ad-link ad-dg-price" title="قیمت در «کالاها و خدمات» تعیین می‌شود">
                        {w.price == null ? "پس از بررسی" : w.price === 0 ? "رایگان" : <span className="ad-num">{money("fa", w.price)}</span>}
                      </Link>
                    </td>
                    <td role="cell" data-label="محتوا">
                      {w.parts ? (
                        <span className="ad-num">
                          {faNum(w.parts)} بخش{total ? ` · ${lengthFa(total)}` : ""}
                        </span>
                      ) : (
                        <Pill tone="accent">بی‌محتوا</Pill>
                      )}
                    </td>
                    <td role="cell" data-label="باز برای" className="ad-num">
                      {w.members ? `${faNum(w.members)} عضو` : <span className="ad-muted">—</span>}
                    </td>
                    <td role="cell" className="ad-shrink ad-end">
                      <Link href={to} className={`ad-btn ad-btn-small ${w.parts ? "ad-btn-quiet" : "ad-btn-line"}`}>
                        {w.parts ? "بخش‌ها" : "افزودن بخش"}
                      </Link>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
          <p className="ad-tools-note ad-dg-colophon">
            اثر دیجیتال تازه در{" "}
            <Link href="/admin/items" className="ad-link">
              کالاها و خدمات
            </Link>{" "}
            ساخته می‌شود: هنگام افزودن، نوع آن را یکی از گونه‌های دیجیتال (کتاب صوتی، پادکست، کتاب دیجیتال، اثر دیجیتال دیگر) بگذارید. عنوان، قیمت و جلد نیز همان‌جا ویرایش می‌شود؛ این‌جا تنها محتوای اثر است.
          </p>
        </>
      )}
    </Page>
  );
}
