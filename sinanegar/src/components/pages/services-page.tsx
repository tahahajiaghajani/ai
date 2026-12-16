import type { ReactNode } from "react";
import Link from "next/link";
import { COPY } from "@/content/copy";
import { STORY } from "@/content/story";
import { getItems } from "@/lib/data";
import { href, num, tr, type Lang } from "@/lib/i18n";
import { two } from "@/components/content/kit";
import { RunHead } from "@/components/home/sections";
import { own } from "@/components/member/util";
import { Price } from "@/components/shop/price";
import { Arrow } from "@/components/site/icons";

const CHAPTERS = 4;

/** a chapter opening: its running head, the numeral, the title and its lead on one side, its matter on the other */
function Chapter({ lang, id, n, title, lead, wide = false, children }: { lang: Lang; id: string; n: number; title: string; lead?: string; wide?: boolean; children: ReactNode }) {
  const c = COPY[lang];
  return (
    <section id={id} className="svc-chapter" aria-labelledby={`${id}-title`}>
      <div className="wrap">
        <RunHead lang={lang} n={n} of={CHAPTERS} label={c.services.title} />
        <div className="svc-open" data-wide={wide ? "" : undefined}>
          <header data-reveal>
            <p className="svc-no" aria-hidden="true">
              <span className="t-type">{c.services.chapter}</span>
              <b>{num(lang, n)}</b>
            </p>
            <h2 id={`${id}-title`} className="t-title">
              {title}
            </h2>
            {lead ? <p className="t-lede">{lead}</p> : null}
          </header>
          <div className="svc-matter">{children}</div>
        </div>
      </div>
    </section>
  );
}

/** a plain list of the owner's words, set as numbered lines */
function Lines({ lang, items }: { lang: Lang; items: string[] }) {
  return (
    <ol className="index svc-lines">
      {items.map((t, i) => (
        <li key={t} data-reveal>
          <div>
            <span className="n">{two(lang, i + 1)}</span>
            <h3>{t}</h3>
          </div>
        </li>
      ))}
    </ol>
  );
}

/**
 * «خدمات»: the page where a writer decides to trust the house, set like the contents page and the chapter
 * openings of a book. The four families and every line under them are the owner's own words (content/story.ts),
 * only arranged; then the road a book travels, and the two ways on — a request to work together, or a service
 * ordered straight from the shop. Static, cached by the «shop» tag.
 */
export async function ServicesPage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const s = STORY[lang].services;
  const offers = (await getItems()).filter((i) => i.kind === "service");
  const toc = [
    { id: "publishing", title: s.publishing.title },
    { id: "digital", title: s.digital.title },
    { id: "org", title: s.org.title },
    { id: "intl", title: s.intl.title },
    { id: "path", title: c.services.processKicker },
  ];
  return (
    <>
      <div className="wrap svc-front">
        <header className="page-head">
          <p className="kicker">{c.services.kicker}</p>
          <h1 className="t-title">{c.services.title}</h1>
          <p className="t-lede">{c.services.lede}</p>
        </header>
        <nav className="svc-toc" aria-labelledby="svc-toc">
          <h2 id="svc-toc" className="t-type">
            {c.services.contents}
          </h2>
          <ol className="toc">
            {toc.map((t, i) => (
              <li key={t.id}>
                <a href={`#${t.id}`}>
                  {t.title}
                  <i>{two(lang, i + 1)}</i>
                </a>
              </li>
            ))}
          </ol>
        </nav>
      </div>

      <Chapter lang={lang} id="publishing" n={1} title={s.publishing.title}>
        <Lines lang={lang} items={s.publishing.items} />
      </Chapter>

      <Chapter lang={lang} id="digital" n={2} title={s.digital.title} lead={s.digital.lead}>
        <Lines lang={lang} items={s.digital.items} />
        <aside className="svc-note" aria-labelledby="svc-unified" data-reveal>
          <h3 id="svc-unified" className="t-type">
            {s.digital.unifiedTitle}
          </h3>
          <p>{s.digital.unified}</p>
        </aside>
      </Chapter>

      <Chapter lang={lang} id="org" n={3} title={s.org.title}>
        <p className="svc-statement" data-reveal>
          {s.org.text}
        </p>
      </Chapter>

      <Chapter lang={lang} id="intl" n={4} title={s.intl.title} lead={s.intl.lead} wide>
        <ol className="svc-grid">
          {s.intl.groups.map((g, i) => (
            <li key={g.title} className="svc" data-reveal>
              <span className="n">{two(lang, i + 1)}</span>
              <h3 className="t-sub">{g.title}</h3>
              <p className="soft">{g.text}</p>
            </li>
          ))}
        </ol>
      </Chapter>

      <section id="path" className="section-tight band-mist svc-path-band" aria-labelledby="path-title">
        <div className="wrap">
          <h2 id="path-title" className="kicker">
            {c.services.processKicker}
          </h2>
          <ol className="svc-path">
            {c.services.process.map((step, i) => (
              <li key={step} data-reveal>
                <span className="n">{two(lang, i + 1)}</span>
                <strong>{step}</strong>
              </li>
            ))}
          </ol>
        </div>
      </section>

      <section className="section svc-next" aria-labelledby="svc-next">
        <div className="wrap svc-ways" data-solo={offers.length ? undefined : ""}>
          <div className="svc-ask" data-reveal>
            <p className="kicker">{c.services.nextKicker}</p>
            <h2 id="svc-next" className="t-title">
              {c.home.ctaTitle}
            </h2>
            <p className="t-lede">{c.home.ctaText}</p>
            <Link href={href(lang, "/collaborate")} className="btn">
              {c.services.ask}
              <Arrow />
            </Link>
          </div>
          {offers.length ? (
            <div className="svc-shop" data-reveal>
              <div className="runhead">
                <h3>{c.services.inShop}</h3>
                <Link href={`${href(lang, "/shop")}#services`} className="folio link">
                  {c.home.shopCta}
                </Link>
              </div>
              <p className="soft">{c.services.shopNote}</p>
              <ol className="index">
                {offers.map((it, i) => (
                  <li key={it.id}>
                    <Link href={href(lang, `/shop/${it.slug}`)} title={c.services.order}>
                      <span className="n">{two(lang, i + 1)}</span>
                      <h3 {...own(lang, it.title)}>
                        {tr(lang, it.title)}
                        {it.demo ? <span className="stamp">{c.common.sample}</span> : null}
                      </h3>
                      <span className="meta">
                        <Price lang={lang} item={it} />
                      </span>
                    </Link>
                  </li>
                ))}
              </ol>
            </div>
          ) : null}
        </div>
      </section>
    </>
  );
}
