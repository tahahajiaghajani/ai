import type { Metadata } from "next";
import Form from "next/form";
import Link from "next/link";
import { notFound } from "next/navigation";
import { Suspense } from "react";
import { adminHolders } from "@/lib/access";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { getRow } from "@/lib/entities";
import { date, faNum, money } from "@/lib/i18n";
import { isUuid, picOf } from "@/lib/media";
import { adminMembers } from "@/lib/members";
import { adminParts } from "@/lib/parts";
import { isDigital } from "@/lib/types";
import { vaultHealth, vaultKind, vaultLimit } from "@/lib/vault";
import { Adder, type Way } from "@/components/admin/digital/adder";
import { AccessButton } from "@/components/admin/digital/holders";
import { PartsList } from "@/components/admin/digital/parts";
import { lengthFa, sizeFa, type PartRow } from "@/components/admin/digital/words";
import { kindLabel, SOURCE } from "@/components/admin/orders/words";
import { Block, Empty, NoDb, OutIcon, Page, Pill, SearchIcon } from "@/components/admin/ui";

export const metadata: Metadata = { title: "محتوای اثر دیجیتال" };

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

const str = (v: unknown) => (typeof v === "string" ? v : "");
const STORE: Record<string, string> = { local: "در خودِ سایت", supabase: "در Supabase Storage", s3: "در مخزن S3" };

/** where the files are kept and whether that store answers */
async function Vault() {
  const v = await vaultHealth().catch(() => null);
  if (!v) return <p className="ad-dg-vault">وضعیت مخزن پرونده‌ها خوانده نشد.</p>;
  return (
    <p className="ad-dg-vault" data-bad={v.ok ? undefined : ""}>
      <b>{v.ok ? "مخزن پاسخ می‌دهد." : "مخزن پاسخ نمی‌دهد."}</b> پرونده‌های بارگذاری‌شده {STORE[v.kind] ?? ""} نگه‌داری می‌شوند{v.kind === "local" || !v.ok ? `، ${v.detail}` : ""}؛ هر پرونده تا {sizeFa(v.limit)}.{" "}
      {v.kind === "local" ? "برای پرونده‌های بزرگ‌تر، پیوند مستقیم بنویسید یا مخزنی بیرونی وصل کنید. " : null}
      <Link href="/admin/settings/system" className="ad-link">
        وضعیت سامانه
      </Link>
    </p>
  );
}

/**
 * The contents of one digital work: its parts in order, the three ways of adding one, where the files are
 * kept, and the members the work is open for.
 */
