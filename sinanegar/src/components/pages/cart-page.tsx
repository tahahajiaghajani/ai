import { COPY } from "@/content/copy";
import { getItems, getShop } from "@/lib/data";
import { tr, type Lang } from "@/lib/i18n";
import { CartDesk } from "@/components/shop/cart-desk";
import { slimOf } from "@/components/shop/kit";

/**
 * «سبد سفارش»: the page itself is the same for everyone — the basket lives in the visitor's own browser — so it
 * only hands the island a slim catalogue to draw the lines with. Orders are registered, never paid here.
 */
export async function CartPage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const [items, shop] = await Promise.all([getItems(), getShop()]);
  return (
    <>
      <header className="page-head wrap">
        <p className="kicker">{c.cart.kicker}</p>
        <h1 className="t-title">{c.cart.title}</h1>
        <p className="t-lede">{c.cart.note}</p>
      </header>
      <div className="wrap cart-wrap">
        <CartDesk lang={lang} catalogue={items.map(slimOf)} open={shop.open} closedNote={tr(lang, shop.note).trim()} />
      </div>
    </>
  );
}
