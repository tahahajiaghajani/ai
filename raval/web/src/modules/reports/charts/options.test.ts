// Chart options: axis labels stay inside the card, funnels keep their stages, gauges show their goals, bubbles their sizes.
// Run: npx vitest run src/modules/reports
import { describe, expect, it } from "vitest";
import type { QueryResult } from "../api";
import { BUBBLE_MAX, BUBBLE_MIN, bubbleSize, buildOption, CONTAIN_LABELS, fittingTypes, MUTED, SERIES, STATUS, STATUS_SOFT } from "./options";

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

// SLA compliance this month: 92% against a 95% target, red below 90%
const compliance = (v: number, format = "percent"): QueryResult => ({
  dataset: "system:tasks", datasetLabel: "کارها", noun: "کار",
  columns: [{ key: "m0", label: "انجام در مهلت", role: "measure", type: "number", agg: "avg", format, masked: false }],
  rows: [{ m0: v }], totals: { m0: v }, truncated: false, cached: false, elapsedMs: 1, warnings: [],
});

describe("a gauge", () => {
  it("with a goal draws its red, amber and green track, the bar in the colour of where the value stands, and the target", () => {
    const o: any = buildOption(compliance(0.92), "gauge", { goals: { m0: { target: 0.95, critical: 0.9 } } });
    const [arc, mark] = o.series;
    expect([arc.min, arc.max]).toEqual([0, 1]);
    expect(arc.axisLine.lineStyle.color.map((c: [number, string]) => c[1])).toEqual([STATUS_SOFT.critical, STATUS_SOFT.warning, STATUS_SOFT.good]);
    expect(arc.axisLine.lineStyle.color[0][0]).toBeCloseTo(0.9);
    expect(arc.progress.itemStyle.color).toBe(STATUS.warning);
    expect(arc.data[0]).toEqual({ value: 0.92, name: "انجام در مهلت · هدف ۹۵٪" });
    // the target's mark: a pointer that stays at 95% whatever the value
    expect(mark.pointer.show).toBe(true);
    expect(mark.data[0].value).toBe(0.95);
    expect([mark.min, mark.max]).toEqual([0, 1]);
    expect(mark.silent).toBe(true);
  });

  it("is green once the target is met, and red past the red line", () => {
    const at = (v: number) => (buildOption(compliance(v), "gauge", { goals: { m0: { target: 0.95, critical: 0.9 } } }) as any).series[0].progress.itemStyle.color;
    expect(at(0.97)).toBe(STATUS.good);
    expect(at(0.85)).toBe(STATUS.critical);
  });

  it("of a count stands on the goal's scale, not always four-fifths full", () => {
    const loans = compliance(37, "integer");
    const plain: any = buildOption(loans, "gauge");
    expect(plain.series).toHaveLength(1);
    expect([plain.series[0].min, plain.series[0].max]).toEqual([0, 50]);
    const planned: any = buildOption(loans, "gauge", { goals: { m0: { target: 120, min: 0, max: 150 } } });
    expect([planned.series[0].min, planned.series[0].max]).toEqual([0, 150]);
    expect(planned.series[0].progress.itemStyle.color).toBe(STATUS.critical);
    expect(planned.series[1].data[0].value).toBe(120);
    // a target beyond the scale is marked at its end
    const beyond: any = buildOption(loans, "gauge", { goals: { m0: { target: 400, max: 150 } } });
    expect(beyond.series[1].data[0].value).toBe(150);
  });

  it("without a target keeps its single colour and draws no mark", () => {
    const o: any = buildOption(compliance(0.92), "gauge", { goals: { m0: { min: 0.5, max: 1 } } });
    expect(o.series).toHaveLength(1);
    expect(o.series[0].min).toBe(0.5);
    expect(o.series[0].axisLine.lineStyle.color).toEqual([[1, "#e3edf9"]]);
    expect(o.series[0].data[0].name).toBe("انجام در مهلت");
  });
});

