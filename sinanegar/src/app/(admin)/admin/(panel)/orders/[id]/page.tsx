import type { Metadata } from "next";
import Link from "next/link";
import { notFound } from "next/navigation";
import { adminGrants } from "@/lib/access";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { faNum, money } from "@/lib/i18n";
import { adminMember } from "@/lib/members";
import { adminOrder } from "@/lib/orders";
import { isDigital } from "@/lib/types";
import { DeleteOrder } from "@/components/admin/orders/delete-order";
import { OpenWorks, OrderForm } from "@/components/admin/orders/order-forms";
import { LinePrice } from "@/components/admin/orders/total";
import { kindLabel, when } from "@/components/admin/orders/words";
import { Block, Details, NoDb, Notice, OrderPill, Page, Pill } from "@/components/admin/ui";

export const metadata: Metadata = { title: "سفارش" };

type Props = { params: Promise<{ id: string }> };

/** One order: what was ordered, by whom, where to; its status, the manager's note, and the opening of its digital works. */
export default async function OrderPage({ params }: Props) {
  await requireAdminPage();
  const { id } = await params;
  const back = { href: "/admin/orders", label: "سفارش‌ها" };
  if (!hasDb())
    return (
      <Page group="فروشگاه" back={back} title="سفارش">
        <NoDb />
      </Page>
    );
  const o = await adminOrder(id);
  if (!o) notFound();

  const digital = o.lines.filter((x) => isDigital(x.kind));
  const [member, grants] = o.memberId ? await Promise.all([adminMember(o.memberId), adminGrants(o.memberId)]) : [null, []];
  const open = new Set(grants.map((g) => g.itemId));
  const closed = digital.filter((x) => !open.has(x.id)).length;

  return (
    <Page
      group="فروشگاه"
      back={back}
      title={
        <>
          سفارش <span className="ad-mono">{o.code}</span>
        </>
      }
      actions={<OrderPill status={o.status} />}
    >
      <div className="ad-pp-split">
        <div className="ad-pp-main">
          <Block title="اقلام سفارش" note={`${faNum(o.lines.length)} قلم`}>
            <table className="ad-table" role="table">
              <thead role="rowgroup">
                <tr role="row">
                  {["عنوان", "نوع", "تعداد", "قیمت واحد", "جمع"].map((h) => (
                    <th key={h} role="columnheader" scope="col">
                      {h}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody role="rowgroup">
                {o.lines.map((x, i) => (
                  <tr key={`${x.id}-${i}`} role="row">
                    <td role="cell" className="ad-cell-main">
                      <div>
                        <span>
                          <b>{x.title.fa || x.title.en}</b>
                          {isDigital(x.kind) ? (
                            <small className="ad-pp-marks">
                              <Pill tone="line">دیجیتال</Pill>
                              {member ? open.has(x.id) ? <Pill tone="ink">باز برای عضو</Pill> : <Pill tone="accent">هنوز بسته</Pill> : null}
                            </small>
                          ) : null}
                        </span>
                      </div>
                    </td>
                    <td role="cell" data-label="نوع">
                      {kindLabel(x.kind)}
                    </td>
                    <td role="cell" data-label="تعداد" className="ad-num">
                      {faNum(x.qty)}
                    </td>
                    <td role="cell" data-label="قیمت واحد">
                      <span>
                        <LinePrice line={x} />
                      </span>
                    </td>
                    <td role="cell" data-label="جمع">
                      <span>
                        <LinePrice line={x} sum />
                      </span>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
            <ul className="ad-leaders ad-pp-sums">
              <li>
                <div>
                  <span>جمع اقلام قیمت‌دار</span>
                  <i aria-hidden="true" />
                  <b>{money("fa", o.total)}</b>
                </div>
              </li>
              {o.quoted ? (
                <li>
                  <div>
                    <span>قیمت پس از بررسی اعلام می‌شود</span>
                    <i aria-hidden="true" />
                    <b>{faNum(o.quoted)} قلم</b>
                  </div>
                </li>
              ) : null}
            </ul>
          </Block>

          {digital.length ? (
            <Block title="آثار دیجیتال این سفارش" note={`${faNum(digital.length)} اثر`}>
              {!o.memberId || !member ? (
                <Notice tone="warn" title="این سفارش به حساب هیچ عضوی بسته نیست.">
                  اثر دیجیتال تنها برای عضو باز می‌شود. اگر سفارش‌دهنده عضو است، اثر را از{" "}
                  <Link className="ad-link" href={`/admin/members?q=${encodeURIComponent(o.phone)}`}>
                    صفحۀ خودِ او
                  </Link>{" "}
                  باز کنید؛ وگرنه نخست برایش حسابی بسازید.
                </Notice>
              ) : o.status === "cancelled" && closed > 0 ? (
                <Notice title="این سفارش لغو شده است.">تا سفارش لغوشده است، آثار دیجیتال آن از این‌جا باز نمی‌شود.</Notice>
              ) : (
                <OpenWorks id={o.id} closed={closed} member={member.name} />
              )}
            </Block>
          ) : null}
        </div>

        <aside className="ad-pp-side">
          <Block title="سفارش‌دهنده">
            <Details
              rows={[
                ["نام", <span dir="auto">{o.name}</span>],
                [
                  "تلفن",
                  <a className="ad-link ad-mono" href={`tel:${o.phone}`}>
                    {o.phone}
                  </a>,
                ],
                [
                  "ایمیل",
                  o.email ? (
                    <a className="ad-link ad-mono" href={`mailto:${o.email}`}>
                      {o.email}
                    </a>
                  ) : null,
                ],
                [
                  "عضو سایت",
                  member ? (
                    <Link className="ad-link" href={`/admin/members/${member.id}`}>
                      {member.name}
                    </Link>
                  ) : (
                    <span className="ad-muted">مهمان (بدون عضویت)</span>
                  ),
                ],
                ["نشانی", o.address ? <span dir="auto">{o.address}</span> : null],
                ["کد پستی", o.postal ? <span className="ad-mono">{o.postal}</span> : null],
                ["توضیح مشتری", o.note ? <span dir="auto">{o.note}</span> : null],
                ["زبان", o.lang === "en" ? "انگلیسی" : null],
                ["ثبت", when(o.createdAt)],
                ["آخرین تغییر", o.updatedAt !== o.createdAt ? when(o.updatedAt) : null],
              ]}
            />
          </Block>
          <Block title="وضعیت و یادداشت">
            <OrderForm id={o.id} status={o.status} note={o.adminNote} />
          </Block>
          <DeleteOrder id={o.id} status={o.status} />
        </aside>
      </div>
    </Page>
  );
}
