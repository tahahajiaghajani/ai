import type { Metadata } from "next";
import Link from "next/link";
import { notFound } from "next/navigation";
import { adminDigitalItems, adminGrants } from "@/lib/access";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { date, faNum, money } from "@/lib/i18n";
import { adminMember } from "@/lib/members";
import { adminOrdersOf } from "@/lib/orders";
import { AccessList, type AccessRow } from "@/components/admin/members/access-list";
import { MemberForm, MemberTools } from "@/components/admin/members/member-form";
import { Total } from "@/components/admin/orders/total";
import { kindLabel, SOURCE, when } from "@/components/admin/orders/words";
import { Block, Details, Empty, NoDb, Notice, OrderPill, Page, Pill } from "@/components/admin/ui";

export const metadata: Metadata = { title: "عضو" };

type Props = { params: Promise<{ id: string }> };

/**
 * One member. First of all «آثار باز برای این عضو» — every digital work of the shop with a switch — then the
 * account itself, what can be done to it, and the member's orders.
 */
export default async function MemberPage({ params }: Props) {
  await requireAdminPage();
  const { id } = await params;
  const back = { href: "/admin/members", label: "اعضا" };
  if (!hasDb())
    return (
      <Page group="مخاطبان" back={back} title="عضو">
        <NoDb />
      </Page>
    );
  const m = await adminMember(id);
  if (!m) notFound();
  const [works, grants, orders] = await Promise.all([adminDigitalItems(), adminGrants(m.id), adminOrdersOf(m.id)]);

  const by = new Map(grants.map((g) => [g.itemId, g]));
  const rows: AccessRow[] = works.map((w) => {
    const g = by.get(w.id);
    return {
      id: w.id,
      title: w.title.fa || w.title.en,
      kind: kindLabel(w.kind),
      price: w.price == null ? "قیمت پس از بررسی" : w.price === 0 ? "رایگان" : money("fa", w.price),
      open: !!g,
      how: g ? `${SOURCE[g.source] ?? g.source} · ${date("fa", g.createdAt)}` : "",
      orderId: g?.source === "order" ? g.orderId : null,
      notes: [w.parts ? "" : "هنوز بی‌محتوا", w.published ? "" : "پنهان در فروشگاه"].filter(Boolean),
    };
  });
  const openCount = rows.filter((r) => r.open).length;
  const blocked = m.status === "blocked";

  return (
    <Page group="مخاطبان" back={back} title={<span dir="auto">{m.name}</span>} actions={blocked ? <Pill tone="accent">حساب بسته</Pill> : <Pill>فعال</Pill>}>
      <div className="ad-pp-split">
        <div className="ad-pp-main">
          <Block title="آثار باز برای این عضو" note={rows.length ? `${faNum(openCount)} از ${faNum(rows.length)} اثر باز است` : undefined}>
            {blocked ? (
              <div className="ad-pp-gap">
                <Notice tone="warn" title="حساب این عضو بسته است.">
                  تا حساب باز نشود نمی‌تواند وارد شود و چیزی بخواند یا بشنود؛ آنچه این‌جا باز می‌کنید برای روز بازشدن حساب می‌ماند.
                </Notice>
              </div>
            ) : null}
            {rows.length ? (
              <AccessList member={m.id} rows={rows} />
            ) : (
              <Empty
                title="هنوز اثر دیجیتالی در فروشگاه نیست."
                action={
                  <Link href="/admin/items/new?kind=audio" className="ad-btn ad-btn-line">
                    افزودن اثر دیجیتال
                  </Link>
                }
              >
                کتاب صوتی، پادکست، کتاب دیجیتال یا هر اثر دیجیتال دیگری که به فروشگاه بیفزایید، این‌جا با یک کلید برای این عضو باز می‌شود.
              </Empty>
            )}
          </Block>

          <Block title="سفارش‌های این عضو" note={orders.length ? `${faNum(orders.length)} سفارش` : undefined}>
            {orders.length ? (
              <ul className="ad-rows">
                {orders.map((o) => (
                  <li key={o.id}>
                    <Link href={`/admin/orders/${o.id}`}>
                      <b>
                        <span className="ad-mono">{o.code}</span>
                      </b>
                      <OrderPill status={o.status} />
                      <small>
                        <span>{date("fa", o.createdAt)}</span>
                        <span>{faNum(o.lines.length)} قلم</span>
                        <span>
                          <Total o={o} />
                        </span>
                      </small>
                    </Link>
                  </li>
                ))}
              </ul>
            ) : (
              <p className="ad-muted">این عضو هنوز سفارشی ثبت نکرده است.</p>
            )}
          </Block>
        </div>

        <aside className="ad-pp-side">
          <Block title="حساب">
            <MemberForm m={m} />
            <div className="ad-pp-gap">
              <Details
                rows={[
                  ["عضویت", when(m.createdAt)],
                  ["آخرین بازدید", m.seenAt ? when(m.seenAt) : <span className="ad-muted">هنوز وارد نشده است</span>],
                  ["زبان", m.lang === "en" ? "انگلیسی" : null],
                ]}
              />
            </div>
          </Block>
          <Block title="کارهای حساب">
            <MemberTools m={{ id: m.id, name: m.name, phone: m.phone, email: m.email, note: m.note, status: m.status }} />
          </Block>
        </aside>
      </div>
    </Page>
  );
}
