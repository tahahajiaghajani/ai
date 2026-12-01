// Chart options: axis labels stay inside the card. Run: npx vitest run src/modules/reports
import { describe, expect, it } from "vitest";
import type { QueryResult } from "../api";
import { buildOption, CONTAIN_LABELS } from "./options";

const months = ["فروردین", "اردیبهشت", "خرداد", "تیر", "مرداد", "شهریور", "مهر", "آبان", "آذر"];
const monthly: QueryResult = {
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [
    { key: "d0", label: "ماه", role: "dimension", type: "text", bucket: "jalali_month", masked: false },
    { key: "m0", label: "تعداد", role: "measure", type: "number", agg: "count", format: "integer", masked: false },
  ],
  rows: months.map((m, i) => ({ d0: `1405-${String(i + 1).padStart(2, "0")}`, d0Label: `${m} ۱۴۰۵`, m0: 9 + (i % 3) })),
  truncated: false, cached: false, elapsedMs: 1, warnings: [],
};

describe("chart grids", () => {
  it("hold rotated month labels by their measured boxes (the last one of a right-to-left axis was cut: «آذر ۴۰۵»)", () => {
    const o: any = buildOption(monthly, "bar");
    expect(o.xAxis.inverse).toBe(true);
    expect(o.xAxis.axisLabel.rotate).toBe(35);
    expect(o.grid).toMatchObject(CONTAIN_LABELS);
    expect(o.grid.containLabel).toBeUndefined();
  });
});
