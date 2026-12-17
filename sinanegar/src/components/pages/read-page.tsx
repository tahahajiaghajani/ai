import Link from "next/link";
import { notFound } from "next/navigation";
import { COPY } from "@/content/copy";
import { getItem } from "@/lib/data";
import { href, num, tr, type Lang } from "@/lib/i18n";
import { libraryWork, readablePart } from "@/lib/library";
import { currentMember } from "@/lib/members";
import { AuthPing } from "@/components/member/auth-ping";
import { ReadProgress, ReadTools } from "@/components/member/reader";
import { own } from "@/components/member/util";
import { Arrow, LockIcon } from "@/components/site/icons";
import { Rich } from "@/components/ui/rich";

const same = (a: string, b: string) => a.replace(/\s+/g, " ").trim() === b.replace(/\s+/g, " ").trim();

/** a text that opens by repeating its own title (as pasted chapters do) loses that line: the page already prints it */
function withoutTitle(body: string, title: string): string {
  const m = /^\s*#{2,3} +(.+?)[ \t]*(?:\r?\n|$)/.exec(body);
  return m && same(m[1], title) ? body.slice(m[0].length) : body;
}

/** the part's and the work's titles for the tab, from the shop's public outline (a private work keeps a plain title) */
export async function readTitle(lang: Lang, slug: string, part: string): Promise<string> {
  const work = await getItem(slug).catch(() => null);
  const info = work?.parts.find((p) => p.id === part && p.kind === "text");
  return work && info ? `${tr(lang, info.title)} — ${tr(lang, work.title)}` : COPY[lang].library.read;
}

/**
 * Reading a text part on the site. A sample is open to everyone; any other part only to a member the work is open
 * for — anyone else gets a quiet locked leaf with the way to sign in (and back here) and to the work's shop page.
 * The text is in the HTML; the progress line and the size buttons are small islands over it.
 */
export async function ReadPage({ lang, slug, part }: { lang: Lang; slug: string; part: string }) {
  const c = COPY[lang];
  const t = c.library;
  const member = await currentMember();
  // the member's own copy first: a work taken out of the shop window is still theirs to read
  const mine = member ? await libraryWork(member.id, slug) : null;
  const work = mine ?? (await getItem(slug));
  const texts = work?.parts.filter((p) => p.kind === "text") ?? [];
  const at = texts.findIndex((p) => p.id === part);
  if (!work || at < 0) notFound();
  const info = texts[at];
  const text = await readablePart(info.id, member?.id ?? null);
  const workTitle = tr(lang, work.title);
  const title = tr(lang, info.title);
  const shop = href(lang, `/shop/${work.slug}`);
  const back = mine ? href(lang, `/library/${work.slug}`) : shop;

  if (!text) {
    const here = href(lang, `/read/${work.slug}/${info.id}`);
    return (
      <section className="section read-locked">
        <AuthPing />
        <div className="wrap-text">
          <span className="read-lock" aria-hidden="true">
            <LockIcon />
          </span>
          <p className="t-type muted">
            <span {...own(lang, work.title)}>{workTitle}</span> — <span {...own(lang, info.title)}>{title}</span>
          </p>
          <h1 className="t-head">{t.locked}</h1>
          <p className="t-lede">{t.lockedHint}</p>
          <div className="read-locked-acts">
            {member ? (
              <Link href={href(lang, "/library")} className="btn">
                {t.title}
              </Link>
            ) : (
              <Link href={`${href(lang, "/account/login")}?next=${encodeURIComponent(here)}`} className="btn">
                {c.account.submitLogin}
                <Arrow />
              </Link>
            )}
            <Link href={shop} className="btn btn-line">
              {c.works.inShop}
            </Link>
          </div>
        </div>
      </section>
    );
  }

  const fa = lang === "en" && !text.body.en.trim();
  const body = withoutTitle(tr(lang, text.body), fa ? text.title.fa : title);
  const prev = texts[at - 1];
  const next = texts[at + 1];
  const turn = (p: typeof info, rel: "prev" | "next") => (
    <Link href={href(lang, `/read/${work.slug}/${p.id}`)} rel={rel} data-rel={rel}>
      <span>
        {rel === "prev" ? t.prev : t.next}
        {!mine && !p.sample ? <LockIcon /> : null}
      </span>
      <strong {...own(lang, p.title)}>{tr(lang, p.title)}</strong>
    </Link>
  );
  return (
    <>
      <AuthPing />
      <ReadProgress />
      <article className="read">
        <div className="read-col">
          <div className="runhead">
            <Link href={back} {...own(lang, work.title)}>
              {workTitle}
            </Link>
            <span className="folio">
              {num(lang, at + 1)} / {num(lang, texts.length)}
            </span>
          </div>
          <header className="page-head read-head">
            <div>
              <p className="kicker">
                {info.sample ? <b>{c.common.sample}</b> : null}
                {c.shop.partKinds.text}
              </p>
              <h1 className="t-title" {...own(lang, info.title)}>
                {title}
              </h1>
            </div>
            <ReadTools letter={lang === "fa" ? "آ" : "A"} labels={{ size: t.textSize, smaller: t.smaller, larger: t.larger }} />
          </header>
          <div id="read-text" className="read-text" {...(fa ? { lang: "fa", dir: "rtl" as const } : {})}>
            {body.trim() ? <Rich text={body} /> : <p className="muted">{t.unavailable}</p>}
          </div>
          <p className="read-end" aria-hidden="true">
            * * *
          </p>
          {info.sample && !mine ? <p className="form-note read-note">{c.shop.partsNote}</p> : null}
          {prev || next ? (
            <nav className="read-nav" aria-label={t.contents}>
              {prev ? turn(prev, "prev") : <span />}
              {next ? turn(next, "next") : <span />}
            </nav>
          ) : null}
          <p className="read-back">
            <Link href={back} className="link">
              {mine ? t.backToLibrary : c.works.inShop}
            </Link>
          </p>
        </div>
      </article>
    </>
  );
}
