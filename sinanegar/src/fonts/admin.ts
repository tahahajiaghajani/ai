import localFont from "next/font/local";

/** The panel: Vazirmatn (dense forms and tables read better in a sans). */
export const vazirmatn = localFont({
  src: "./vazirmatn.woff2",
  weight: "100 900",
  variable: "--font-vazir",
  display: "swap",
  adjustFontFallback: false,
  declarations: [{ prop: "unicode-range", value: "U+0600-06FF, U+0750-077F, U+200C-200E, U+2010-2011, U+204F, U+2E41, U+FB50-FDFF, U+FE70-FE74, U+FE76-FEFC" }],
});

export const ADMIN_FONTS = vazirmatn.variable;