// branches by their number of loans (x), approval rate (y) and the loans' total amount (size): 400, 100, 25, 0 and −5
// million, then a few million each
const AMOUNTS = [400, 100, 25, 0, -5];
const branches = (n: number, third: "currency" | "date" = "currency"): QueryResult => ({
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [
    { key: "d0", label: "شعبه", role: "dimension", type: "unit", field: "branch", masked: false },
    { key: "m0", label: "تعداد", role: "measure", type: "number", agg: "count", format: "integer", masked: false },
    { key: "m1", label: "نرخ تأیید", role: "measure", type: "number", agg: "avg", format: "percent", masked: false },
    third === "date"
      ? { key: "m2", label: "آخرین ثبت", role: "measure", type: "date", agg: "max", format: "date", masked: false }
      : { key: "m2", label: "مجموع مبلغ", role: "measure", type: "number", agg: "sum", format: "currency", masked: false },
  ],
  rows: Array.from({ length: n }, (_, i) => ({
    d0: `b${i}`, d0Label: `شعبهٔ ${i + 1}`, m0: 10 + i, m1: 0.5 + i / 100,
    m2: third === "date" ? "1405-01-01" : (AMOUNTS[i] ?? 1 + (i % 3)) * 1e6,
  })),
  truncated: false, cached: false, elapsedMs: 1, warnings: [],
});

describe("a bubble chart", () => {
  it("draws the third measure as the bubble's area: its diameter by the square root, kept between the smallest and largest size", () => {
    expect(bubbleSize(400, 400)).toBe(BUBBLE_MAX);
    expect(bubbleSize(100, 400)).toBe(BUBBLE_MAX / 2);
    expect(bubbleSize(25, 400)).toBe(BUBBLE_MAX / 4);
    expect(bubbleSize(1, 400)).toBe(BUBBLE_MIN);
    expect(bubbleSize(0, 400)).toBe(BUBBLE_MIN);
    expect(bubbleSize(-5, 400)).toBe(BUBBLE_MIN);
    expect(bubbleSize(null, 400)).toBe(BUBBLE_MIN);
    expect(bubbleSize(3, 0)).toBe(BUBBLE_MIN);
  });

  it("puts the first two measures on the axes and colours each branch, the largest first", () => {
    const o: any = buildOption(branches(5), "bubble");
    expect(o.xAxis.name).toBe("تعداد");
    expect(o.yAxis.name).toBe("نرخ تأیید");
    expect(o.series.map((s: any) => s.name)).toEqual(["شعبهٔ 1", "شعبهٔ 2", "شعبهٔ 3", "شعبهٔ 4", "شعبهٔ 5"]);
    expect(o.series.map((s: any) => s.itemStyle.color)).toEqual(SERIES.slice(0, 5));
    expect(o.series.map((s: any) => s.data[0].symbolSize)).toEqual([BUBBLE_MAX, BUBBLE_MAX / 2, BUBBLE_MAX / 4, BUBBLE_MIN, BUBBLE_MIN]);
    expect(o.series[1].data[0].value).toEqual([11, 0.51, 100e6]);
    expect(o.legend.show).not.toBe(false);
    // what the size stands for, on a printed chart too
    expect(o.graphic[0].style.text).toBe("اندازهٔ حباب: مجموع مبلغ");
  });

  it("shows all three values in the tooltip, each in its own format", () => {
    const o: any = buildOption(branches(5), "bubble");
    const d = o.series[1].data[0];
    expect(o.tooltip.formatter({ name: d.name, value: d.value })).toBe("شعبهٔ 2<br/>تعداد: ۱۱<br/>نرخ تأیید: ۵۱٪<br/>مجموع مبلغ: ۱۰۰٬۰۰۰٬۰۰۰ ریال");
  });

  it("of more than eight branches colours the seven largest and draws the rest grey as «سایر», under them", () => {
    const o: any = buildOption(branches(12), "bubble");
    expect(o.series).toHaveLength(8);
    expect(o.series.slice(0, 7).map((s: any) => s.itemStyle.color)).toEqual(SERIES.slice(0, 7));
    const rest = o.series[7];
    expect(rest.name).toBe("سایر");
    expect(rest.itemStyle.color).toBe(MUTED);
    expect(rest.data).toHaveLength(5);
    expect(rest.z).toBeLessThan(2);
  });

  it("needs three numeric measures and at most one grouping (as the server's advisor)", () => {
    expect(fittingTypes(branches(5))).toEqual(expect.arrayContaining(["bubble", "scatter", "radar"]));
    // the latest date of a branch is no axis of a point
    const dated = branches(5, "date");
    expect(fittingTypes(dated)).not.toContain("bubble");
    expect(fittingTypes(dated)).not.toContain("radar");
    expect(fittingTypes(dated)).toContain("scatter");
    expect(buildOption(dated, "bubble")).toBeNull();
    const two = { ...branches(5), columns: branches(5).columns.slice(0, 3) };
    expect(fittingTypes(two)).not.toContain("bubble");
    const grouped = { ...branches(5), columns: [{ key: "d1", label: "نوع وام", role: "dimension" as const, type: "select", masked: false }, ...branches(5).columns] };
    expect(fittingTypes(grouped)).not.toContain("bubble");
  });
});
