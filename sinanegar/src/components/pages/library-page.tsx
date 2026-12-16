import Link from "next/link";
import { COPY } from "@/content/copy";
import { href, num, tr, type Lang } from "@/lib/i18n";
import { libraryOf, type Shelf } from "@/lib/library";
import { requireMember } from "@/lib/members";
import { DIGITAL_KINDS, type ItemKind } from "@/lib/types";
import { AuthPing } from "@/components/member/auth-ping";
import { MemberRun } from "@/components/member/nav";
import { own, timecode } from "@/components/member/util";
import { Arrow, HeadphonesIcon, PageIcon } from "@/components/site/icons";
import { Cover } from "@/components/ui/cover";

/** a work to hear wears headphones; everything else, a page */
export const heard = (kind: ItemKind) => kind === "audio" || kind === "podcast";

/** «۳ بخش · ۳:۵۰»: how many parts a work has and, for what is heard, how long they run together */
export function partsLine(lang: Lang, s: Pick<Shelf, "parts">): string {
  const t = COPY[lang].library;
  const n = s.parts.length;
  const seconds = s.parts.reduce((sum, p) => sum + (p.kind === "audio" ? p.seconds : 0), 0);
  return [n ? `${num(lang, n)} ${n === 1 ? t.part : t.parts}` : "", seconds ? timecode(lang, seconds) : ""].filter(Boolean).join(" · ");
}

/**
 * «کتابخانۀ من»: the works open for this member, newest first, standing as covers on a shelf drawn with a hairline.
 * Tabs by kind appear only when the shelf holds more than one kind; an empty shelf points to the shop.
 */
export async function LibraryPage({ lang, kind }: { lang: Lang; kind?: string | string[] }) {
  const c = COPY[lang];
  const t = c.library;
  const member = await requireMember(lang, href(lang, "/library"));
  const shelf = await libraryOf(member.id);
  const kinds = DIGITAL_KINDS.filter((k) => shelf.some((s) => s.kind === k));
  const pick = kinds.length > 1 ? kinds.find((k) => k === kind) : undefined;
  const list = pick ? shelf.filter((s) => s.kind === pick) : shelf;
  const tabs = [{ key: "", label: c.common.all, n: shelf.length }, ...kinds.map((k) => ({ key: k as string, label: c.shop.kinds[k], n: shelf.filter((s) => s.kind === k).length }))];
  return (
    <>
      <AuthPing />
      <MemberRun lang={lang} here="library" name={member.name} />
      <header className="page-head wrap">
        <p className="kicker">{shelf.length ? `${num(lang, shelf.length)} ${shelf.length === 1 ? t.work : t.works}` : c.account.card}</p>
        <h1 className="t-title">{t.title}</h1>
        <p className="t-lede">{t.lede}</p>
      </header>
      <section className="wrap member-library" aria-label={t.title}>
        {kinds.length > 1 ? (
          <nav aria-label={t.contents}>
            <ul className="tabs">
              {tabs.map((tab) => (
                <li key={tab.key}>
                  <Link href={`${href(lang, "/library")}${tab.key ? `?kind=${tab.key}` : ""}`} className="tab" aria-current={(pick ?? "") === tab.key ? "true" : undefined} scroll={false}>
                    {tab.label}
                    <small>{num(lang, tab.n)}</small>
                  </Link>
                </li>
              ))}
            </ul>
          </nav>
        ) : null}
        {list.length ? (
          <ul className="lib-shelf">
            {list.map((s, i) => {
              const byline = tr(lang, s.byline);
              const meta = partsLine(lang, s);
              return (
                <li key={s.id}>
                  <Link href={href(lang, `/library/${s.slug}`)} className="card">
                    <span className="lib-stand">
                      <Cover pic={s.cover} title={tr(lang, s.title)} byline={byline} lang={lang} sample={s.fresh ? t.freshMark : undefined} sizes="(min-width: 72rem) 14rem, (min-width: 40rem) 30vw, 45vw" eager={i < 5} />
                    </span>
                    <span className="lib-kind">
                      {heard(s.kind) ? <HeadphonesIcon /> : <PageIcon />}
                      {c.shop.kinds[s.kind]}
                    </span>
                    <h2 {...own(lang, s.title)}>{tr(lang, s.title)}</h2>
                    {byline ? (
                      <p className="by" {...own(lang, s.byline)}>
                        {byline}
                      </p>
                    ) : null}
                    {meta ? <p className="lib-meta">{meta}</p> : null}
                  </Link>
                </li>
              );
            })}
          </ul>
        ) : (
          <div className="empty">
            <span className="mark" aria-hidden="true">
              ⁂
            </span>
            <p>{t.empty}</p>
            <Link href={href(lang, "/shop")} className="btn btn-line">
              {t.toShop}
              <Arrow />
            </Link>
          </div>
        )}
      </section>
    </>
  );
}
