import Link from "next/link";
import { COPY } from "@/content/copy";
import { getWorks } from "@/lib/data";
import { href, num, tr, type Lang } from "@/lib/i18n";
import { extOfName } from "@/lib/part-types";
import { WORK_TYPES, type Work, type WorkType } from "@/lib/types";
import { figures, linkOf, OutIcon, persian, two, TypeMark } from "@/components/content/kit";
import { TypeTabs } from "@/components/content/tabs";
import { RunHead } from "@/components/home/sections";
import { own } from "@/components/member/util";
import { Cover } from "@/components/ui/cover";

/** the types that are heard or read on a screen wear their mark and their own name over the title */
const MARKED: WorkType[] = ["audio", "podcast", "ebook"];

/** a work in the grid: its small cover, its title and who made it; a click opens its page */
export function WorkCard({ lang, work, eager = false }: { lang: Lang; work: Work; eager?: boolean }) {
  const c = COPY[lang];
  const title = tr(lang, work.title);
  const by = tr(lang, work.byline);
  return (
    <Link href={href(lang, `/works/${work.slug}`)} className="card work-card">
      <Cover pic={work.cover} title={title} byline={by} lang={lang} paper={work.type === "article"} sample={work.demo ? c.common.sample : undefined} eager={eager} />
      {MARKED.includes(work.type) ? (
        <span className="t-type muted work-kind">
          <TypeMark type={work.type} />
          {c.shop.kinds[work.type as "audio" | "podcast" | "ebook"]}
        </span>
      ) : null}
      <h3 {...own(lang, work.title)}>{title}</h3>
      {by ? (
        <p className="by" {...own(lang, work.byline)}>
          {by}
        </p>
      ) : null}
    </Link>
  );
}

/**
 * One line of the articles' index: number, title, dot leader, author and year. The title opens the article
 * itself — its file in a new tab when it has one, else its link, else its page — and the page stays one step away.
 */
function ArticleLine({ lang, work, n }: { lang: Lang; work: Work; n: string }) {
  const c = COPY[lang];
  const title = tr(lang, work.title);
  const summary = tr(lang, work.summary).trim();
  const page = href(lang, `/works/${work.slug}`);
  const link = work.file ? null : linkOf(lang, work.link);
  const author = work.specs.author || tr(lang, work.byline);
  const year = work.specs.year ? figures(lang, work.specs.year) || work.specs.year : "";
  const ext = work.file ? extOfName(work.file.name).toUpperCase() : "";
  const head = (
    <>
      <span {...own(lang, work.title)}>{title}</span>
      {work.demo ? <span className="stamp">{c.common.sample}</span> : null}
    </>
  );
  return (
    <li>
      <div>
        <span className="n">{n}</span>
        <h3>
          {work.file || link?.outward ? (
            <a href={work.file ? work.file.url : link!.to} target="_blank" rel="noopener noreferrer" title={work.file ? c.works.openFile : c.works.openLink}>
              {head}
              <span className="works-out t-type">
                {ext ? <span className="ltr">{ext}</span> : null}
                <OutIcon />
                <span className="sr"> ({c.works.newTab})</span>
              </span>
            </a>
          ) : (
            <Link href={link ? link.to : page}>{head}</Link>
          )}
        </h3>
        <span className="works-dots" aria-hidden="true" />
        <span className="meta">
          {author ? <span {...persian(lang, author)}>{author}</span> : null}
          {author && year ? " · " : ""}
          {year}
        </span>
        {summary || work.file || link ? (
          <p>
            {summary ? <span {...own(lang, work.summary)}>{summary} </span> : null}
            {work.file || link ? (
              <Link href={page} className="link works-page-link">
                {c.works.page}
              </Link>
            ) : null}
          </p>
        ) : null}
      </div>
    </li>
  );
}

/** an entry of «کتابخانۀ دیجیتال»: what it holds, in a few lines, and the way out to it */
function LibraryEntry({ lang, work }: { lang: Lang; work: Work }) {
  const c = COPY[lang];
  const title = tr(lang, work.title);
  const by = tr(lang, work.byline);
  const summary = tr(lang, work.summary).trim();
  const page = href(lang, `/works/${work.slug}`);
  const link = linkOf(lang, work.link);
  return (
    <li>
      <Link href={page} className="works-lib-cover" tabIndex={-1} aria-hidden="true">
        <Cover pic={work.cover} title={title} byline={by} lang={lang} paper sample={work.demo ? c.common.sample : undefined} sizes="12rem" />
      </Link>
      <div>
        <h3 className="t-sub" {...own(lang, work.title)}>
          <Link href={page}>{title}</Link>
        </h3>
        {by ? (
          <p className="muted" {...own(lang, work.byline)}>
            {by}
          </p>
        ) : null}
        {summary ? (
          <p className="soft" {...own(lang, work.summary)}>
            {summary}
          </p>
        ) : null}
        <p className="works-acts">
          {link?.outward ? (
            <a href={link.to} target="_blank" rel="noopener noreferrer" className="btn btn-line btn-small">
              {c.works.openLink}
              <OutIcon />
              <span className="sr"> ({c.works.newTab})</span>
            </a>
          ) : link ? (
            <Link href={link.to} className="btn btn-line btn-small">
              {link.shop ? c.works.inShop : c.works.openLink}
            </Link>
          ) : null}
          <Link href={page} className="link">
            {c.works.page}
          </Link>
        </p>
      </div>
    </li>
  );
}

/**
 * «آثار منتشرشده»: the record of the house, one chapter per kind of work — books as small covers, articles as
 * an index, what is heard and read on a screen with its mark, and the digital library with its ways out.
 * Only the kinds that have an entry get a chapter and a tab. Static, cached by the «works» tag.
 */
export async function WorksPage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const works = await getWorks();
  const by = Object.fromEntries(WORK_TYPES.map((t) => [t, works.filter((w) => w.type === t)])) as Record<WorkType, Work[]>;
  const types = WORK_TYPES.filter((t) => by[t].length);
  return (
    <>
      <header className="page-head wrap" id="works-top">
        <p className="kicker">{c.works.kicker}</p>
        <h1 className="t-title">{c.works.title}</h1>
        <p className="t-lede">{c.works.lede}</p>
      </header>

      <div className="wrap works">
        {types.length > 1 ? <TypeTabs top="works-top" label={c.works.title} all={c.common.all} tabs={types.map((t) => ({ id: t, label: c.works.types[t], count: num(lang, by[t].length) }))} /> : null}

        {types.length ? null : (
          <p className="empty">
            <span className="mark" aria-hidden="true">
              ⁂
            </span>
            {c.works.empty}
          </p>
        )}

        {types.map((t, n) => (
          <section key={t} id={t} className="works-chapter" aria-labelledby={`${t}-title`}>
            <RunHead lang={lang} n={n + 1} of={types.length} label={c.works.title} />
            <h2 id={`${t}-title`} className="t-head">
              {c.works.types[t]}
            </h2>
            {t === "article" ? (
              <ol className="index works-articles">
                {by[t].map((w, i) => (
                  <ArticleLine key={w.id} lang={lang} work={w} n={two(lang, i + 1)} />
                ))}
              </ol>
            ) : t === "library" ? (
              <ul className="works-library">
                {by[t].map((w) => (
                  <LibraryEntry key={w.id} lang={lang} work={w} />
                ))}
              </ul>
            ) : (
              <ul className="grid-books">
                {by[t].map((w, i) => (
                  <li key={w.id}>
                    <WorkCard lang={lang} work={w} eager={n === 0 && i < 4} />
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
