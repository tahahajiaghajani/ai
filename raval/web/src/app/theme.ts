// The AntD theme of the app (App.tsx's ConfigProvider).
//
// Page numbers: AntD's pager writes them itself («1 2 3»; there is no app-wide itemRender, and React 19 has no
// defaultProps for function components), so the pager — and the page-size select inside it (digits.css) — use the
// Farsi-digits build of the bundled Vazirmatn, which draws 0–9 as ۰–۹. Everything else keeps the regular font, so Latin
// values (hosts, versions, codes) keep their digits.
import type { ThemeConfig } from "antd";
import "vazirmatn/misc/Farsi-Digits/Vazirmatn-FD-font-face.css";
import "./digits.css";

export const FONT = "Vazirmatn, Tahoma, sans-serif";

/** The bundled Vazirmatn with Persian digits (only how digits look: the text keeps the digits it has). */
export const PERSIAN_DIGITS_FONT = `"Vazirmatn FD", ${FONT}`;

export const theme: ThemeConfig = {
  token: {
    fontFamily: FONT,
    colorPrimary: "#1f4e8c",
    borderRadius: 6,
  },
  components: {
    Pagination: { fontFamily: PERSIAN_DIGITS_FONT },
  },
};