export default async function DigitalWork({ params, searchParams }: Props) {
  await requireAdminPage();
  const { id } = await params;
  const sp = await searchParams;
  const back = { href: "/admin/digital", label: "آثار دیجیتال" };
  if (!hasDb())
    return (
      <Page group="فروشگاه" back={back} title="محتوای اثر">
        <NoDb />
      </Page>
    );

  const found = isUuid(id) ? await getRow("items", id) : null;
  if (!found || !isDigital(String(found.row.kind))) notFound();
  const { row, media } = found;
  const [list, holders] = await Promise.all([adminParts(id), adminHolders(id)]);
  const q = str(sp.m).trim().slice(0, 60);
  const matches = q ? (await adminMembers(q)).slice(0, 8) : [];

  const here = `/admin/digital/${id}`;
  const title = str(row.title_fa) || "بی‌عنوان";
  const m = media[str(row.cover)];
  const pic = m ? picOf(m) : null;
  const price = row.price === null || row.price === undefined ? null : Number(row.price);
  const published = row.published === true;
  const parts: PartRow[] = list.map((p) => ({ id: p.id, kind: p.kind, source: p.source, title_fa: p.title.fa, title_en: p.title.en, url: p.url, body_fa: p.body.fa, body_en: p.body.en, name: p.name, size: p.size, seconds: p.seconds, sample: p.sample }));
  const total = parts.reduce((sum, p) => sum + p.seconds, 0);
  const samples = parts.filter((p) => p.sample).length;
  const way: Way = sp.add === "link" || sp.add === "text" ? sp.add : "upload";
  const editing = parts.some((p) => p.id === sp.edit) ? str(sp.edit) : "";
  const holding = new Set(holders.map((h) => h.id));
  const limit = vaultLimit();

  return (
    <Page
      group="فروشگاه"
      back={back}
      title={title}
      actions={
        <>
          {published ? null : <Pill tone="muted">در سایت پنهان است</Pill>}
          <Link href={`/admin/items/${id}`} className="ad-btn ad-btn-line">
            ویرایش اثر و قیمت
          </Link>
          {published ? (
            <a href={`/shop/${str(row.slug)}`} target="_blank" rel="noopener" className="ad-btn ad-btn-line">
              دیدن در سایت
              <OutIcon />
            </a>
          ) : null}
        </>
      }
    >
      <div className="ad-dg-sum">
        <span className="ad-thumb" data-empty={pic ? undefined : ""} style={pic?.blur ? { backgroundImage: `url(${pic.blur})` } : undefined}>
          {pic ? <img src={pic.src} srcSet={pic.srcset} sizes="2.4rem" alt="" decoding="async" /> : null}
        </span>
        <dl>
          <div>
            <dt>نوع</dt>
            <dd>{kindLabel(str(row.kind))}</dd>
          </div>
          <div>
            <dt>قیمت</dt>
            <dd>
              <Link href={`/admin/items/${id}`} className="ad-link" title="قیمت در «کالاها و خدمات» تعیین می‌شود">
                {price === null ? "پس از بررسی" : price === 0 ? "رایگان" : <span className="ad-num">{money("fa", price)}</span>}
              </Link>
            </dd>
          </div>
          <div>
            <dt>محتوا</dt>
            <dd className="ad-num">{parts.length ? `${faNum(parts.length)} بخش${total ? ` · ${lengthFa(total)}` : ""}` : "هنوز بی‌محتوا"}</dd>
          </div>
          <div>
            <dt>نمونه</dt>
            <dd className="ad-num">{samples ? `${faNum(samples)} بخش برای همه باز است` : "هیچ بخشی"}</dd>
          </div>
        </dl>
      </div>

      <div className="ad-pp-split">
        <div className="ad-pp-main">
          <Block title="بخش‌ها" note={parts.length ? `به ترتیبی که عضو می‌بیند` : undefined}>
            {parts.length ? (
              <PartsList itemId={id} parts={parts} limit={limit} editing={editing} />
            ) : (
              <Empty title="این اثر هنوز بخشی ندارد.">عضوی که این اثر برایش باز شود چیزی برای شنیدن یا خواندن نمی‌یابد. نخستین بخش را از همین پایین بیفزایید: پرونده‌ای بارگذاری کنید، پیوند مستقیم بدهید یا متنی بنویسید.</Empty>
            )}
          </Block>

          <div id="add" className="ad-dg-anchor">
            <Block title="افزودن بخش">
              <Adder itemId={id} limit={limit} initial={way} />
            </Block>
          </div>
        </div>

        <aside className="ad-pp-side">
          <div id="holders" className="ad-dg-anchor">
            <Block title="این اثر برای چه کسانی باز است" note={holders.length ? `${faNum(holders.length)} عضو` : undefined}>
              {price === 0 ? <p className="ad-hint ad-dg-gap">این اثر رایگان است: هر عضو خودش آن را به کتابخانه‌اش می‌افزاید.</p> : null}
              {holders.length ? (
                <ul className="ad-dg-holders">
                  {holders.map((h) => (
                    <li key={h.id}>
                      <Link href={`/admin/members/${h.id}`}>
                        <b dir="auto">{h.name}</b>
                        <small>
                          <span className="ad-mono">{h.phone}</span>
                          <span>
                            {SOURCE[h.source] ?? h.source} · {date("fa", h.createdAt)}
                          </span>
                        </small>
                      </Link>
                      <AccessButton member={h.id} item={id} open={false} name={h.name} />
                    </li>
                  ))}
                </ul>
              ) : (
                <p className="ad-muted">هنوز برای هیچ عضوی باز نشده است.</p>
              )}

              <div className="ad-dg-find">
                <h3 id="find-h">بازکردن برای یک عضو</h3>
                <Form action={here} scroll={false} className="ad-search" role="search" aria-labelledby="find-h">
                  <input className="ad-input" type="search" name="m" defaultValue={q} placeholder="شمارۀ همراه یا نام" aria-label="یافتن عضو با شمارۀ همراه یا نام" maxLength={60} enterKeyHint="search" autoComplete="off" />
                  <button type="submit" className="ad-btn ad-btn-line" aria-label="یافتن عضو">
                    <SearchIcon />
                  </button>
                </Form>
                {q ? (
                  matches.length ? (
                    <ul className="ad-dg-holders" aria-label={`یافته‌ها برای «${q}»`}>
                      {matches.map((mm) => (
                        <li key={mm.id}>
                          <Link href={`/admin/members/${mm.id}`}>
                            <b dir="auto">{mm.name}</b>
                            <small>
                              <span className="ad-mono">{mm.phone}</span>
                              {mm.status === "blocked" ? <span>حساب بسته</span> : null}
                            </small>
                          </Link>
                          {holding.has(mm.id) ? <Pill tone="ink">باز است</Pill> : <AccessButton member={mm.id} item={id} open name={mm.name} />}
                        </li>
                      ))}
                    </ul>
                  ) : (
                    <p className="ad-hint" role="status">
                      عضوی با «{q}» پیدا نشد.{" "}
                      <Link href="/admin/members?add=1" className="ad-link">
                        افزودن عضو
                      </Link>
                    </p>
                  )
                ) : (
                  <p className="ad-hint">عضو را بیابید و اثر را با یک دکمه برایش باز کنید. آثار دیجیتال یک سفارش را از صفحۀ خودِ سفارش نیز می‌توان باز کرد.</p>
                )}
              </div>
            </Block>
          </div>

          <Block title="نگه‌داری پرونده‌ها">
            {/* the site's own store answers at once; an outside one is asked apart, so it never holds the page */}
            {vaultKind() === "local" ? (
              <Vault />
            ) : (
              <Suspense fallback={<p className="ad-dg-vault ad-muted">در حال پرسیدن از مخزن…</p>}>
                <Vault />
              </Suspense>
            )}
          </Block>
        </aside>
      </div>
    </Page>
  );
}
