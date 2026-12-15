import type { CSSProperties } from "react";
import Link from "next/link";
import { COPY } from "@/content/copy";
import { STORY } from "@/content/story";
import { date, href, money, num, tr, type Lang } from "@/lib/i18n";
import type { Item, Post, Work } from "@/lib/types";
import { Cover } from "@/components/ui/cover";
import { Picture } from "@/components/ui/picture";
import { Arrow } from "@/components/site/icons";

/**
 * The second half of the home page, after the effects: what the house does, what it has published, what can be
 * ordered, and what is new — each a short chapter with its running head, each leading to its own page. A chapter
 * with nothing to show (no work yet, no event yet) is simply not printed.
 */

export function RunHead({ lang, n, label, of }: { lang: Lang; n: number; label: string; of: number }) {
  return (
    <div className="runhead">
      <span>
        <b className="accent">{num(lang, String(n).padStart(2, "0"))}</b> — {label}
      </span>
      <span className="folio">
        {num(lang, n)} / {num(lang, of)}
      </span>
    </div>
  );
}

// ───────── services ─────────

export function HomeServices({ lang, n, of }: { lang: Lang; n: number; of: number }) {
  const c = COPY[lang];
  const s = STORY[lang].services;
  const sep = lang === "fa" ? "، " : ", ";
  // the owner's own four families, word for word; a list is only set as a running line
  const rows = [
    { title: s.publishing.title, text: s.publishing.items.join(sep) },
    { title: s.digital.title, text: s.digital.items.join(sep) },
    { title: s.org.title, text: s.org.text },
    { title: s.intl.title, text: s.intl.groups.map((g) => g.title).join(sep) },
  ];
  return (
    <section className="section" aria-labelledby="home-services">
      <div className="wrap">
        <RunHead lang={lang} n={n} of={of} label={c.home.servicesKicker} />
        <div className="home-split">
          <header data-reveal>
            <h2 id="home-services" className="t-title">
              {c.home.servicesTitle}
            </h2>
            <p className="t-lede">{c.services.lede}</p>
            <Link href={href(lang, "/services")} className="btn btn-line">
              {c.home.servicesCta}
              <Arrow />
            </Link>
          </header>
          <ol className="index">
            {rows.map((r, i) => (
              <li key={r.title} data-reveal>
                <Link href={href(lang, "/services")}>
                  <span className="n">{num(lang, String(i + 1).padStart(2, "0"))}</span>
                  <h3>{r.title}</h3>
                  <p>{r.text}</p>
                </Link>
              </li>
            ))}
          </ol>
        </div>
      </div>
    </section>
  );
}

// ───────── the shelf of published works ─────────

/** every spine has its own height, width and cloth, in a fixed rhythm so the shelf looks lived-in but never random */
const HEIGHTS = [17, 15.2, 18.4, 16, 14.4, 17.6, 15.6, 18, 16.6, 14.8, 17.2];
const WIDTHS = [3.1, 2.6, 3.5, 2.9, 3.3, 2.7, 3.2];
const CLOTH: { bg: string; fg: string; band?: string; edge?: boolean }[] = [
  { bg: "var(--color-ink)", fg: "var(--color-paper)" },
  { bg: "var(--color-paper)", fg: "var(--color-ink)", edge: true },
  { bg: "var(--color-soft)", fg: "var(--color-paper)" },
  { bg: "var(--color-fog)", fg: "var(--color-ink)", band: "var(--color-ink)" },
  { bg: "var(--color-ink)", fg: "var(--color-paper)", band: "var(--color-paper)" },
  { bg: "var(--color-accent)", fg: "var(--color-paper)", band: "var(--color-paper)" },
  { bg: "var(--color-paper)", fg: "var(--color-ink)", edge: true },
  { bg: "var(--color-night)", fg: "var(--color-paper)" },
  { bg: "var(--color-ash)", fg: "var(--color-ink)", band: "var(--color-ink)" },
];

export function HomeShelf({ lang, n, of, works }: { lang: Lang; n: number; of: number; works: Work[] }) {
  const c = COPY[lang];
  if (!works.length) return null;
  const list = works.slice(0, 22);
  return (
    <section className="section band-mist" aria-labelledby="home-works">
      <div className="wrap">
        <RunHead lang={lang} n={n} of={of} label={c.home.worksKicker} />
        <div className="home-row" data-reveal>
          <div>
            <h2 id="home-works" className="t-title">
              {c.home.worksTitle}
            </h2>
            <p className="t-lede">{c.works.lede}</p>
          </div>
          <Link href={href(lang, "/works")} className="btn btn-line">
            {c.home.worksCta}
            <Arrow />
          </Link>
        </div>
        <div className="shelf home-shelf" data-reveal="sheet">
          {list.map((w, i) => {
            const cloth = CLOTH[i % CLOTH.length];
            const title = tr(lang, w.title);
            const style = {
              "--h": `${HEIGHTS[i % HEIGHTS.length]}rem`,
              "--w": `${WIDTHS[i % WIDTHS.length]}rem`,
              "--bg": cloth.bg,
              "--fg": cloth.fg,
              ...(cloth.band ? { "--band": cloth.band } : {}),
            } as CSSProperties;
            return (
              <Link key={w.id} href={href(lang, `/works/${w.slug}`)} className="spine" data-edge={cloth.edge ? "" : undefined} style={style} title={title}>
                <span>{title}</span>
              </Link>
            );
          })}
        </div>
        {works.some((w) => w.demo) ? <p className="home-note t-type">{c.common.sample}</p> : null}
      </div>
    </section>
  );
}

