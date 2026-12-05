// The AntD configuration of the app (App.tsx's ConfigProvider; a page test renders inside it to see what the app shows).
//
// Page numbers: AntD's pager writes them itself («1 2 3»; there is no app-wide itemRender, and React 19 has no
// defaultProps for function components), so the pager — and the page-size select inside it (digits.css) — use the
// Farsi-digits build of the bundled Vazirmatn, which draws 0–9 as ۰–۹. Everything else keeps the regular font, so Latin
// values (hosts, versions, codes) keep their digits. The numbers a tooltip or a screen reader reads (each page item's
// title and aria-label) are text, not glyphs: pager.ts gives them Persian digits.
//
// Uploads: an Upload with an `action` sends its file with uploadRequest (api.ts), so a refused file explains itself in
// the upload list with the Persian text of the page's message, not rc-upload's «cannot post /api/… 422'».
import type { ConfigProviderProps, ThemeConfig } from "antd";
import faIR from "antd/locale/fa_IR";
import "vazirmatn/misc/Farsi-Digits/Vazirmatn-FD-font-face.css";
import { uploadRequest } from "./api";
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

export const appConfig: ConfigProviderProps = { direction: "rtl", locale: faIR, theme, upload: { customRequest: uploadRequest } };
