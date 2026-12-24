import type { Metadata } from "next";
import Link from "next/link";
import { notFound } from "next/navigation";
import { COPY } from "@/content/copy";
import { getItem, getItems, getShop } from "@/lib/data";
import { href, latinDigits, num, tr, type Lang } from "@/lib/i18n";
import { megabytes } from "@/lib/part-types";
import { SPEC_LABELS } from "@/lib/schema";
import { pageMeta } from "@/lib/seo";
import { isDigital, SPEC_KEYS, type Item, type PartInfo } from "@/lib/types";
import { Player } from "@/components/member/player";
import { playerLabels, toTracks } from "@/components/member/player-kit";
import { own, timecode } from "@/components/member/util";
import { KindMark, ShopCard } from "@/components/pages/shop-page";
import { Buy } from "@/components/shop/buy";
import { Gallery } from "@/components/shop/gallery";
import { buyLabels, chapterOf } from "@/components/shop/kit";
import { Price } from "@/components/shop/price";
import { Arrow, LockIcon } from "@/components/site/icons";
import { Rich } from "@/components/ui/rich";

const PERSIAN = /[؀-ۿ]/;
/** a year, an ISBN, a page count: digits however they were typed, shown in the page's own */
const figures = (lang: Lang, v: string): string | null => (/^[\d\s\-–:./]+$/.test(latinDigits(v)) ? num(lang, latinDigits(v)) : null);

export async function shopItemParams(): Promise<{ slug: string }[]> {
  return (await getItems()).map((i) => ({ slug: i.slug }));
}

export async function shopItemMeta(lang: Lang, slug: string): Promise<Metadata> {
  const item = await getItem(slug);
  if (!item) return pageMeta(lang, `/shop/${slug}`, COPY[lang].shop.title);
  return pageMeta(lang, `/shop/${slug}`, tr(lang, item.title), tr(lang, item.summary) || tr(lang, item.byline), item.cover?.src);
}

/** «۵٫۱ مگابایت» / “5.1 MB” */
function sizeText(lang: Lang, bytes: number): string {
  const [n, unit] = megabytes(bytes).split(" ");
  if (!n || !bytes) return "";
  const t = COPY[lang].library;
  return `${num(lang, n).replace(".", lang === "fa" ? "٫" : ".")} ${unit === "MB" ? t.mb : t.kb}`;
}

/** what a search engine may know: a book or a product, with an offer only when the price is public (rials = toman × 10) */
function jsonLd(lang: Lang, item: Item) {
  const bookish = item.kind === "book" || item.kind === "ebook" || item.kind === "audio";
  const data: Record<string, unknown> = {
    "@context": "https://schema.org",
    "@type": bookish ? "Book" : "Product",
    name: tr(lang, item.title),
    url: href(lang, `/shop/${item.slug}`),
    inLanguage: lang,
  };
  const summary = tr(lang, item.summary).trim();
  if (summary) data.description = summary;
  if (item.cover) data.image = item.cover.src;
  if (bookish && item.specs.author) data.author = { "@type": "Person", name: item.specs.author };
  if (bookish && item.specs.isbn) data.isbn = item.specs.isbn;
  if (item.price != null)
    data.offers = { "@type": "Offer", price: item.price * 10, priceCurrency: "IRR", availability: `https://schema.org/${item.available ? "InStock" : "OutOfStock"}` };
  // «<» is escaped so that a title can never close the script element
  return JSON.stringify(data).replace(/</g, "\\u003c");
}

/** one row of a digital work's outline: a sample is heard, read or opened right here; the rest wears a lock */
function PartRow({ lang, item, part, n }: { lang: Lang; item: Item; part: PartInfo; n: string }) {
  const c = COPY[lang];
  const title = tr(lang, part.title);
  const open = part.sample && !item.demo;
  const meta = [c.shop.partKinds[part.kind], part.kind === "audio" ? (part.seconds ? timecode(lang, part.seconds) : "") : part.kind === "file" ? [part.ext.toUpperCase(), sizeText(lang, part.size)].filter(Boolean).join(" ") : ""].filter(Boolean);
  return (
    <li data-open={open ? "" : undefined}>
      <span className="n">{n}</span>
      <span className="t">
        <span {...own(lang, part.title)}>{title}</span>
        {part.sample ? <span className="stamp">{c.common.sample}</span> : null}
      </span>
      <span className="d">{meta.join(" · ")}</span>
      <span className="a">
        {!open ? (
          <span className="shop-lock" title={c.library.closed}>
            <LockIcon />
            <span className="sr">{c.library.closed}</span>
          </span>
        ) : part.kind === "text" ? (
          <Link href={href(lang, `/read/${item.slug}/${part.id}`)} className="btn btn-line btn-small">
            {c.shop.readSample}
            <Arrow />
          </Link>
        ) : part.kind === "file" ? (
          <a href={`/api/part/${part.id}${part.ext === "pdf" ? "" : "?dl"}`} {...(part.ext === "pdf" ? { target: "_blank", rel: "noopener" } : { download: true })} className="btn btn-line btn-small">
            {part.ext === "pdf" ? c.common.open : c.common.download}
          </a>
        ) : null}
      </span>
      {open && part.kind === "audio" ? (
        <div className="p" aria-label={c.shop.listen}>
          <Player compact lang={lang} workId={`sample:${part.id}`} title={title} byline={tr(lang, item.title)} cover={item.cover?.src} tracks={toTracks(lang, [part], false)} labels={playerLabels(lang)} loginHref={href(lang, "/account/login")} />
        </div>
      ) : null}
    </li>
  );
}