// ───────── the shop window ─────────

function Price({ lang, item }: { lang: Lang; item: Item }) {
  const c = COPY[lang];
  if (!item.available) return <span className="quote">{c.shop.out}</span>;
  if (item.price == null) return <span className="quote">{c.shop.quote}</span>;
  if (item.price === 0) return <span>{c.common.free}</span>;
  return (
    <>
      {item.oldPrice && item.oldPrice > item.price ? <s>{money(lang, item.oldPrice)}</s> : null}
      <span>{money(lang, item.price)}</span>
    </>
  );
}

export function HomeShop({ lang, n, of, items }: { lang: Lang; n: number; of: number; items: Item[] }) {
  const c = COPY[lang];
  const goods = items.filter((i) => i.kind !== "service");
  // the manager's chosen ones first; the window is never left with a lonely book
  const picked = [...goods.filter((i) => i.featured), ...goods.filter((i) => !i.featured)].slice(0, 4);
  if (!picked.length) return null;
  return (
    <section className="section" aria-labelledby="home-shop">
      <div className="wrap">
        <RunHead lang={lang} n={n} of={of} label={c.home.shopKicker} />
        <div className="home-row" data-reveal>
          <h2 id="home-shop" className="t-title">
            {c.home.shopTitle}
          </h2>
          <Link href={href(lang, "/shop")} className="btn btn-line">
            {c.home.shopCta}
            <Arrow />
          </Link>
        </div>
        <ul className="grid-books home-window">
          {picked.map((it) => {
            const title = tr(lang, it.title);
            const by = tr(lang, it.byline);
            return (
              <li key={it.id} data-reveal>
                <Link href={href(lang, `/shop/${it.slug}`)} className="card">
                  <Cover pic={it.cover} title={title} byline={by} lang={lang} sample={it.demo ? c.common.sample : undefined} />
                  <span className="t-type muted">{c.shop.kinds[it.kind]}</span>
                  <h3>{title}</h3>
                  {by ? <p className="by">{by}</p> : null}
                  <p className="price">
                    <Price lang={lang} item={it} />
                  </p>
                </Link>
              </li>
            );
          })}
        </ul>
      </div>
    </section>
  );
}

// ───────── «رویدادها» ─────────

export function HomeEvents({ lang, n, of, posts }: { lang: Lang; n: number; of: number; posts: Post[] }) {
  const c = COPY[lang];
  if (!posts.length) return null;
  const [lead, ...rest] = posts.slice(0, 4);
  const when = (p: Post) => date(lang, p.date || p.publishedAt);
  const leadTitle = tr(lang, lead.title);
  return (
    <section className="section" aria-labelledby="home-events">
      <div className="wrap">
        <RunHead lang={lang} n={n} of={of} label={c.home.eventsKicker} />
        <div className="home-row" data-reveal>
          <h2 id="home-events" className="t-title">
            {c.home.eventsTitle}
          </h2>
          <Link href={href(lang, "/events")} className="btn btn-line">
            {c.home.eventsCta}
            <Arrow />
          </Link>
        </div>
        <div className={`home-events ${rest.length ? "" : "home-events--one"}`}>
          <Link href={href(lang, `/events/${lead.slug}`)} className="home-lead" data-reveal>
            {lead.cover ? (
              <span className="crop">
                <Picture pic={lead.cover} alt="" sizes="(min-width: 64rem) 40rem, 92vw" ratio="3 / 2" bw />
              </span>
            ) : null}
            <span className="t-type muted">
              {when(lead)}
              {tr(lang, lead.place) ? ` · ${tr(lang, lead.place)}` : ""}
            </span>
            <h3 className="t-head">{leadTitle}</h3>
            {tr(lang, lead.excerpt) ? <p className="t-lede">{tr(lang, lead.excerpt)}</p> : null}
            <span className="link">{c.common.more}</span>
          </Link>
          {rest.length ? (
            <ol className="index home-news">
              {rest.map((p, i) => (
                <li key={p.id} data-reveal>
                  <Link href={href(lang, `/events/${p.slug}`)}>
                    <span className="n">{num(lang, String(i + 2).padStart(2, "0"))}</span>
                    <h3>{tr(lang, p.title)}</h3>
                    <span className="meta">{when(p)}</span>
                    {tr(lang, p.excerpt) ? <p>{tr(lang, p.excerpt)}</p> : null}
                  </Link>
                </li>
              ))}
            </ol>
          ) : null}
        </div>
      </div>
    </section>
  );
}

// ───────── the last word ─────────

export function HomeCall({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const s = STORY[lang];
  return (
    <section className="section band-ink grain home-call" aria-labelledby="home-call">
      <div className="wrap-text" data-reveal>
        <p className="t-type">
          {lang === "fa" ? `«${s.motto}»` : `“${s.motto}”`} — {s.mottoNote}
        </p>
        <h2 id="home-call" className="t-display">
          {c.home.ctaTitle}
        </h2>
        <p className="t-lede">{c.home.ctaText}</p>
        <div className="home-call-actions">
          <Link href={href(lang, "/collaborate")} className="btn">
            {c.nav.collaborate}
            <Arrow />
          </Link>
          <Link href={href(lang, "/contact")} className="btn btn-line">
            {c.nav.contact}
          </Link>
        </div>
      </div>
    </section>
  );
}
