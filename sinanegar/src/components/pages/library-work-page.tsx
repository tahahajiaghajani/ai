import Link from "next/link";
import { notFound } from "next/navigation";
import { COPY } from "@/content/copy";
import { getItem } from "@/lib/data";
import { date, href, num, tr, type Lang } from "@/lib/i18n";
import { libraryWork } from "@/lib/library";
import { requireMember } from "@/lib/members";
import { megabytes } from "@/lib/part-types";
import { SPEC_LABELS } from "@/lib/schema";
import type { SpecKey } from "@/lib/types";
import { AuthPing } from "@/components/member/auth-ping";
import { MemberRun } from "@/components/member/nav";
import { Player } from "@/components/member/player";
import { playerLabels, toTracks } from "@/components/member/player-kit";
import { own, timecode } from "@/components/member/util";
import { heard } from "@/components/pages/library-page";
import { Arrow, HeadphonesIcon, PageIcon } from "@/components/site/icons";
import { Cover } from "@/components/ui/cover";
import { Rich } from "@/components/ui/rich";

/** what a member wants to know of an opened work before the work itself */
const FACTS: SpecKey[] = ["author", "translator", "narrator", "pages", "year"];
const PERSIAN = /[؀-ۿ]/;

/** «۵٫۱ مگابایت» / “5.1 MB” */
function sizeText(lang: Lang, bytes: number): string {
  const [n, unit] = megabytes(bytes).split(" ");
  if (!n) return "";
  const t = COPY[lang].library;
  return `${num(lang, n).replace(".", lang === "fa" ? "٫" : ".")} ${unit === "MB" ? t.mb : t.kb}`;
}

/** the work's name for the tab, from the shop's public outline (a work taken out of the window keeps the plain title) */
export async function libraryTitle(lang: Lang, slug: string): Promise<string> {
  const work = await getItem(slug).catch(() => null);
  return work ? tr(lang, work.title) : COPY[lang].library.title;
}

/**
 * A work of the member's library, opened: its cover and what matters of its imprint, then the player for what is
 * heard, an index of what is read on the site, the files to open or take away, and the description. Every part
 * reaches the browser only through /api/part/<id> or the reading page, both of which check the member again.
 */