/**
 * A product's page, set like the title page of a book: the cover and its pictures on one side; the kind, the
 * title, who made it, the price and the buying island on the other. Then the identity card «شناسنامه» beside the
 * description, for a digital work the outline of its parts (samples open to all), and a few neighbours of the
 * same chapter. Static and the same for everyone: what depends on the visitor is the island's business.
 */
export async function ShopItemPage({ lang, slug }: { lang: Lang; slug: string }) {
  const c = COPY[lang];
  const item = await getItem(slug);
  if (!item) notFound();
  const [items, shop] = await Promise.all([getItems(), getShop()]);
  const chapter = chapterOf(item.kind);
  const digital = isDigital(item.kind);
  const title = tr(lang, item.title);
  const byline = tr(lang, item.byline);
  const summary = tr(lang, item.summary).trim();
  const body = tr(lang, item.body).trim();
  const specs = SPEC_KEYS.filter((k) => item.specs[k]);
  const others = items.filter((i) => i.id !== item.id && chapterOf(i.kind) === chapter).slice(0, 4);
  const note = tr(lang, shop.note).trim();
  const two = (i: number) => num(lang, String(i + 1).padStart(2, "0"));
  return (
    <>
      <script type="application/ld+json" dangerouslySetInnerHTML={{ __html: jsonLd(lang, item) }} />
      <article className="wrap shop-item">
        <nav className="runhead" aria-label={c.shop.title}>
          <span>
            <Link href={href(lang, "/shop")} className="link">
              {c.shop.title}
            </Link>{" "}
            — <Link href={`${href(lang, "/shop")}#${chapter}`}>{c.shop[chapter]}</Link>
          </span>
          <span className="folio">
            <span className="ltr">{figures(lang, item.specs.isbn || item.specs.year || "") || ""}</span>
          </span>
        </nav>

        <header className="shop-title">
          <Gallery lang={lang} cover={item.cover} pictures={item.gallery} title={title} byline={byline} paper={item.kind === "service"} sample={item.demo ? c.common.sample : undefined} label={c.shop.pictures} />
          <div className="shop-title-text">
            <p className="kicker shop-kind">
              {digital ? <KindMark kind={item.kind} /> : null}
              {c.shop.kinds[item.kind]}
            </p>
            <h1 className="t-title" {...own(lang, item.title)}>
              {title}
            </h1>
            {byline ? (
              <p className="t-lede" {...own(lang, item.byline)}>
                {byline}
              </p>
            ) : null}
            <hr className="rule-accent" />
            <p className="price shop-price">
              <Price lang={lang} item={item} />
            </p>
            {shop.open || !note ? null : (
              <p className="shop-closed" role="note" {...own(lang, shop.note)}>
                {note}
              </p>
            )}
            <Buy lang={lang} open={shop.open} labels={buyLabels(lang)} item={{ id: item.id, slug: item.slug, kind: item.kind, price: item.price, available: item.available, demo: item.demo }} />
            {summary ? (
              <p className="shop-summary" {...own(lang, item.summary)}>
                {summary}
              </p>
            ) : null}
          </div>
        </header>

        {specs.length || body ? (
          <div className="shop-about" data-solo={specs.length && body ? undefined : ""}>
            {specs.length ? (
              <aside className="colophon" aria-labelledby="item-specs">
                <h2 id="item-specs">{c.shop.specs}</h2>
                <dl>
                  {specs.map((k) => {
                    const v = String(item.specs[k]);
                    const n = figures(lang, v);
                    return (
                      <div key={k} className="contents">
                        <dt>{SPEC_LABELS[k][lang]}</dt>
                        <dd {...(lang === "en" && !n && PERSIAN.test(v) ? { lang: "fa", dir: "rtl" as const } : {})}>{n ? <span className="ltr">{n}</span> : v}</dd>
                      </div>
                    );
                  })}
                </dl>
              </aside>
            ) : null}
            {body ? (
              <section aria-labelledby="item-about" {...own(lang, item.body)}>
                <h2 id="item-about" className="kicker">
                  {c.library.about}
                </h2>
                <Rich text={body} gallery={item.gallery} />
              </section>
            ) : null}
          </div>
        ) : null}

        {digital && item.parts.length ? (
          <section className="shop-outline" aria-labelledby="item-parts">
            <div className="shop-outline-head">
              <h2 id="item-parts" className="t-sub">
                {c.shop.parts}
              </h2>
              <p className="t-type muted">
                {num(lang, item.parts.length)} {item.parts.length === 1 ? c.library.part : c.library.parts}
              </p>
            </div>
            <ol className="shop-parts">
              {item.parts.map((p, i) => (
                <PartRow key={p.id} lang={lang} item={item} part={p} n={two(i)} />
              ))}
            </ol>
            <p className="form-note">{c.shop.partsNote}</p>
          </section>
        ) : null}

        {others.length ? (
          <section className="shop-others" aria-labelledby="item-others">
            <div className="runhead">
              <h2 id="item-others">{c.shop.more}</h2>
              <Link href={`${href(lang, "/shop")}#${chapter}`} className="folio link">
                {c.shop[chapter]}
              </Link>
            </div>
            <ul className="grid-books">
              {others.map((it) => (
                <li key={it.id}>
                  <ShopCard lang={lang} item={it} />
                </li>
              ))}
            </ul>
          </section>
        ) : null}
      </article>
    </>
  );
}
