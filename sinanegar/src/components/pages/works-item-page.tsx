import type { Metadata } from "next";
import Link from "next/link";
import { notFound } from "next/navigation";
import { COPY } from "@/content/copy";
import { getWork, getWorks } from "@/lib/data";
import { href, tr, type Lang } from "@/lib/i18n";
import { extOfName } from "@/lib/part-types";
import { pageMeta } from "@/lib/seo";
import { SPEC_KEYS } from "@/lib/types";
import { figures, linkOf, OutIcon, SpecRows, TypeMark } from "@/components/content/kit";
import { own } from "@/components/member/util";
import { WorkCard } from "@/components/pages/works-page";
import { Gallery } from "@/components/shop/gallery";
import { Arrow } from "@/components/site/icons";
import { Rich } from "@/components/ui/rich";

export async function workParams(): Promise<{ slug: string }[]> {
  return (await getWorks()).map((w) => ({ slug: w.slug }));
}

export async function workMeta(lang: Lang, slug: string): Promise<Metadata> {
  const work = await getWork(slug);
  if (!work) return pageMeta(lang, `/works/${slug}`, COPY[lang].works.title);
  return pageMeta(lang, `/works/${slug}`, tr(lang, work.title), tr(lang, work.summary) || tr(lang, work.byline), work.cover?.src);
}

/**
 * A published work, set like the title page of a book: the large cover (its other pictures as small frames) on
 * one side; the kind, the title, who made it, a few lines about it and the ways to it on the other. Then the
 * identity card «شناسنامه» beside the longer text, and a few neighbours of the same kind.
 */
export async function WorkPage({ lang, slug }: { lang: Lang; slug: string }) {
  const c = COPY[lang];
  const work = await getWork(slug);
  if (!work) notFound();
  const title = tr(lang, work.title);
  const byline = tr(lang, work.byline);
  const summary = tr(lang, work.summary).trim();
  const body = tr(lang, work.body).trim();
  const hasSpecs = SPEC_KEYS.some((k) => work.specs[k]);
  const link = linkOf(lang, work.link);
  const ext = work.file ? extOfName(work.file.name).toUpperCase() : "";
  const others = (await getWorks()).filter((w) => w.type === work.type && w.id !== work.id).slice(0, 4);
  const list = `${href(lang, "/works")}#${work.type}`;
  return (
    <article className="wrap work">
      <nav className="runhead" aria-label={c.works.title}>
        <span>
          <Link href={href(lang, "/works")} className="link">
            {c.works.title}
          </Link>{" "}
          — <Link href={list}>{c.works.types[work.type]}</Link>
        </span>
        <span className="folio">
          <span className="ltr">{figures(lang, work.specs.year || "") || ""}</span>
        </span>
      </nav>

      <header className="work-title">
        <Gallery lang={lang} cover={work.cover} pictures={work.gallery} title={title} byline={byline} paper={work.type === "article" || work.type === "library"} sample={work.demo ? c.common.sample : undefined} label={c.events.gallery} />
        <div className="work-title-text">
          <p className="kicker work-kind">
            <TypeMark type={work.type} />
            {c.works.types[work.type]}
          </p>
          <h1 className="t-title" {...own(lang, work.title)}>
            {title}
          </h1>
          {byline ? (
            <p className="t-lede" {...own(lang, work.byline)}>
              {byline}
            </p>
          ) : null}
          <hr className="rule-accent" />
          {summary ? (
            <p className="work-summary" {...own(lang, work.summary)}>
              {summary}
            </p>
          ) : null}
          {work.file || link ? (
            <p className="work-acts">
              {work.file ? (
                <a href={work.file.url} target="_blank" rel="noopener noreferrer" className="btn">
                  {work.type === "article" ? c.works.openFile : c.works.file}
                  {" "}
                  {ext ? <small className="t-type ltr">{ext}</small> : null}
                  <span className="sr"> ({c.works.newTab})</span>
                </a>
              ) : null}
              {link?.outward ? (
                <a href={link.to} target="_blank" rel="noopener noreferrer" className={`btn ${work.file ? "btn-line" : ""}`}>
                  {c.works.openLink}
                  <OutIcon />
                  <span className="sr"> ({c.works.newTab})</span>
                </a>
              ) : link ? (
                <Link href={link.to} className={`btn ${work.file ? "btn-line" : ""}`}>
                  {link.shop ? c.works.inShop : c.works.openLink}
                  <Arrow />
                </Link>
              ) : null}
            </p>
          ) : null}
        </div>
      </header>

      {hasSpecs || body ? (
        <div className="work-about" data-solo={hasSpecs && body ? undefined : ""}>
          {hasSpecs ? (
            <aside className="colophon" aria-labelledby="work-specs">
              <h2 id="work-specs">{c.works.specs}</h2>
              <SpecRows lang={lang} specs={work.specs} />
            </aside>
          ) : null}
          {body ? (
            <section aria-labelledby="work-about">
              <h2 id="work-about" className="kicker">
                {c.works.about}
              </h2>
              <div {...own(lang, work.body)}>
                <Rich text={body} gallery={work.gallery} />
              </div>
            </section>
          ) : null}
        </div>
      ) : null}

      {others.length ? (
        <section className="work-others" aria-labelledby="work-others">
          <div className="runhead">
            <h2 id="work-others">{c.works.others}</h2>
            <Link href={list} className="folio link">
              {c.works.types[work.type]}
            </Link>
          </div>
          <ul className="grid-books">
            {others.map((w) => (
              <li key={w.id}>
                <WorkCard lang={lang} work={w} />
              </li>
            ))}
          </ul>
        </section>
      ) : null}
    </article>
  );
}
