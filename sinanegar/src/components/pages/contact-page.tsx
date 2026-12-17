import Link from "next/link";
import { COPY } from "@/content/copy";
import { getContact } from "@/lib/data";
import { href, type Lang } from "@/lib/i18n";
import { MessageForm } from "@/components/contact/forms";
import { Imprint } from "@/components/contact/imprint";

/**
 * «تماس با ما»: the filled channels as an imprint, and a short sheet to write on. Static: the details come from
 * the cached settings, which the panel refreshes through the «settings» tag.
 */
export async function ContactPage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const t = c.contact;
  const contact = await getContact();
  return (
    <>
      <header className="page-head wrap">
        <p className="kicker">{t.kicker}</p>
        <h1 className="t-title">{t.title}</h1>
        <p className="t-lede">{t.lede}</p>
      </header>
      <div className="wrap ct-desk">
        <div className="ct-side">
          <Imprint lang={lang} contact={contact} />
          <p className="ct-also">
            {t.toCollaborate}{" "}
            <Link href={href(lang, "/collaborate")} className="link">
              {c.nav.collaborate}
            </Link>
          </p>
        </div>
        <section className="ct-sheet" aria-labelledby="ct-sheet">
          <div className="runhead">
            <span>{t.sheet}</span>
            <span className="folio" aria-hidden="true">
              SM
            </span>
          </div>
          <h2 id="ct-sheet" className="t-sub">
            {t.formTitle}
          </h2>
          <MessageForm lang={lang} />
        </section>
      </div>
    </>
  );
}
