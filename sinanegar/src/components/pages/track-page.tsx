import { COPY } from "@/content/copy";
import type { Lang } from "@/lib/i18n";
import { TrackDesk } from "@/components/shop/track-desk";

/** «پیگیری سفارش»: a small form and, beside it, the slip of the order it finds. `code` comes from the receipt's link. */
export function TrackPage({ lang, code }: { lang: Lang; code: string }) {
  const c = COPY[lang];
  return (
    <>
      <header className="page-head wrap">
        <p className="kicker">{c.track.kicker}</p>
        <h1 className="t-title">{c.track.title}</h1>
        <p className="t-lede">{c.track.lede}</p>
      </header>
      <div className="wrap cart-wrap">
        <TrackDesk lang={lang} code={code.slice(0, 20)} />
      </div>
    </>
  );
}
