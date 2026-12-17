import { COPY } from "@/content/copy";
import type { L, Lang } from "@/lib/i18n";
import type { Item, ItemKind, Pic } from "@/lib/types";

/**
 * What the shop's client islands are handed by the server pages: plain values only, and no more of an item than
 * they draw. Kept apart from the islands so that a server component can build them.
 */

/** an item as the basket knows it */
export type Slim = { id: string; slug: string; kind: ItemKind; title: L; byline: L; price: number | null; oldPrice: number | null; available: boolean; cover: Pic | null; demo?: boolean };

export const slimOf = (i: Item): Slim => ({ id: i.id, slug: i.slug, kind: i.kind, title: i.title, byline: i.byline, price: i.price, oldPrice: i.oldPrice, available: i.available, cover: i.cover, demo: i.demo });

/** the three chapters of the shop, in their order */
export const CHAPTERS = ["books", "digital", "services"] as const;
export type Chapter = (typeof CHAPTERS)[number];
export const chapterOf = (kind: ItemKind): Chapter => (kind === "book" ? "books" : kind === "service" ? "services" : "digital");

/** the words of the buying island (components/shop/buy.tsx) */
export type BuyLabels = {
  add: string;
  added: string;
  order: string;
  inCart: string;
  goCart: string;
  out: string;
  qty: string;
  less: string;
  more: string;
  owned: string;
  openLibrary: string;
  addFree: string;
  needLogin: string;
  signIn: string;
  digitalNote: string;
  closed: string;
  demo: string;
  wait: string;
};

export function buyLabels(lang: Lang): BuyLabels {
  const c = COPY[lang];
  const s = c.shop;
  return {
    add: s.add,
    added: s.added,
    order: s.orderService,
    inCart: s.inCart,
    goCart: s.goCart,
    out: s.out,
    qty: c.cart.qty,
    less: c.cart.less,
    more: c.cart.more,
    owned: s.owned,
    openLibrary: s.openLibrary,
    addFree: s.addFree,
    needLogin: s.needLogin,
    signIn: s.signIn,
    digitalNote: s.digitalNote,
    closed: s.closed,
    demo: c.common.noDb,
    wait: c.common.sending,
  };
}
