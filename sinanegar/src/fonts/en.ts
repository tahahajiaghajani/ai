import localFont from "next/font/local";

/** English pages: EB Garamond and Courier Prime preloaded; the Persian faces load only where a Persian word appears. */
export const garamond = localFont({
  src: [
    { path: "./garamond.woff2", weight: "400 800", style: "normal" },
    { path: "./garamond-italic.woff2", weight: "400 800", style: "italic" },
  ],
  variable: "--font-garamond",
  display: "swap",
  adjustFontFallback: false,
});

export const courier = localFont({
  src: [
    { path: "./courier.woff2", weight: "400", style: "normal" },
    { path: "./courier-bold.woff2", weight: "700", style: "normal" },
  ],
  variable: "--font-courier",
  display: "swap",
  adjustFontFallback: false,
});

export const markaziAr = localFont({
  src: "./markazi-arabic.woff2",
  weight: "400 700",
  variable: "--font-markazi-ar",
  display: "swap",
  preload: false,
  adjustFontFallback: false,
  declarations: [{ prop: "unicode-range", value: "U+0600-06FF, U+0750-077F, U+200C-200E, U+2010-2011, U+204F, U+2E41, U+FB50-FDFF, U+FE70-FE74, U+FE76-FEFC" }],
});

export const nahid = localFont({ src: "./nahid.woff2", weight: "400", variable: "--font-nahid", display: "swap", preload: false, adjustFontFallback: false });

export const EN_FONTS = `${garamond.variable} ${courier.variable} ${markaziAr.variable} ${nahid.variable}`;
