import Link from "next/link";
import { COPY } from "@/content/copy";
import { getPosts } from "@/lib/data";
import { date, href, tr, type Lang } from "@/lib/i18n";
import type { Post } from "@/lib/types";
import { own } from "@/components/member/util";
import { Arrow } from "@/components/site/icons";
import { Picture } from "@/components/ui/picture";

/** the day an entry is about: the event's own day when it has one, otherwise the day it was written */
export const dayOf = (p: Post): string => p.date || p.publishedAt;

/** pinned entries first, then the newest */
export const journal = (posts: Post[]): Post[] => [...posts].sort((a, b) => Number(b.pinned) - Number(a.pinned) || (a.publishedAt < b.publishedAt ? 1 : a.publishedAt > b.publishedAt ? -1 : 0));

/**
 * The date as a journal sets it in its margin: the day large, the month and the year typed under it
 * («۱۸ / آذر ۱۴۰۵», “9 / December 2026”).
 */
export function DateBlock({ lang, post }: { lang: Lang; post: Post }) {
  const text = date(lang, dayOf(post));
  if (!text) return <span className="event-date" />;
  const [d, ...rest] = text.split(/\s+/);
  return (
    <time className="event-date" dateTime={dayOf(post).slice(0, 10)}>
      {rest.length === 2 ? (
        <>
          <b>{d}</b>
          <span>{rest.join(" ")}</span>
        </>
      ) : (
        <span>{text}</span>
      )}
    </time>
  );
}

/** the typed line over a title: where it was, and whether the manager pinned it */
function Where({ lang, post }: { lang: Lang; post: Post }) {
  const c = COPY[lang];
  const place = tr(lang, post.place).trim();
  if (!place && !post.pinned && !post.demo) return null;
  return (
    <p className="t-type event-where">
      {place ? <span {...own(lang, post.place)}>{place}</span> : null}
      {post.pinned ? <span className="stamp">{c.events.pinned}</span> : null}
      {post.demo ? <span className="stamp">{c.common.sample}</span> : null}
    </p>
  );
}

/**
 * «رویدادها»: the journal of the house. The first entry is set large; the rest follow as the lines of a
 * journal, each with its date in the margin, and its picture when it has one — an entry without a picture is
 * simply a wider column of type. Static, cached by the «posts» tag.
 */
export async function EventsPage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const [lead, ...rest] = journal(await getPosts());
  return (
    <>
      <header className="page-head wrap">
        <p className="kicker">{c.events.kicker}</p>
        <h1 className="t-title">{c.events.title}</h1>
        <p className="t-lede">{c.events.lede}</p>
      </header>

      <div className="wrap events">
        {lead ? null : (
          <p className="empty">
            <span className="mark" aria-hidden="true">
              ⁂
            </span>
            {c.events.empty}
          </p>
        )}

        {lead ? (
          <article className="event-lead" data-plain={lead.cover ? undefined : ""}>
            {lead.cover ? (
              <Link href={href(lang, `/events/${lead.slug}`)} className="crop event-lead-pic" tabIndex={-1} aria-hidden="true">
                <Picture pic={lead.cover} alt="" sizes="(min-width: 60rem) 42rem, 92vw" ratio="3 / 2" bw eager />
              </Link>
            ) : null}
            <div className="event-lead-text">
              <DateBlock lang={lang} post={lead} />
              <Where lang={lang} post={lead} />
              <h2 className="t-head" {...own(lang, lead.title)}>
                <Link href={href(lang, `/events/${lead.slug}`)}>{tr(lang, lead.title)}</Link>
              </h2>
              {tr(lang, lead.excerpt).trim() ? (
                <p className="t-lede" {...own(lang, lead.excerpt)}>
                  {tr(lang, lead.excerpt)}
                </p>
              ) : null}
              <Link href={href(lang, `/events/${lead.slug}`)} className="btn btn-line btn-small" aria-hidden="true" tabIndex={-1}>
                {c.common.more}
                <Arrow />
              </Link>
            </div>
          </article>
        ) : null}

        {rest.length ? (
          <ol className="event-list">
            {rest.map((p) => {
              const to = href(lang, `/events/${p.slug}`);
              const excerpt = tr(lang, p.excerpt).trim();
              return (
                <li key={p.id}>
                  <article className="event-row" data-plain={p.cover ? undefined : ""}>
                    <DateBlock lang={lang} post={p} />
                    <div className="event-text">
                      <Where lang={lang} post={p} />
                      <h2 className="t-sub" {...own(lang, p.title)}>
                        <Link href={to}>{tr(lang, p.title)}</Link>
                      </h2>
                      {excerpt ? (
                        <p className="soft" {...own(lang, p.excerpt)}>
                          {excerpt}
                        </p>
                      ) : null}
                    </div>
                    {p.cover ? (
                      <Link href={to} className="event-thumb" tabIndex={-1} aria-hidden="true">
                        <Picture pic={p.cover} alt="" sizes="(min-width: 48rem) 16rem, 92vw" ratio="4 / 3" bw />
                      </Link>
                    ) : null}
                  </article>
                </li>
              );
            })}
          </ol>
        ) : null}
      </div>
    </>
  );
}
