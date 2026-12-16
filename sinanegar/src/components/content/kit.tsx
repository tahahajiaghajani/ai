import { href, latinDigits, num, type Lang } from "@/lib/i18n";
import { SPEC_LABELS } from "@/lib/schema";
import { SPEC_KEYS, type Specs, type WorkType } from "@/lib/types";
import { HeadphonesIcon, PageIcon } from "@/components/site/icons";

/** Small things the pages of «آثار منتشرشده», «رویدادها» and «خدمات» share. No hooks: safe on the server. */

export const PERSIAN = /[؀-ۿ]/;

/** «۰۱», «۰۲» … — the folio of a line */
export const two = (lang: Lang, n: number): string => num(lang, String(n).padStart(2, "0"));

/** a year, an ISBN, a page count: digits however they were typed, shown in the page's own */
export const figures = (lang: Lang, v: string): string | null => (/^[\d\s\-–:./]+$/.test(latinDigits(v)) ? num(lang, latinDigits(v)) : null);

/** a Persian value (a name, a tag) on an English page keeps its own language and direction */
export const persian = (lang: Lang, v: string): { lang?: "fa"; dir?: "rtl" } => (lang === "en" && PERSIAN.test(v) ? { lang: "fa", dir: "rtl" } : {});

/** an arrow that leaves the page: the mark of a link to another site or a file in a new tab */
export const OutIcon = () => (
  <svg className="out" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
    <path d="M8 16 17 7M9.500 7H17v7.500" />
  </svg>
);

/** what is heard wears headphones, what is read a page */
export const TypeMark = ({ type }: { type: WorkType }) => (type === "audio" || type === "podcast" ? <HeadphonesIcon /> : <PageIcon />);

/**
 * Where a work's link leads. The panel accepts a full address or a page of this site (`/shop/…`): the first
 * opens in a new tab, the second is an ordinary link in the visitor's language.
 */
export function linkOf(lang: Lang, link: string): { to: string; outward: boolean; shop: boolean } | null {
  const v = link.trim();
  if (/^https?:\/\/\S+$/i.test(v)) return { to: v, outward: true, shop: false };
  if (/^\/(?!\/)\S*$/.test(v)) return { to: href(lang, v), outward: false, shop: v.startsWith("/shop/") };
  return null;
}

/** the filled rows of an identity card, in the page's language */
export function SpecRows({ lang, specs }: { lang: Lang; specs: Specs }) {
  return (
    <dl>
      {SPEC_KEYS.filter((k) => specs[k]).map((k) => {
        const v = String(specs[k]);
        const n = figures(lang, v);
        return (
          <div key={k} className="contents">
            <dt>{SPEC_LABELS[k][lang]}</dt>
            <dd {...(n ? {} : persian(lang, v))}>{n ? <span className="ltr">{n}</span> : v}</dd>
          </div>
        );
      })}
    </dl>
  );
}