export async function LibraryWorkPage({ lang, slug }: { lang: Lang; slug: string }) {
  const c = COPY[lang];
  const t = c.library;
  const member = await requireMember(lang, href(lang, `/library/${slug}`));
  const w = await libraryWork(member.id, slug);
  if (!w) notFound();
  const title = tr(lang, w.title);
  const byline = tr(lang, w.byline);
  const tracks = toTracks(lang, w.parts, true);
  const texts = w.parts.filter((p) => p.kind === "text");
  const files = w.parts.filter((p) => p.kind === "file");
  const seconds = tracks.reduce((sum, p) => sum + p.seconds, 0);
  const body = tr(lang, w.body).trim() || tr(lang, w.summary).trim();
  const bodyOwn = own(lang, w.body.fa.trim() ? w.body : w.summary);
  // a work taken out of the shop window stays on the shelf, but has no page there to point to
  const inShop = !!(await getItem(w.slug));
  const facts: { label: string; value: string; typed?: boolean }[] = FACTS.filter((k) => w.specs[k]).map((k) => ({ label: SPEC_LABELS[k][lang], value: String(w.specs[k]) }));
  if (w.specs.duration || seconds) facts.push({ label: SPEC_LABELS.duration[lang], value: w.specs.duration || timecode(lang, seconds), typed: !w.specs.duration });
  facts.push({ label: t.opened, value: date(lang, w.openedAt) });
  const n = (i: number) => num(lang, String(i + 1).padStart(2, "0"));
  return (
    <>
      <AuthPing />
      <MemberRun lang={lang} here="library" name={member.name} inside />
      <article className="wrap lib-work">
        <header className="page-head lib-work-head">
          <div className="lib-work-cover">
            <Cover pic={w.cover} title={title} byline={byline} lang={lang} sample={w.fresh ? t.freshMark : undefined} sizes="(min-width: 48rem) 17rem, 45vw" eager />
          </div>
          <div className="lib-work-title">
            <p className="kicker lib-kind">
              {heard(w.kind) ? <HeadphonesIcon /> : <PageIcon />}
              {c.shop.kinds[w.kind]}
            </p>
            <h1 className="t-title" {...own(lang, w.title)}>
              {title}
            </h1>
            {byline ? (
              <p className="t-lede" {...own(lang, w.byline)}>
                {byline}
              </p>
            ) : null}
            <dl className="lib-facts">
              {facts.map((f) => (
                <div key={f.label}>
                  <dt>{f.label}</dt>
                  <dd className={f.typed ? "ltr" : undefined} {...(lang === "en" && !f.typed && PERSIAN.test(f.value) ? { lang: "fa", dir: "rtl" as const } : {})}>
                    {f.value}
                  </dd>
                </div>
              ))}
            </dl>
          </div>
        </header>

        {tracks.length ? (
          <section className="lib-part" aria-labelledby="work-hear">
            <h2 id="work-hear" className="kicker">
              {c.shop.partKinds.audio}
            </h2>
            <Player key={w.id} lang={lang} workId={w.id} title={title} byline={byline} cover={w.cover?.src} tracks={tracks} labels={playerLabels(lang)} loginHref={href(lang, "/account/login")} />
          </section>
        ) : null}

        {texts.length ? (
          <section className="lib-part" aria-labelledby="work-read">
            <h2 id="work-read" className="kicker">
              {c.shop.partKinds.text}
            </h2>
            <ol className="lib-index">
              {texts.map((p, i) => (
                <li key={p.id}>
                  <Link href={href(lang, `/read/${w.slug}/${p.id}`)}>
                    <span className="n">{n(i)}</span>
                    <span className="t" {...own(lang, p.title)}>
                      {tr(lang, p.title)}
                    </span>
                    <i aria-hidden="true" />
                    <span className="go">
                      {t.read}
                      <Arrow />
                    </span>
                  </Link>
                </li>
              ))}
            </ol>
          </section>
        ) : null}

        {files.length ? (
          <section className="lib-part" aria-labelledby="work-files">
            <h2 id="work-files" className="kicker">
              {c.shop.partKinds.file}
            </h2>
            <ul className="lib-index">
              {files.map((p, i) => (
                <li key={p.id}>
                  <div>
                    <span className="n">{n(i)}</span>
                    <span className="t" {...own(lang, p.title)}>
                      {tr(lang, p.title)}
                    </span>
                    <i aria-hidden="true" />
                    <span className="d">{[p.ext.toUpperCase(), sizeText(lang, p.size)].filter(Boolean).join(" · ")}</span>
                    <span className="acts">
                      {p.ext === "pdf" ? (
                        <a href={`/api/part/${p.id}`} target="_blank" rel="noopener" className="btn btn-line btn-small">
                          {t.open}
                        </a>
                      ) : null}
                      <a href={`/api/part/${p.id}?dl`} download className="btn btn-small">
                        {t.download}
                      </a>
                    </span>
                  </div>
                </li>
              ))}
            </ul>
          </section>
        ) : null}

        {w.parts.length ? null : <p className="empty">{t.noParts}</p>}

        {body ? (
          <section className="lib-part" aria-labelledby="work-about">
            <h2 id="work-about" className="kicker">
              {t.about}
            </h2>
            <div {...bodyOwn}>
              <Rich text={body} />
            </div>
          </section>
        ) : null}

        <footer className="lib-work-foot">
          <Link href={href(lang, "/library")} className="btn btn-line">
            {t.backToLibrary}
          </Link>
          {inShop ? (
            <Link href={href(lang, `/shop/${w.slug}`)} className="link">
              {c.works.inShop}
            </Link>
          ) : null}
        </footer>
      </article>
    </>
  );
}
