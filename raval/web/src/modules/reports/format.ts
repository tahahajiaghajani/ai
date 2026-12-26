// Persian formatting of report values by field format (same rules as the server's Fmt).
import { cloneElement, isValidElement, type ReactElement, type ReactNode } from "react";
import { faDigits, faNum } from "@/lib/persian";
import { formatJalali } from "@/lib/jalali";
import type { ResultColumn, Row } from "./api";

const round = (v: number, d: number) => Math.round(v * 10 ** d) / 10 ** d;

/** A value as people read it: «۱۲٬۵۰۰٬۰۰۰ ریال», «۳٫۲ روز», «۸۵٪», «۱۴۰۵/۰۹/۱۰». */
export function fmt(v: unknown, format?: string | null, unit?: string | null): string {
  if (v === null || v === undefined || v === "") return "—";
  if (format === "date") return formatJalali(String(v));
  const n = typeof v === "number" ? v : Number(v);
  if (!isFinite(n)) return String(v);
  switch (format) {
    case "percent":
      return faNum(round(n * 100, Math.abs(n) < 1 ? 1 : 0)) + "٪";
    case "currency":
      return faNum(Math.round(n)) + " ریال";
    case "hours":
      return Math.abs(n) >= 48 ? faNum(round(n / 24, 1)) + " روز" : faNum(round(n, 1)) + " ساعت";
    case "days":
      return faNum(round(n, 1)) + " روز";
    case "seconds":
      return faNum(round(n, 1)) + " ثانیه";
    case "mb":
      return faNum(round(n, 1)) + " مگابایت";
    case "integer":
      return faNum(Math.round(n)) + (unit ? " " + unit : "");
    default:
      return faNum(round(n, Math.abs(n) >= 100 ? 0 : 2)) + (unit ? " " + unit : "");
  }
}

/** Compact numbers for axes, tiles and labels: «۱۲٫۵ میلیارد», «۳۴۰ هزار». */
export function fmtCompact(v: unknown, format?: string | null): string {
  // no value (an average of no rows) is «—», as fmt and the PDF's tiles write it — never Number(null)'s «۰ ساعت»
  if (v === null || v === undefined || v === "") return "—";
  const n = typeof v === "number" ? v : Number(v);
  if (!isFinite(n)) return String(v);
  if (format === "percent") return faNum(round(n * 100, Math.abs(n) < 1 ? 1 : 0)) + "٪";
  if (format === "hours" || format === "days" || format === "seconds" || format === "mb") return fmt(n, format);
  const a = Math.abs(n);
  const suffix = format === "currency" ? " ریال" : "";
  if (a >= 1e12) return faNum(round(n / 1e12, 1)) + " هزار میلیارد" + suffix;
  if (a >= 1e9) return faNum(round(n / 1e9, 1)) + " میلیارد" + suffix;
  if (a >= 1e6) return faNum(round(n / 1e6, 1)) + " میلیون" + suffix;
  if (a >= 1e4) return faNum(round(n / 1e3, 1)) + " هزار" + suffix;
  return faNum(round(n, a >= 100 ? 0 : 2)) + suffix;
}

/** «▲ ۱۲٪» / «▼ ۵٪» */
export function fmtChange(ratio: number | null | undefined): string {
  if (ratio === null || ratio === undefined || !isFinite(ratio)) return "";
  const p = faNum(round(Math.abs(ratio) * 100, Math.abs(ratio) < 1 ? 1 : 0)) + "٪";
  return ratio > 0 ? `▲ ${p}` : ratio < 0 ? `▼ ${p}` : `${faDigits("0")}٪`;
}

/** Working time (business hours): always in hours, a working day is not 24 hours. */
export function fmtWorkHours(h: number | null | undefined): string {
  if (h === null || h === undefined || !isFinite(h)) return "—";
  if (h < 1) return faNum(Math.round(h * 60)) + " دقیقه";
  return faNum(round(h, h < 10 ? 1 : 0)) + " ساعت";
}

export const dims = (columns: ResultColumn[]) => columns.filter((c) => c.role === "dimension");
export const measures = (columns: ResultColumn[]) => columns.filter((c) => c.role === "measure");

/** Display label of a row's dimension cell. */
export function cellLabel(row: Row, key: string): string {
  const l = row[key + "Label"];
  if (l !== undefined && l !== null) return String(l);
  const v = row[key];
  return v === null || v === undefined ? "(خالی)" : faDigits(String(v));
}

export const num = (v: unknown): number | null => {
  if (v === null || v === undefined || v === "") return null;
  const n = typeof v === "number" ? v : Number(v);
  return isFinite(n) ? n : null;
};

/** A table's pages for Persian readers: page numbers in Persian digits (AntD's own read «1 2 3») and no pager for a
 * single page. */
export function faPagination(pageSize: number) {
  return {
    pageSize,
    showSizeChanger: false,
    hideOnSinglePage: true,
    itemRender: (page: number, type: string, element: ReactNode) =>
      type === "page" && isValidElement(element) ? cloneElement(element as ReactElement<{ children?: ReactNode }>, undefined, faNum(page)) : element,
  };
}

export const CHART_NAMES: Record<string, string> = {
  kpi: "کارت عدد", gauge: "عقربه‌ای", table: "جدول", pivot: "جدول محوری", bar: "ستونی", hbar: "میله‌ای افقی", stacked: "ستونی انباشته",
  line: "خطی", area: "سطحی", pie: "دایره‌ای", donut: "حلقه‌ای", scatter: "پراکندگی", bubble: "حبابی", heatmap: "نقشهٔ حرارتی", calendar: "تقویم حرارتی",
  funnel: "قیفی", treemap: "درختی", sankey: "جریان (سنکی)", radar: "راداری", map: "نقشهٔ ایران",
};

export const PRESETS: { value: string; label: string }[] = [
  { value: "today", label: "امروز" },
  { value: "yesterday", label: "دیروز" },
  { value: "this_week", label: "هفتهٔ جاری" },
  { value: "last_week", label: "هفتهٔ گذشته" },
  { value: "last_7_days", label: "۷ روز اخیر" },
  { value: "last_30_days", label: "۳۰ روز اخیر" },
  { value: "last_90_days", label: "۹۰ روز اخیر" },
  { value: "this_month", label: "ماه جاری" },
  { value: "last_month", label: "ماه گذشته" },
  { value: "this_quarter", label: "فصل جاری" },
  { value: "last_quarter", label: "فصل گذشته" },
  { value: "this_year", label: "امسال" },
  { value: "last_year", label: "پارسال" },
  { value: "last_12_months", label: "۱۲ ماه اخیر" },
  { value: "last_n", label: "چند … اخیر" },
  { value: "custom", label: "بازهٔ دلخواه" },
];

export const AGG_NAMES: Record<string, string> = {
  count: "تعداد", count_distinct: "تعداد یکتا", sum: "مجموع", avg: "میانگین", min: "کمینه", max: "بیشینه", median: "میانه", p90: "صدک ۹۰",
};

export const BUCKET_NAMES: Record<string, string> = {
  day: "روز", week: "هفته", jalali_month: "ماه", jalali_quarter: "فصل", jalali_year: "سال", hour: "ساعت روز", weekday: "روز هفته", month_of_year: "ماه سال",
};
