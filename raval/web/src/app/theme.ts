// The AntD configuration of the app (App.tsx's ConfigProvider; a page test renders inside it to see what the app shows).
//
// Look (docs/spec/DEMO.md §5): the brand's tokens here, and what tokens cannot say — the gradient of primary buttons, the
// dark indigo side menu with its selected pill, the page header's icon badge, the Jalali calendar's colours and text
// (drawn over the page, outside AntD's text style), the sign-in page — in one global file, brand.css. Cards are
// borderless with a soft shadow (Card's variant below, its shadow token here).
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
import "./brand.css";

export const FONT = "Vazirmatn, Tahoma, sans-serif";

/** The bundled Vazirmatn with Persian digits (only how digits look: the text keeps the digits it has). */
export const PERSIAN_DIGITS_FONT = `"Vazirmatn FD", ${FONT}`;

/** The brand's colours (brand.css uses the same values). */
export const BRAND = {
  primary: "#4263eb",
  violet: "#5f3dc4",
  /** the side menu, top to bottom */
  sider: "linear-gradient(180deg, #1b2559, #2b3a8c)",
  layout: "#f4f6fb",
} as const;

export const theme: ThemeConfig = {
  token: {
    fontFamily: FONT,
    colorPrimary: BRAND.primary,
    colorInfo: BRAND.primary,
    colorSuccess: "#12b886",
    colorWarning: "#f59f00",
    colorError: "#e03131",
    colorBgLayout: BRAND.layout,
    borderRadius: 10,
    borderRadiusSM: 8,
    borderRadiusLG: 14,
    controlHeight: 36,
  },
  components: {
    Pagination: { fontFamily: PERSIAN_DIGITS_FONT },
    // the gradient of a primary button is brand.css's (a token is one colour)
    Button: { primaryShadow: "0 4px 12px rgba(66, 99, 235, 0.25)", fontWeight: 500 },
    // borderless (appConfig) with a soft shadow; the radius is borderRadiusLG
    Card: { boxShadowTertiary: "0 1px 2px rgba(16, 24, 40, 0.04), 0 6px 20px rgba(16, 24, 40, 0.06)" },
    Table: { headerBg: "#f8f9fc", rowHoverBg: "#f1f4ff", headerSplitColor: "transparent" },
    Tag: { borderRadiusSM: 999 },
    Layout: { siderBg: BRAND.sider, headerBg: "#fff", bodyBg: BRAND.layout },
    // the side menu is AntD's dark menu on the sider's gradient: white text, the selected item a soft pill (its accent
    // bar is brand.css's)
    Menu: {
      darkItemBg: "transparent",
      darkSubMenuItemBg: "transparent",
      darkPopupBg: "#1b2559",
      darkItemColor: "rgba(255, 255, 255, 0.78)",
      darkItemHoverColor: "#fff",
      darkItemHoverBg: "rgba(255, 255, 255, 0.08)",
      darkItemSelectedColor: "#fff",
      darkItemSelectedBg: "rgba(255, 255, 255, 0.14)",
      darkGroupTitleColor: "rgba(255, 255, 255, 0.45)",
      itemBorderRadius: 10,
      itemMarginInline: 10,
    },
  },
};

export const appConfig: ConfigProviderProps = {
  direction: "rtl",
  locale: faIR,
  theme,
  card: { variant: "borderless" },
  upload: { customRequest: uploadRequest },
};
