import type { Metadata } from "next";
import Link from "next/link";
import { notFound } from "next/navigation";
import { COPY } from "@/content/copy";
import { getPost, getPosts } from "@/lib/data";
import { date, href, num, tr, type Lang } from "@/lib/i18n";
import { pageMeta } from "@/lib/seo";
import type { Post } from "@/lib/types";
import { persian, two } from "@/components/content/kit";
import { own } from "@/components/member/util";
import { dayOf, journal } from "@/components/pages/events-page";
import { Picture } from "@/components/ui/picture";
import { Rich } from "@/components/ui/rich";

export async function eventParams(): Promise<{ slug: string }[]> {
  return (await getPosts()).map((p) => ({ slug: p.slug }));
}

export async function eventMeta(lang: Lang, slug: string): Promise<Metadata> {
  const post = await getPost(slug);
  if (!post) return pageMeta(lang, `/events/${slug}`, COPY[lang].events.title);
  return pageMeta(lang, `/events/${slug}`, tr(lang, post.title), tr(lang, post.excerpt), post.cover?.src);
}

/** an event with its day and place when it has a day of its own, otherwise an article («<» escaped: a title can never close the script) */
function jsonLd(lang: Lang, p: Post) {
  const place = tr(lang, p.place).trim();
  const data: Record<string, unknown> = { "@context": "https://schema.org", url: href(lang, `/events/${p.slug}`), inLanguage: lang };
  if (p.date) Object.assign(data, { "@type": "Event", name: tr(lang, p.title), startDate: p.date }, place ? { location: { "@type": "Place", name: place } } : {});
  else Object.assign(data, { "@type": "Article", headline: tr(lang, p.title), datePublished: p.publishedAt });
  const excerpt = tr(lang, p.excerpt).trim();
  if (excerpt) data.description = excerpt;
  if (p.cover) data.image = p.cover.src;
  return JSON.stringify(data).replace(/</g, "\\u003c");
}

/**
 * One entry of the journal: its title, the line of when and where, the cover, the text (its `image:2` figures
 * are pictures of the entry's own gallery), the pictures the text did not use as frames with crop marks, the
 * tags as typed chips, and the neighbouring entries.
 */
export async function EventPage({ lang, slug }: { lang: Lang; slug: string }) {
  const c = COPY[lang];
  const post = await getPost(slug);
  if (!post) notFound();
  const title = tr(lang, post.title);
  const excerpt = tr(lang, post.excerpt).trim();
  const place = tr(lang, post.place).trim();
  const body = tr(lang, post.body).trim();
  const when = date(lang, dayOf(post));
  // the pictures the text has already set as figures are not framed a second time
  const used = new Set([...body.matchAll(/!\[[^\]]*\]\(image:(\d+)\)/g)].map((m) => Number(m[1]) - 1));
  const frames = post.gallery.filter((p, i) => !used.has(i) && p.src !== post.cover?.src);
  const others = journal(await getPosts()).filter((p) => p.id !== post.id).slice(0, 3);
  return (
    <>
      <script type="application/ld+json" dangerouslySetInnerHTML={{ __html: jsonLd(lang, post) }} />
      <article className="event">
        <nav className="runhead wrap" aria-label={c.events.title}>
          <span>
            <Link href={href(lang, "/events")} className="link">
              {c.events.title}
            </Link>
            {post.demo ? <> — {c.common.sample}</> : null}
          </span>
          <span className="folio">{when}</span>
        </nav>

        <header className="wrap-text event-head">
          <p className="kicker">{c.events.kicker}</p>
          <h1 className="t-title" {...own(lang, post.title)}>
            {title}
          </h1>
          {excerpt ? (
            <p className="t-lede" {...own(lang, post.excerpt)}>
              {excerpt}
            </p>
          ) : null}
          <dl className="event-facts">
            {when ? (
              <div>
                <dt>{c.events.when}</dt>
                <dd>
                  <time dateTime={dayOf(post).slice(0, 10)}>{when}</time>
                </dd>
              </div>
            ) : null}
            {place ? (
              <div>
                <dt>{c.events.where}</dt>
                <dd {...own(lang, post.place)}>{place}</dd>
              </div>
            ) : null}
          </dl>
        </header>

        {post.cover ? (
          <figure className="wrap event-cover">
            <div className="crop">
              <Picture pic={post.cover} alt={title} sizes="(min-width: 68rem) 64rem, 92vw" eager />
            </div>
          </figure>
        ) : null}

        {body ? (
          <div className="wrap-text event-body" {...own(lang, post.body)}>
            <Rich text={body} gallery={post.gallery} />
          </div>
        ) : null}

        {frames.length ? (
          <section className="wrap event-gallery" aria-labelledby="event-gallery">
            <div className="runhead">
              <h2 id="event-gallery">{c.events.gallery}</h2>
              <span className="folio">{num(lang, frames.length)}</span>
            </div>
            <div className="frames">
              {frames.map((p) => (
                <figure key={p.id || p.src} className="figure crop">
                  <Picture pic={p} alt={title} sizes="(min-width: 64rem) 24rem, (min-width: 40rem) 46vw, 92vw" />
                </figure>
              ))}
            </div>
          </section>
        ) : null}

        {post.tags.length ? (
          <ul className="wrap-text event-tags" aria-label={c.events.tags}>
            {post.tags.map((t) => (
              <li key={t} className="t-type" {...persian(lang, t)}>
                {t}
              </li>
            ))}
          </ul>
        ) : null}

        {others.length ? (
          <section className="wrap event-others" aria-labelledby="event-others">
            <div className="runhead">
              <h2 id="event-others">{c.events.others}</h2>
              <Link href={href(lang, "/events")} className="folio link">
                {c.events.all}
              </Link>
            </div>
            <ol className="index">
              {others.map((p, i) => (
                <li key={p.id}>
                  <Link href={href(lang, `/events/${p.slug}`)}>
                    <span className="n">{two(lang, i + 1)}</span>
                    <h3 {...own(lang, p.title)}>{tr(lang, p.title)}</h3>
                    <span className="meta">{date(lang, dayOf(p))}</span>
                    {tr(lang, p.excerpt).trim() ? <p {...own(lang, p.excerpt)}>{tr(lang, p.excerpt)}</p> : null}
                  </Link>
                </li>
              ))}
            </ol>
          </section>
        ) : null}
      </article>
    </>
  );
}
