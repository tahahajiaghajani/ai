import Link from "next/link";
import { COPY } from "@/content/copy";
import { getItems, getShop } from "@/lib/data";
import { href, num, tr, type Lang } from "@/lib/i18n";
import { isDigital, type Item } from "@/lib/types";
import { RunHead } from "@/components/home/sections";
import { own } from "@/components/member/util";
import { Buy } from "@/components/shop/buy";
import { buyLabels, chapterOf, CHAPTERS, type Chapter } from "@/components/shop/kit";
import { Price } from "@/components/shop/price";
import { ChapterTabs } from "@/components/shop/tabs";
import { Arrow, HeadphonesIcon, PageIcon } from "@/components/site/icons";
import { Cover } from "@/components/ui/cover";

/** what is heard wears headphones, what is read a page */
export const KindMark = ({ kind }: { kind: Item["kind"] }) => (kind === "audio" || kind === "podcast" ? <HeadphonesIcon /> : <PageIcon />);

/** a book or a digital work in the grid: its cover, what it is, its title, who made it, what it costs */
export function ShopCard({ lang, item, eager = false }: { lang: Lang; item: Item; eager?: boolean }) {
  const c = COPY[lang];
  const title = tr(lang, item.title);
  const by = tr(lang, item.byline);
  const digital = isDigital(item.kind);
  return (
    <Link href={href(lang, `/shop/${item.slug}`)} className="card shop-card">
      <Cover pic={item.cover} title={title} byline={by} lang={lang} paper={item.kind === "service"} sample={item.demo ? c.common.sample : undefined} eager={eager} />
      <span className="t-type muted shop-kind">
        {digital ? <KindMark kind={item.kind} /> : null}
        {c.shop.kinds[item.kind]}
      </span>
      <h3 {...own(lang, item.title)}>{title}</h3>
      {by ? (
        <p className="by" {...own(lang, item.byline)}>
          {by}
        </p>
      ) : null}
      <p className="price">
        <Price lang={lang} item={item} />
      </p>
      {digital && !item.demo && item.parts.some((p) => p.sample) ? <p className="shop-sample">{c.shop.hasSample}</p> : null}
    </Link>
  );
}

/**
 * «فروشگاه»: three chapters of one catalogue — books to buy, digital works to hear and read, services to order —
 * reached by typed tabs. The page is the same for every visitor (static, cached by the «shop» tag); the basket
 * buttons are small islands. When the manager has closed ordering, the catalogue stays readable with her note.
 */
export async function ShopPage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const [items, shop] = await Promise.all([getItems(), getShop()]);
  const by: Record<Chapter, Item[]> = { books: [], digital: [], services: [] };
  for (const it of items) by[chapterOf(it.kind)].push(it);
  const chapters = CHAPTERS.filter((k) => by[k].length);
  const labels = buyLabels(lang);
  const note = tr(lang, shop.note).trim();
  const two = (i: number) => num(lang, String(i + 1).padStart(2, "0"));
  return (
    <>
      <header className="page-head wrap" id="shop-top">
        <p className="kicker">{c.shop.kicker}</p>
        <h1 className="t-title">{c.shop.title}</h1>
        <p className="t-lede">{c.shop.lede}</p>
      </header>

      <div className="wrap shop">
        {shop.open ? null : (
          <p className="shop-closed" role="note">
            <strong className="t-type">{c.shop.closed}</strong>
            {note ? <span {...own(lang, shop.note)}>{note}</span> : null}
          </p>
        )}

        {chapters.length > 1 ? <ChapterTabs label={c.shop.title} all={c.common.all} tabs={chapters.map((k) => ({ id: k, label: c.shop[k], count: num(lang, by[k].length) }))} /> : null}

        {chapters.length ? null : (
          <p className="empty">
            <span className="mark" aria-hidden="true">
              ⁂
            </span>
            {c.shop.empty}
          </p>
        )}

        {chapters.map((k, n) => (
          <section key={k} id={k} className="shop-chapter" aria-labelledby={`${k}-title`}>
            <RunHead lang={lang} n={n + 1} of={chapters.length} label={c.shop.title} />
            <h2 id={`${k}-title`} className="t-head">
              {c.shop[k]}
            </h2>
            {k === "services" ? (
              <ol className="svc-grid shop-services">
                {by[k].map((it, i) => {
                  const summary = tr(lang, it.summary).trim();
                  return (
                    <li key={it.id} className="svc">
                      <span className="n">{two(i)}</span>
                      <h3 className="t-sub" {...own(lang, it.title)}>
                        <Link href={href(lang, `/shop/${it.slug}`)}>{tr(lang, it.title)}</Link>
                      </h3>
                      {summary ? (
                        <p className="soft" {...own(lang, it.summary)}>
                          {summary}
                        </p>
                      ) : null}
                      <div className="shop-svc-foot">
                        <span className="price t-type">
                          <Price lang={lang} item={it} />
                        </span>
                        <div className="shop-svc-acts">
                          <Buy lang={lang} line open={shop.open} labels={labels} item={{ id: it.id, slug: it.slug, kind: it.kind, price: it.price, available: it.available, demo: it.demo }} />
                          <Link href={href(lang, `/shop/${it.slug}`)} className="link shop-more">
                            {c.common.more}
                            <Arrow />
                          </Link>
                        </div>
                      </div>
                    </li>
                  );
                })}
              </ol>
            ) : (
              <ul className="grid-books">
                {by[k].map((it, i) => (
                  <li key={it.id}>
                    <ShopCard lang={lang} item={it} eager={n === 0 && i < 4} />
                  </li>
                ))}
              </ul>
            )}
          </section>
        ))}
      </div>
    </>
  );
}
