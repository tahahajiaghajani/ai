import { COPY } from "@/content/copy";
import { money, type Lang } from "@/lib/i18n";
import type { Item } from "@/lib/types";

/**
 * The price line of a shop item, to sit inside a `.price` element: the money (with the old price struck through
 * when there is one), «رایگان» for 0, «قیمت پس از بررسی» when the manager has set none, «تمام شده» when the
 * stock has run out. No hooks: a server page and a client island may both draw it.
 */
export function Price({ item, lang }: { item: Pick<Item, "price" | "oldPrice" | "available">; lang: Lang }) {
  const c = COPY[lang];
  if (!item.available) return <span className="quote">{c.shop.out}</span>;
  if (item.price == null) return <span className="quote">{c.shop.quote}</span>;
  if (item.price === 0) return <span>{c.common.free}</span>;
  return (
    <>
      {item.oldPrice && item.oldPrice > item.price ? <s>{money(lang, item.oldPrice)}</s> : null}
      <span>{money(lang, item.price)}</span>
    </>
  );
}
