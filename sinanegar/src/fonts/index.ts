/**
 * The font files a root layout preloads: the two faces its first screen is set in (the book face and the typed
 * one). Every face is declared in src/app/fonts.css and fetched only when a letter needs it; preloading saves
 * the first screen one round trip, so it names nothing a page might not use.
 */
const file = (name: string) => `/fonts/${name}.woff2`;

export type FontSet = "fa" | "en" | "admin";

export const FONT_PRELOAD: Record<FontSet, string[]> = {
  fa: [file("markazi-arabic.v2"), file("nahid.v1")],
  en: [file("garamond.v1"), file("courier.v1")],
  admin: [file("vazirmatn.v1")],
};
