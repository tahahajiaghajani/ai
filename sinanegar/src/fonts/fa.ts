import localFont from "next/font/local";

/**
 * Persian pages. next/font preloads every face of a module that a root layout imports, so each root layout has
 * its own module: here the Persian faces are preloaded and the Latin typewriter is not.
 * No metric-adjusted fallback (a local Arial has Arabic glyphs and would catch Persian letters first).
 */
export const markaziAr = localFont({
  src: "./markazi-arabic.woff2",
  weight: "400 700",
  variable: "--font-markazi-ar",
  display: "swap",
  adjustFontFallback: false,
  declarations: [{ prop: "unicode-range", value: "U+0600-06FF, U+0750-077F, U+200C-200E, U+2010-2011, U+204F, U+2E41, U+FB50-FDFF, U+FE70-FE74, U+FE76-FEFC" }],
});

export const markaziLa = localFont({
  src: "./markazi-latin.woff2",
  weight: "400 700",
  variable: "--font-markazi-la",
  display: "swap",
  adjustFontFallback: false,
  declarations: [{ prop: "unicode-range", value: "U+0000-00FF, U+0131, U+0152-0153, U+02BB-02BC, U+02C6, U+02DA, U+02DC, U+2000-206F, U+20AC, U+2122, U+2191, U+2193, U+2212, U+2215, U+FEFF, U+FFFD" }],
});

export const nahid = localFont({ src: "./nahid.woff2", weight: "400", variable: "--font-nahid", display: "swap", adjustFontFallback: false });

export const courier = localFont({
  src: [
    { path: "./courier.woff2", weight: "400", style: "normal" },
    { path: "./courier-bold.woff2", weight: "700", style: "normal" },
  ],
  variable: "--font-courier",
  display: "swap",
  preload: false,
  adjustFontFallback: false,
});

export const FA_FONTS = `${markaziAr.variable} ${markaziLa.variable} ${nahid.variable} ${courier.variable}`;
