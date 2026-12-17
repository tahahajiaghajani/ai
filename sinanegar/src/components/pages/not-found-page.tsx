import Link from "next/link";
import { COPY } from "@/content/copy";
import { href, num, type Lang } from "@/lib/i18n";
import { Arrow } from "@/components/site/icons";

/** «This page is not in the contents»: a blank leaf with its folio, and the way home. */
export function NotFoundPage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  return (
    <section className="section">
      <div className="wrap-text text-center">
        <p className="t-type accent">{num(lang, 404)}</p>
        <h1 className="t-title mt-3">{c.notFound.title}</h1>
        <p className="t-lede mt-5">{c.notFound.text}</p>
        <div className="mt-9 flex flex-wrap justify-center gap-3">
          <Link href={href(lang, "/")} className="btn">
            {c.notFound.home}
            <Arrow />
          </Link>
          <Link href={href(lang, "/works")} className="btn btn-line">
            {c.nav.works}
          </Link>
        </div>
      </div>
    </section>
  );
}
