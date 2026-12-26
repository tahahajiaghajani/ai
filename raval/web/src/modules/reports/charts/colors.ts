// The colours a report's visual may give what its chart draws: tokens, never a typed colour — the chart palette's eight hues
// in their fixed order (the slots series take when the visual names none) and five that carry a meaning: success, warning and
// error (the goals' status colours), info (a calm blue) and neutral (a grey, darker than «سایر»'s). Each has its step for a
// light surface and one for a dark one, from the same ramps. The server's ChartPalette (Modules/Reports/ChartColors.cs) has
// the same table, and draws them alike in PDF files; both read server/tests/Raval.Tests/Reports/chart-colors.json.

export interface ColorToken {
  name: string;
  /** what the designer calls it */
  label: string;
  /** on a light surface (the screen, paper) */
  light: string;
  /** on a dark surface */
  dark: string;
}

export const COLOR_TOKENS: ColorToken[] = [
  { name: "blue", label: "آبی", light: "#257de0", dark: "#338ced" },
  { name: "orange", label: "نارنجی", light: "#f47230", dark: "#e76624" },
  { name: "teal", label: "فیروزه‌ای", light: "#00b894", dark: "#00a888" },
  { name: "yellow", label: "زرد", light: "#f2a600", dark: "#d28e05" },
  { name: "pink", label: "صورتی", light: "#ee7fac", dark: "#e24d8b" },
  { name: "green", label: "سبز", light: "#008a17", dark: "#0aac23" },
  { name: "violet", label: "بنفش", light: "#6a4ce2", dark: "#9887ef" },
  { name: "red", label: "قرمز", light: "#ec4647", dark: "#eb6263" },
  { name: "success", label: "موفق", light: "#0aac23", dark: "#0aac23" },
  { name: "warning", label: "هشدار", light: "#fbb315", dark: "#fbb315" },
  { name: "error", label: "خطا", light: "#dc3c3d", dark: "#dc3c3d" },
  { name: "info", label: "اطلاع", light: "#1b64be", dark: "#338ced" },
  { name: "neutral", label: "خنثی", light: "#8c8c8c", dark: "#8c8c8c" },
];

/** The palette's hues: the first tokens, the series' slots in their order. */
export const HUES = 8;

/** Text inside a fill: white, or the charts' ink. */
export const WHITE = "#ffffff";
export const INK = "#1f2937";

const BY_NAME = new Map(COLOR_TOKENS.map((t) => [t.name, t]));

/** A token's colour on a light surface, or a dark one; none for what is no token. */
export function tokenHex(name: string | null | undefined, dark = false): string | undefined {
  const t = name ? BY_NAME.get(name) : undefined;
  return t ? (dark ? t.dark : t.light) : undefined;
}

/** The token a colour of a visual names, or none. */
export const tokenOf = (name: string | null | undefined): ColorToken | undefined => (name ? BY_NAME.get(name) : undefined);

/** A hue slot's colour (series i without a colour of its own). */
export const slotHex = (i: number, dark = false) => {
  const t = COLOR_TOKENS[i % HUES];
  return dark ? t.dark : t.light;
};

function luminance(hex: string): number {
  const channel = (at: number) => {
    const c = parseInt(hex.slice(at, at + 2), 16) / 255;
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * channel(1) + 0.7152 * channel(3) + 0.0722 * channel(5);
}

const contrast = (a: string, b: string) => {
  const [x, y] = [luminance(a), luminance(b)];
  return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05);
};

/** The text that reads on a fill of that colour: white or the ink, whichever stands out more from it (WCAG contrast). */
export const textOn = (hex: string) => (contrast(hex, WHITE) >= contrast(hex, INK) ? WHITE : INK);

/** Whether a surface is dark (its luminance below the middle grey's). */
export const isDark = (surface: string | undefined) => !!surface && /^#[0-9a-f]{6}$/i.test(surface) && luminance(surface) < 0.18;

/** A grouping's value as `categoryColors` names it (the server's ChartColors.Key): text as it is, a number as JavaScript
 * writes it, yes or no as «true» or «false», none as the empty text; a list or an object (no grouping gives one) as nothing. */
export function valueKey(raw: unknown): string | null {
  if (raw === null || raw === undefined) return "";
  if (typeof raw === "string") return raw;
  if (typeof raw === "number" || typeof raw === "boolean") return String(raw);
  return null;
}

/** The colours of a visual as a chart draws them on its surface: a measure's series by its column, a grouping's value by its
 * raw value. */
export interface Colors {
  measure(column: string): string | undefined;
  value(raw: unknown): string | undefined;
  slot(i: number): string;
}

export function colorsOf(s: { colors?: Record<string, string>; categoryColors?: Record<string, string>; dark?: boolean }): Colors {
  const dark = !!s.dark;
  return {
    measure: (column) => tokenHex(s.colors?.[column], dark),
    value: (raw) => {
      const key = valueKey(raw);
      return key === null ? undefined : tokenHex(s.categoryColors?.[key], dark);
    },
    slot: (i) => slotHex(i, dark),
  };
}
