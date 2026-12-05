// Chart options: axis labels stay inside the card. Run: npx vitest run src/modules/reports
import { describe, expect, it } from "vitest";
import type { QueryResult } from "../api";
import { buildOption, CONTAIN_LABELS, fittingTypes } from "./options";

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

// a loan's stages, listed by the server as most reports are (largest first): the rework step «اصلاح مدارک» (later, but
// with more items than the approval) and the payment (fewer than the review) are out of the stages' order
const stagesResult = (stages: string[] | null, n = 5): QueryResult => {
  const all = [
    { d0: "review", d0Label: "بررسی", m0: 120 },
    { d0: "fix", d0Label: "اصلاح مدارک", m0: 90 },
    { d0: "register", d0Label: "ثبت", m0: 150 },
    { d0: "approve", d0Label: "تأیید", m0: 60 },
    { d0: "pay", d0Label: "پرداخت", m0: 45 },
  ];
  const rows = Array.from({ length: n }, (_, i) => (i < all.length ? all[i] : { d0: `s${i}`, d0Label: `مرحلهٔ ${i}`, m0: 10 }));
  return {
    dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
    columns: [
      { key: "d0", label: "مرحله", role: "dimension", type: "select", field: "stage", masked: false },
      { key: "m0", label: "تعداد", role: "measure", type: "number", agg: "count", format: "integer", masked: false },
    ],
    rows, stages, truncated: false, cached: false, elapsedMs: 1, warnings: [],
  };
};

describe("a funnel", () => {
  it("keeps the stages' order, not the values' (a later step with more items does not jump ahead)", () => {
    const o: any = buildOption(stagesResult(["register", "review", "approve", "fix", "pay"]), "funnel");
    const s = o.series[0];
    expect(s.sort).toBe("none");
    expect(s.data.map((d: any) => d.name)).toEqual(["ثبت", "بررسی", "تأیید", "اصلاح مدارک", "پرداخت"]);
    // widths by value: the largest stage is full width (ECharts' own max is 100)
    expect(s.max).toBe(150);
    expect(s.min).toBe(0);
  });

  it("without stages keeps the order the rows are listed in", () => {
    const o: any = buildOption(stagesResult(null), "funnel");
    expect(o.series[0].sort).toBe("none");
    expect(o.series[0].data.map((d: any) => d.name)).toEqual(["بررسی", "اصلاح مدارک", "ثبت", "تأیید", "پرداخت"]);
  });

  it("shows the conversion from the first stage and from the one before it", () => {
    const o: any = buildOption(stagesResult(["register", "review", "approve", "fix", "pay"]), "funnel");
    const label = o.series[0].label.formatter;
    const tip = o.tooltip.formatter;
    const at = (i: number) => ({ name: o.series[0].data[i].name, value: o.series[0].data[i].value, dataIndex: i });
    expect(label(at(0))).toBe("ثبت  ۱۵۰");
    expect(label(at(2))).toBe("تأیید  ۶۰  (۴۰٪)");
    expect(tip(at(0))).toBe("ثبت: ۱۵۰");
    // approval: 60 of the 150 registered, 50% of the 120 reviewed
    expect(tip(at(2))).toBe("تأیید: ۶۰<br/>نسبت به «ثبت»: ۴۰٪<br/>نسبت به «بررسی»: ۵۰٪");
    // more than the stage before it (the rework step): over 100%, as it is
    expect(tip(at(3))).toBe("اصلاح مدارک: ۹۰<br/>نسبت به «ثبت»: ۶۰٪<br/>نسبت به «تأیید»: ۱۵۰٪");
  });

  it("draws two to ten stages, and never the top groups of a cut list", () => {
    expect(fittingTypes(stagesResult(null, 10))).toContain("funnel");
    expect(buildOption(stagesResult(null, 10), "funnel")).not.toBeNull();
    expect(fittingTypes(stagesResult(null, 11))).not.toContain("funnel");
    expect(buildOption(stagesResult(null, 11), "funnel")).toBeNull();
    expect(fittingTypes(stagesResult(null, 1))).not.toContain("funnel");
    const cut = { ...stagesResult(null), truncated: true };
    expect(fittingTypes(cut)).not.toContain("funnel");
    expect(buildOption(cut, "funnel")).toBeNull();
    // the other part-to-whole charts still take them (they fold the rest into «سایر»)
    expect(fittingTypes(stagesResult(null, 11))).toContain("pie");
  });
});
