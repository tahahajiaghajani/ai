import type { Metadata } from "next";
import Form from "next/form";
import Link from "next/link";
import { notFound } from "next/navigation";
import { setEntityFlag } from "@/app/actions/admin";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { listRows, type AdminRow } from "@/lib/entities";
import { date, faNum, money } from "@/lib/i18n";
import { picOf } from "@/lib/media";
import { ENTITIES, fieldsOf, isEntityKey } from "@/lib/schema";
import { Flash, Switch } from "@/components/admin/client";
import { ENTITY_PLACES } from "@/components/admin/nav";
import { Empty, NoDb, Page, Pill, PlusIcon, SearchIcon, Tabs, type TabItem } from "@/components/admin/ui";

type Props = { params: Promise<{ entity: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  const { entity } = await params;
  return { title: isEntityKey(entity) ? ENTITY_PLACES[entity].label : "پیدا نشد" };
}

/** the short heads of the one-click switches */
const FLAGS: Record<string, string> = { published: "در سایت", featured: "صفحۀ نخست", pinned: "بالای فهرست" };
const MOST = 300;

/** a search that does not trip over the two spellings of «ی» and «ک», the half-space, or capital letters */
const fold = (s: string) => s.toLowerCase().replace(/ي/g, "ی").replace(/ك/g, "ک").replace(/[‌‍\s]+/g, " ").trim();
const str = (v: unknown) => (typeof v === "string" ? v : "");

function Price({ row }: { row: AdminRow }) {
  const price = row.price === null || row.price === undefined ? null : Number(row.price);
  const old = row.old_price === null || row.old_price === undefined ? null : Number(row.old_price);
  const stock = row.kind === "book" && row.stock !== null && row.stock !== undefined ? Number(row.stock) : null;
  return (
    <>
      {price === null ? <span className="ad-muted">پس از بررسی</span> : price === 0 ? "رایگان" : <span className="ad-num">{money("fa", price)}</span>}
      {old && price !== null && old > price ? (
        <>
          {" "}
          <s className="ad-muted ad-num">{faNum(old.toLocaleString("en-US").replace(/,/g, "٬"))}</s>
        </>
      ) : null}
      {stock === null ? null : (
        <>
          {" "}
          <Pill tone={stock === 0 ? "accent" : "plain"}>{stock === 0 ? "ناموجود" : `موجودی ${faNum(stock)}`}</Pill>
        </>
      )}
    </>
  );
}

/** One of the three collections as a list: tabs by kind, search by title, and switches that save at a click. */
export default async function EntityList({ params, searchParams }: Props) {
  await requireAdminPage();
  const { entity } = await params;
  if (!isEntityKey(entity)) notFound();
  const e = ENTITIES[entity];
  const place = ENTITY_PLACES[entity];
  const sp = await searchParams;
  const one = (k: string) => str(sp[k]).trim();

  const split = e.split ? fieldsOf(e).find((f) => f.name === e.split) : undefined;
  const options = split?.options ?? [];
  const tab = split && options.some(([k]) => k === one(split.name)) ? one(split.name) : "";
  const q = one("q").slice(0, 80);
  const here = (kind: string, query = q) => {
    const p = new URLSearchParams();
    if (kind && split) p.set(split.name, kind);
    if (query) p.set("q", query);
    const s = p.toString();
    return `/admin/${entity}${s ? `?${s}` : ""}`;
  };
  const add = (
    <Link href={`/admin/${entity}/new${tab && split ? `?${split.name}=${tab}` : ""}`} className="ad-btn">
      <PlusIcon />
      {place.add}
    </Link>
  );

  if (!hasDb())
    return (
      <Page group={place.group} title={place.label}>
        <NoDb />
      </Page>
    );

  const { rows, media } = await listRows(entity);
  const needle = fold(q);
  const found = needle ? rows.filter((r) => [r.title_fa, r.title_en, r.byline_fa, r.slug].some((v) => fold(str(v)).includes(needle))) : rows;
  const list = tab && split ? found.filter((r) => r[split.name] === tab) : found;
  const flags = fieldsOf(e).filter((f) => f.type === "bool");
  const label = (k: unknown) => options.find(([o]) => o === k)?.[1] ?? str(k);
  const tabs: TabItem[] = split
    ? [{ href: here(""), label: "همه", count: found.length, current: !tab }, ...options.map(([k, l]) => ({ href: here(k), label: l, count: found.filter((r) => r[split.name] === k).length, current: tab === k }))]
    : [];
  const dated = entity === "posts" ? "تاریخ رویداد" : "آخرین تغییر";

  return (
    <Page group={place.group} title={place.label} actions={add} tabs={tabs.length ? <Tabs label={split?.label ?? ""} items={tabs} /> : undefined}>
      <Flash param="deleted" text="پاک شد." />
      {rows.length ? (
        <div className="ad-tools">
          <Form action={`/admin/${entity}`} className="ad-search" role="search">
            {tab && split ? <input type="hidden" name={split.name} value={tab} /> : null}
            <input className="ad-input" type="search" name="q" defaultValue={q} placeholder="جست‌وجو در عنوان‌ها" aria-label="جست‌وجو در عنوان‌ها" enterKeyHint="search" />
            <button type="submit" className="ad-btn ad-btn-line" aria-label="جست‌وجو">
              <SearchIcon />
            </button>
          </Form>
          {q ? (
            <span className="ad-tools-note">
              {faNum(list.length)} یافته برای «{q}» ·{" "}
              <Link href={here(tab, "")} className="ad-link">
                پاک‌کردن جست‌وجو
              </Link>
            </span>
          ) : null}
        </div>
      ) : null}

      {!rows.length ? (
        <Empty title={place.none} action={add} />
      ) : !list.length ? (
        <Empty title={q ? `چیزی با «${q}» پیدا نشد.` : `در «${label(tab)}» هنوز چیزی نیست.`} action={q ? undefined : add} />
      ) : (
        <>
          <table className="ad-table" role="table">
            <thead role="rowgroup">
              <tr role="row">
                <th role="columnheader" scope="col">
                  عنوان
                </th>
                {split ? (
                  <th role="columnheader" scope="col">
                    {split.label}
                  </th>
                ) : null}
                {entity === "items" ? (
                  <th role="columnheader" scope="col">
                    قیمت
                  </th>
                ) : null}
                <th role="columnheader" scope="col">
                  {dated}
                </th>
                {flags.map((f) => (
                  <th key={f.name} role="columnheader" scope="col">
                    {FLAGS[f.name] ?? f.label}
                  </th>
                ))}
                <th role="columnheader" scope="col">
                  <span className="sr">کارها</span>
                </th>
              </tr>
            </thead>
            <tbody role="rowgroup">
              {list.slice(0, MOST).map((r) => {
                const m = media[str(r.cover)];
                const pic = m ? picOf(m) : null;
                const title = str(r.title_fa) || "بی‌عنوان";
                const sub = str(r.byline_fa) || str(r.place_fa) || str(r.title_en);
                const day = entity === "posts" ? str(r.event_date) : str(r.updated_at);
                return (
                  <tr key={r.id} role="row">
                    <td role="cell" className="ad-cell-main">
                      <Link href={`/admin/${entity}/${r.id}`}>
                        <span className="ad-thumb" data-empty={pic ? undefined : r.kind === "service" ? "paper" : ""} style={pic?.blur ? { backgroundImage: `url(${pic.blur})` } : undefined}>
                          {pic ? <img src={pic.src} srcSet={pic.srcset} sizes="2.4rem" alt="" loading="lazy" decoding="async" /> : null}
                        </span>
                        <span>
                          <b>{title}</b>
                          {sub ? <small dir="auto">{sub}</small> : null}
                        </span>
                      </Link>
                    </td>
                    {split ? (
                      <td role="cell" data-label={split.label}>
                        {label(r[split.name])}
                      </td>
                    ) : null}
                    {entity === "items" ? (
                      <td role="cell" data-label="قیمت">
                        <span>
                          <Price row={r} />
                        </span>
                      </td>
                    ) : null}
                    <td role="cell" data-label={dated} className="ad-num">
                      {day ? date("fa", day, entity === "posts") : <span className="ad-muted">—</span>}
                    </td>
                    {flags.map((f) => (
                      <td key={f.name} role="cell" data-label={FLAGS[f.name] ?? f.label} className="ad-shrink">
                        <Switch checked={r[f.name] === true} label={`${FLAGS[f.name] ?? f.label}: ${title}`} action={setEntityFlag.bind(null, entity, r.id, f.name)} />
                      </td>
                    ))}
                    <td role="cell" className="ad-shrink ad-end ad-desk">
                      <Link href={`/admin/${entity}/${r.id}`} className="ad-btn ad-btn-quiet ad-btn-small">
                        ویرایش
                      </Link>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
          {list.length > MOST ? <p className="ad-tools-note">تنها {faNum(MOST)} ردیف نخست نمایش داده شد؛ برای یافتن بقیه جست‌وجو کنید.</p> : null}
        </>
      )}
    </Page>
  );
}
