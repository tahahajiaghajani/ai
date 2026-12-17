import Link from "next/link";
import { COPY } from "@/content/copy";
import { href, type Lang } from "@/lib/i18n";
import { two } from "@/components/content/kit";
import { RequestForm } from "@/components/contact/forms";
import { KINDS } from "@/components/contact/kinds";

/**
 * «درخواست همکاری»: a sheet to fill in and, in its margin, what may be left to the house — set like the note an
 * editor pencils beside a manuscript. Static: the form is a client island and a link's `?kind=` is read there.
 */
export function CollaboratePage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const t = c.collaborate;
  return (
    <>
      <header className="page-head wrap">
        <p className="kicker">{t.kicker}</p>
        <h1 className="t-title">{t.title}</h1>
        <p className="t-lede">{t.lede}</p>
      </header>
      <div className="wrap cf-desk">
        <section className="cf-sheet" aria-labelledby="cf-sheet">
          <div className="runhead">
            <h2 id="cf-sheet">{t.sheet}</h2>
            <span className="folio" aria-hidden="true">
              SR
            </span>
          </div>
          <RequestForm lang={lang} />
        </section>
        <aside className="cf-margin" aria-labelledby="cf-margin">
          <h2 id="cf-margin" className="t-type">
            {t.aside}
          </h2>
          <ol className="cf-list">
            {KINDS.map((k, i) => (
              <li key={k}>
                <span className="t-type">{two(lang, i + 1)}</span>
                {t.kinds[k]}
              </li>
            ))}
          </ol>
          <p className="cf-note">{t.asideText}</p>
          <Link href={href(lang, "/contact")} className="link">
            {c.nav.contact}
          </Link>
        </aside>
      </div>
    </>
  );
}
