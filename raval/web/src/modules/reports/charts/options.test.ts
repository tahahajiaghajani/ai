// Chart options: axis labels stay inside the card, funnels keep their stages, gauges show their goals, bubbles their sizes,
// two units their two value axes, series and categories the colours their visual gives. Run: npx vitest run src/modules/reports
import { describe, expect, it } from "vitest";
import type { QueryResult, ResultColumn } from "../api";
import {
  axisFree, BUBBLE_MAX, BUBBLE_MIN, bubbleSize, buildOption, changeSeries, colorTargets, CONTAIN_LABELS, fittingTypes, MUTED, ORDINAL, SCALE_ROOM, SERIES,
  seriesPlan, STATUS, STATUS_SOFT, TEXT,
} from "./options";
import { INK, WHITE } from "./colors";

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

  it("show each of up to eight upright groups' labels (ECharts' spacing hid the middle one of three long unit names)", () => {
    const units: any = buildOption({ ...monthly, rows: monthly.rows.slice(0, 3) }, "bar");
    expect(units.xAxis.axisLabel).toMatchObject({ interval: 0, hideOverlap: true, rotate: 0 });
    // more groups are turned and spaced as ECharts finds room
    expect((buildOption(monthly, "bar") as any).xAxis.axisLabel.interval).toBeUndefined();
  });

  it("of a heatmap leave its colour scale a row under the x axis (its handles' «۰» and «۱» read as more impacts)", () => {
    const risks: QueryResult = {
      ...monthly,
      columns: [
        { key: "d0", label: "اثر", role: "dimension", type: "number", masked: false },
        { key: "d1", label: "احتمال", role: "dimension", type: "number", masked: false },
        monthly.columns[1],
      ],
      rows: [[4, 5], [4, 4], [3, 3]].map(([x, y]) => ({ d0: x, d0Label: String(x), d1: y, d1Label: String(y), m0: 1 })),
    };
    const o: any = buildOption(risks, "heatmap");
    expect(o.visualMap).toMatchObject({ orient: "horizontal", bottom: 0, calculable: true });
    expect(o.grid).toMatchObject({ bottom: SCALE_ROOM, ...CONTAIN_LABELS });
    // in 56 pixels the handles' values stood in one row with the axis's labels
    expect(SCALE_ROOM).toBeGreaterThan(56);
  });
});

describe("value axes", () => {
  const hours: ResultColumn = { key: "m0", label: "میانگین زمان چرخه", role: "measure", type: "number", agg: "avg", format: "hours", masked: false };

  it("never tick between two whole numbers of a count (the demo's risks read «۰٫۲», «۰٫۴» … of a risk)", () => {
    const one: any = buildOption({ ...monthly, rows: monthly.rows.map((r) => ({ ...r, m0: 1 })) }, "stacked");
    expect(one.yAxis.minInterval).toBe(1);
    expect(one.yAxis.max).toBeUndefined();
    expect((buildOption(monthly, "hbar") as any).xAxis.minInterval).toBe(1);
  });

  it("of a duration tick at its labels' tenths and span half an hour at least: cases of seconds lie flat at the foot", () => {
    // seven labels «۰ ساعت» stood beside a line that seemed to swing
    const cycles: QueryResult = { ...monthly, columns: [monthly.columns[0], hours], rows: monthly.rows.map((r, i) => ({ ...r, m0: 0.0005 * (i + 1) })) };
    const o: any = buildOption(cycles, "line");
    expect(o.yAxis.minInterval).toBe(0.1);
    expect(o.yAxis.max({ min: 0, max: 0.0045 })).toBe(0.5);
    expect(o.yAxis.max({ min: 0, max: 30 })).toBe(30);
    expect(o.yAxis.axisLabel.formatter(0.1)).toBe("۰٫۱ ساعت");
  });

  it("of amounts and decimals are ECharts' own", () => {
    const amounts: any = buildOption({ ...monthly, columns: [monthly.columns[0], { ...hours, label: "مبلغ", agg: "sum", format: "currency" }] }, "bar");
    expect(amounts.yAxis.minInterval).toBeUndefined();
    expect(amounts.yAxis.max).toBeUndefined();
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

// the loans of each month: their total amount (rial), their number, and more measures as a test needs them
const measure = (key: string, label: string, agg: string, format: string): ResultColumn =>
  ({ key, label, role: "measure", type: "number", agg, format, masked: false });
const AMOUNT = measure("m0", "مجموع مبلغ", "sum", "currency");
const COUNT = measure("m1", "تعداد", "count", "integer");
const loans = (...extra: ResultColumn[]): QueryResult => ({
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [{ key: "d0", label: "ماه", role: "dimension", type: "text", bucket: "jalali_month", masked: false }, AMOUNT, COUNT, ...extra],
  rows: ["فروردین", "اردیبهشت", "خرداد"].map((m, i) => ({
    d0: `1404-0${i + 1}`, d0Label: `${m} ۱۴۰۴`, m0: (20 + i) * 1e9, m1: 40 + i, m2: (2 + i) * 1e8, m3: 0.9 - i / 10,
  })),
  truncated: false, cached: false, elapsedMs: 1, warnings: [],
});
const drawn = (o: any) => o.series.map((s: any) => [s.name, s.type, s.yAxisIndex ?? 0]);

describe("a bar, line or area chart of two units", () => {
  it("draws the second unit as a line against a second value axis on the left", () => {
    const o: any = buildOption(loans(), "bar");
    expect(o.yAxis.map((a: any) => a.position)).toEqual(["right", "left"]);
    expect(o.yAxis[0].axisLabel.formatter(2e10)).toBe("۲۰ میلیارد ریال");
    expect(o.yAxis[1].axisLabel.formatter(40)).toBe("۴۰");
    // the second axis's ticks at the first one's lines, which alone are drawn
    expect(o.yAxis[1]).toMatchObject({ alignTicks: true, splitLine: { show: false } });
    expect(drawn(o)).toEqual([["مجموع مبلغ", "bar", 0], ["تعداد", "line", 1]]);
    // each value in its own format, whichever axis; the legend names the measures against the second axis
    expect(o.series[0].tooltip.valueFormatter(2e10)).toBe("۲۰٬۰۰۰٬۰۰۰٬۰۰۰ ریال");
    expect(o.series[1].tooltip.valueFormatter(42)).toBe("۴۲");
    expect(o.legend.formatter("تعداد")).toBe("تعداد (محور چپ)");
    expect(o.legend.formatter("مجموع مبلغ")).toBe("مجموع مبلغ");
    // a line chart's main measure is a line too
    expect(drawn(buildOption(loans(), "line"))).toEqual([["مجموع مبلغ", "line", 0], ["تعداد", "line", 1]]);
  });

  it("draws each measure as the visual says: its mark and its axis", () => {
    const swapped: any = buildOption(loans(), "bar", { series: { m0: { type: "line", axis: "left" }, m1: { type: "bar", axis: "right" } } });
    expect(drawn(swapped)).toEqual([["مجموع مبلغ", "line", 1], ["تعداد", "bar", 0]]);
    expect(swapped.yAxis[0].axisLabel.formatter(40)).toBe("۴۰");
    expect(swapped.yAxis[1].axisLabel.formatter(2e10)).toBe("۲۰ میلیارد ریال");
    // one unit on two axes: the average loan (millions) beside the total (billions) on its own scale
    const AVERAGE = measure("m2", "میانگین مبلغ", "avg", "currency");
    const split: any = buildOption(loans(AVERAGE), "bar", { series: { m0: { axis: "right" }, m1: { hidden: true }, m2: { axis: "left", type: "bar" } } });
    expect(drawn(split)).toEqual([["مجموع مبلغ", "bar", 0], ["میانگین مبلغ", "bar", 1]]);
    // all of one side: a single axis there
    const left: any = buildOption(loans(), "bar", { series: { m0: { axis: "left" }, m1: { hidden: true } } });
    expect(left.yAxis.position).toBe("left");
    expect(drawn(left)).toEqual([["مجموع مبلغ", "line", 0]]);
  });

  it("keeps one unit on an axis: a measure asked onto another unit's axis goes to the free one, a third unit waits for one", () => {
    const plan = (s: any, ...extra: ResultColumn[]) => seriesPlan(loans(...extra), "bar", { series: s }).map((p) => `${p.measure.key}:${p.axis}`);
    // asked onto one axis, the first keeps it and the other takes the free one
    expect(plan({ m0: { axis: "right" }, m1: { axis: "right" } })).toEqual(["m0:right", "m1:left"]);
    const RATE = measure("m3", "نرخ تأیید", "avg", "percent");
    expect(plan({}, RATE)).toEqual(["m0:right", "m1:left"]);
    // hiding one frees its axis
    expect(plan({ m1: { hidden: true } }, RATE)).toEqual(["m0:right", "m3:left"]);
    // were all hidden, all would be drawn
    expect(plan({ m0: { hidden: true }, m1: { hidden: true } })).toEqual(["m0:right", "m1:left"]);
    // an axis is free for a measure of its unit or when no other unit is on it
    const p = seriesPlan(loans(RATE), "bar");
    expect([axisFree(p, "right", AMOUNT), axisFree(p, "left", AMOUNT), axisFree(p, "left", RATE), axisFree(p, "left", COUNT)]).toEqual([true, false, false, true]);
  });

  it("changes one measure and keeps the others as they are drawn", () => {
    const AVERAGE = measure("m2", "میانگین مبلغ", "avg", "currency");
    // the average off the total's axis: the total stays on the right, the number keeps its line on the left
    const moved = changeSeries(loans(AVERAGE), "bar", {}, "m2", { axis: "left" });
    expect(moved).toEqual({ m0: { type: "bar", axis: "right" }, m1: { type: "line", axis: "left" }, m2: { type: "bar", axis: "left" } });
    // which cannot be drawn: the left axis holds the number
    expect(seriesPlan(loans(AVERAGE), "bar", { series: moved }).map((p) => `${p.measure.key}:${p.axis}`)).toEqual(["m0:right", "m1:left", "m2:right"]);
    // hidden stays hidden, and given an axis a hidden measure is shown
    const hidden = changeSeries(loans(), "bar", {}, "m1", { hidden: true });
    expect(hidden).toEqual({ m0: { type: "bar", axis: "right" }, m1: { type: "line", axis: "left", hidden: true } });
    expect(changeSeries(loans(), "bar", { series: hidden }, "m0", { type: "line" })).toEqual({ m0: { type: "line", axis: "right" }, m1: { hidden: true } });
    expect(changeSeries(loans(), "bar", { series: hidden }, "m1", { axis: "left" })).toEqual({ m0: { type: "bar", axis: "right" }, m1: { axis: "left" } });
  });

  it("is not drawn so for one measure chosen, a stacked chart, two groupings or horizontal bars: one unit, one axis", () => {
    const one: any = buildOption(loans(), "bar", { measure: "m1" });
    expect(one.yAxis.position).toBe("right");
    expect(drawn(one)).toEqual([["تعداد", "bar", 0]]);
    expect(drawn(buildOption(loans(), "bar", { stacked: true }))).toEqual([["مجموع مبلغ", "bar", 0]]);
    const flat: any = buildOption(loans(), "hbar");
    expect(flat.xAxis.inverse).toBe(true);
    expect(drawn(flat)).toEqual([["مجموع مبلغ", "bar", 0]]);
    const twice: QueryResult = { ...loans(), columns: [{ key: "d1", label: "نوع", role: "dimension", type: "select", masked: false }, ...loans().columns] };
    expect(Array.isArray((buildOption(twice, "bar") as any).yAxis)).toBe(false);
  });
});

// the colours of the tokens on a light surface, and of those that change on a dark one
const C = { error: "#dc3c3d", warning: "#fbb315", success: "#0aac23", info: "#1b64be", neutral: "#8c8c8c", violet: "#6a4ce2" };
const DARK = { info: "#338ced", violet: "#9887ef", slots: ["#338ced", "#e76624", "#00a888"] };

const count = (key: string, label: string): ResultColumn => ({ key, label, role: "measure", type: "number", agg: "count", format: "integer", masked: false });
// risks of three categories by level, a measure per level (the demo's project dashboard)
const risks: QueryResult = {
  dataset: "form:risk", datasetLabel: "ثبت و پایش ریسک", noun: "ریسک",
  columns: [{ key: "d0", label: "دسته", role: "dimension", type: "select", masked: false }, count("m0", "بحرانی"), count("m1", "بالا"), count("m2", "متوسط")],
  rows: ["فنی", "مالی", "حقوقی"].map((c, i) => ({ d0: `c${i}`, d0Label: c, m0: i + 1, m1: 2, m2: 3 })),
  truncated: false, cached: false, elapsedMs: 1, warnings: [],
};
// loans of three branches, one measure
const byBranch = (rows = [["tehran", "تهران", 12], ["isfahan", "اصفهان", 7], ["ahvaz", "اهواز", 3]] as [string | null, string, number][]): QueryResult => ({
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [{ key: "d0", label: "شعبه", role: "dimension", type: "select", masked: false }, count("m0", "تعداد")],
  rows: rows.map(([d0, label, m0]) => ({ d0, d0Label: label, m0, ...(label === "سایر" ? { isOther: true } : {}) })),
  truncated: false, cached: false, elapsedMs: 1, warnings: [],
});
// loans of two branches by status (a second grouping): its values' raw keys, not their labels
const STATUSES = [["approved", "تأیید شده"], ["pending", "در انتظار"], ["rejected", "رد شده"]];
const byStatus = (statuses = STATUSES): QueryResult => ({
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [
    { key: "d0", label: "شعبه", role: "dimension", type: "select", masked: false },
    { key: "d1", label: "وضعیت", role: "dimension", type: "select", masked: false },
    count("m0", "تعداد"),
  ],
  rows: ["تهران", "اصفهان"].flatMap((b) => statuses.map(([d1, label], i) => ({ d0: b, d0Label: b, d1, d1Label: label, m0: 20 - i }))),
  truncated: false, cached: false, elapsedMs: 1, warnings: [],
});
const colorOf = (o: any, name: string) => o.series.find((s: any) => s.name === name)?.itemStyle?.color;
const own = (data: any[]) => data.map((d) => (d && typeof d === "object" ? d.itemStyle?.color ?? null : null));

describe("a visual's colours", () => {
  it("give a measure's series its token — its bars, its line and points (which the legend shows) —, the rest their slots", () => {
    for (const type of ["bar", "stacked", "hbar"]) {
      const o: any = buildOption(risks, type, { colors: { m0: "error", m1: "warning" } });
      expect(o.series.map((s: any) => s.itemStyle.color), type).toEqual([C.error, C.warning, SERIES[2]]);
    }
    const line: any = buildOption(risks, "line", { colors: { m2: "info" } });
    expect(line.series.map((s: any) => [s.lineStyle.color, s.itemStyle.color])).toEqual([[SERIES[0], SERIES[0]], [SERIES[1], SERIES[1]], [C.info, C.info]]);
    // a measure keeps its colour whichever measures are drawn beside it (the others take the slots of their places)
    const alone: any = buildOption(risks, "bar", { colors: { m2: "info" }, series: { m0: { hidden: true } } });
    expect(alone.series.map((s: any) => [s.name, s.itemStyle.color])).toEqual([["بالا", SERIES[0]], ["متوسط", C.info]]);
  });

  it("take their dark steps on a dark surface, the slots too", () => {
    const o: any = buildOption(risks, "bar", { colors: { m0: "info" }, dark: true });
    expect(o.series.map((s: any) => s.itemStyle.color)).toEqual([DARK.info, ...DARK.slots.slice(1)]);
    const pie: any = buildOption(byBranch(), "pie", { categoryColors: { isfahan: "violet" }, dark: true });
    expect(pie.series[0].data.map((d: any) => d.itemStyle.color)).toEqual([DARK.slots[0], DARK.violet, DARK.slots[2]]);
  });

  it("give a second grouping's series the colour of its value — the raw value, whatever its label —, «سایر» staying grey", () => {
    const o: any = buildOption(byStatus(), "stacked", { colors: { m0: "info" }, categoryColors: { approved: "success", rejected: "error" } });
    expect([colorOf(o, "تأیید شده"), colorOf(o, "رد شده")]).toEqual([C.success, C.error]);
    const at = o.series.findIndex((s: any) => s.name === "در انتظار");
    expect(colorOf(o, "در انتظار")).toBe(SERIES[at]);
    // the measure's colour is not a series' here, nor is a label a value's key
    expect(o.series.map((s: any) => s.itemStyle.color)).not.toContain(C.info);
    expect(colorOf(buildOption(byStatus(), "bar", { categoryColors: { "تأیید شده": "success" } }), "تأیید شده")).not.toBe(C.success);
    // of nine values the smallest two are «سایر», grey whatever colour they have
    const many = byStatus(Array.from({ length: 9 }, (_, i) => [`s${i}`, `وضعیت ${i}`]));
    const folded: any = buildOption(many, "bar", { categoryColors: { s0: "error", s8: "success" } });
    expect(folded.series).toHaveLength(8);
    expect([colorOf(folded, "وضعیت 0"), colorOf(folded, "سایر")]).toEqual([C.error, MUTED]);
    expect(folded.series.map((s: any) => s.itemStyle.color)).not.toContain(C.success);
  });

  it("give each bar of a result of one measure its category's colour, as the PDF does; never beside another series or on a line", () => {
    const visual = { colors: { m0: "info" }, categoryColors: { tehran: "error", ahvaz: "warning", "": "neutral" } };
    for (const type of ["bar", "hbar"]) {
      const o: any = buildOption(byBranch(), type, visual);
      expect(o.series).toHaveLength(1);
      expect(o.series[0].itemStyle.color).toBe(C.info);
      expect(own(o.series[0].data), type).toEqual([C.error, null, C.warning]);
      expect(o.series[0].data[0].value).toBe(12);
    }
    // «سایر» stays grey (its value is none, which the visual colours)
    const folded: any = buildOption(byBranch([["tehran", "تهران", 12], [null, "سایر", 5]]), "bar", visual);
    expect(own(folded.series[0].data)).toEqual([C.error, MUTED]);
    // beside the previous period: the series' colour
    const compared: QueryResult = { ...byBranch(), rows: byBranch().rows.map((r) => ({ ...r, m0Prev: 5 })), comparePeriod: { from: "", to: "", label: "ماه قبل" } as any };
    const prev: any = buildOption(compared, "bar", visual);
    expect(prev.series).toHaveLength(2);
    expect(own(prev.series[0].data)).toEqual([null, null, null]);
    // of more measures, whichever a chart draws: theirs
    const two: QueryResult = { ...byBranch(), columns: [...byBranch().columns, count("m1", "تعداد اقساط")], rows: byBranch().rows.map((r) => ({ ...r, m1: 1 })) };
    const chosen: any = buildOption(two, "bar", { ...visual, measure: "m0" });
    expect(chosen.series).toHaveLength(1);
    expect(own(chosen.series[0].data)).toEqual([null, null, null]);
    const line: any = buildOption(byBranch(), "line", visual);
    expect(own(line.series[0].data)).toEqual([null, null, null]);
    expect(line.series[0].lineStyle.color).toBe(C.info);
  });

  it("give a part of a pie or a donut the colour of its value, the rest their slots and «سایر» grey (the legend draws theirs)", () => {
    for (const type of ["pie", "donut"]) {
      const o: any = buildOption(byBranch(), type, { categoryColors: { isfahan: "success", ahvaz: "error" } });
      expect(o.series[0].data.map((d: any) => [d.name, d.itemStyle.color]), type).toEqual([["تهران", SERIES[0]], ["اصفهان", C.success], ["اهواز", C.error]]);
    }
    const rows = Array.from({ length: 10 }, (_, i) => [`b${i}`, `شعبهٔ ${i}`, 20 - i] as [string, string, number]);
    const folded: any = buildOption(byBranch(rows), "pie", { categoryColors: { b0: "info", b9: "error" } });
    const colors = folded.series[0].data.map((d: any) => d.itemStyle.color);
    expect([colors[0], colors.at(-1), folded.series[0].data.at(-1).name]).toEqual([C.info, MUTED, "سایر"]);
    expect(colors).not.toContain(C.error);
  });

  it("give a funnel's stage the colour of its value, its text white or the ink as reads on it; the others their blues", () => {
    const o: any = buildOption(stagesResult(["register", "review", "approve", "fix", "pay"]), "funnel", { categoryColors: { approve: "warning", pay: "error" } });
    const data = o.series[0].data;
    expect(data.map((d: any) => d.name)).toEqual(["ثبت", "بررسی", "تأیید", "اصلاح مدارک", "پرداخت"]);
    expect(data.map((d: any) => d.itemStyle.color)).toEqual([ORDINAL[0], ORDINAL[1], C.warning, ORDINAL[3], C.error]);
    expect(data.map((d: any) => d.label.color)).toEqual([WHITE, WHITE, INK, WHITE, WHITE]);
    // a light stage of its place keeps the ink, as before
    const ten: any = buildOption(stagesResult(null, 9), "funnel");
    expect(ten.series[0].data.at(-1).label.color).toBe(TEXT);
  });

  it("give a treemap's block, a radar's polygon, a bubble and a flow's node the colour of their value", () => {
    const blocks: any = buildOption(byBranch(), "treemap", { categoryColors: { tehran: "warning", isfahan: "info" } });
    const tiles = blocks.series[0].data;
    expect(tiles.map((d: any) => d.itemStyle.color)).toEqual([C.warning, C.info, SERIES[0]]);
    expect([tiles[0].label.color, tiles[1].label.color, tiles[2].label]).toEqual([INK, WHITE, undefined]);
    const nested: any = buildOption(byStatus(), "treemap", { categoryColors: { "تهران": "error" } });
    const tehran = nested.series[0].data.find((d: any) => d.name === "تهران");
    expect(tehran.itemStyle.color).toBe(C.error);
    expect(tehran.upperLabel.color).toBe(WHITE);
    expect(tehran.children.every((c: any) => c.label.color === WHITE)).toBe(true);
    expect(nested.series[0].data.find((d: any) => d.name === "اصفهان").itemStyle.color).toBe(SERIES[1]);

    const radar: any = buildOption(byStatus(), "radar", { categoryColors: { "اصفهان": "violet" } });
    expect(radar.series[0].data.map((d: any) => [d.name, d.itemStyle.color, d.lineStyle.color])).toEqual([["تهران", SERIES[0], SERIES[0]], ["اصفهان", C.violet, C.violet]]);

    const bubbles: any = buildOption(branches(5), "bubble", { categoryColors: { b1: "error" } });
    expect(bubbles.series.map((s: any) => s.itemStyle.color)).toEqual([SERIES[0], C.error, SERIES[2], SERIES[3], SERIES[4]]);

    const flow: any = buildOption(byStatus(), "sankey", { categoryColors: { "تهران": "info", rejected: "error" } });
    const nodes = Object.fromEntries(flow.series[0].data.map((n: any) => [n.name, n.itemStyle.color]));
    expect(nodes).toEqual({ "تهران": C.info, "اصفهان": SERIES[0], "تأیید شده": SERIES[1], "در انتظار": SERIES[1], "رد شده": C.error });
  });

  it("leave scales as they are: a heatmap's, a gauge's and a calendar's", () => {
    const visual = { colors: { m0: "error" }, categoryColors: { "1": "error", "1405-01-01": "error", c0: "error" } };
    const heat: QueryResult = {
      ...monthly,
      columns: [
        { key: "d0", label: "اثر", role: "dimension", type: "number", masked: false },
        { key: "d1", label: "احتمال", role: "dimension", type: "number", masked: false },
        monthly.columns[1],
      ],
      rows: [[1, 5], [4, 4], [3, 3]].map(([x, y]) => ({ d0: x, d0Label: String(x), d1: y, d1Label: String(y), m0: 1 })),
    };
    const days: QueryResult = {
      ...monthly,
      columns: [{ key: "d0", label: "روز", role: "dimension", type: "date", bucket: "day", masked: false }, monthly.columns[1]],
      rows: ["1405-01-01", "1405-01-02"].map((d, i) => ({ d0: d, d0Label: d, m0: i + 1 })),
    };
    for (const [result, type] of [[heat, "heatmap"], [monthly, "gauge"], [days, "calendar"], [risks, "kpi"]] as const) {
      expect(JSON.stringify(buildOption(result, type, visual)), type).toBe(JSON.stringify(buildOption(result, type)));
      expect(colorTargets(result, type, visual), type).toEqual([]);
    }
  });
});

describe("what a visual can colour", () => {
  it("is each measure drawn of one grouping, with the colour it is drawn in", () => {
    expect(colorTargets(risks, "stacked", { colors: { m1: "warning" } })).toEqual([
      { kind: "measure", key: "m0", label: "بحرانی", color: SERIES[0] },
      { kind: "measure", key: "m1", label: "بالا", color: C.warning },
      { kind: "measure", key: "m2", label: "متوسط", color: SERIES[2] },
    ]);
    // a measure hidden is not drawn; a line's colour is its line's
    expect(colorTargets(risks, "line", { series: { m1: { hidden: true } } }).map((t) => `${t.key}:${t.color}`)).toEqual([`m0:${SERIES[0]}`, `m2:${SERIES[1]}`]);
  });

  it("is, for the bars of a result of one measure, each bar's category too — but not «سایر»", () => {
    const targets = colorTargets(byBranch([["tehran", "تهران", 12], ["isfahan", "اصفهان", 7], [null, "سایر", 5]]), "bar", { categoryColors: { isfahan: "success" } });
    expect(targets).toEqual([
      { kind: "measure", key: "m0", label: "تعداد", color: SERIES[0] },
      { kind: "value", key: "tehran", label: "تهران", color: SERIES[0] },
      { kind: "value", key: "isfahan", label: "اصفهان", color: C.success },
    ]);
    expect(colorTargets(byBranch(), "line").map((t) => t.kind)).toEqual(["measure"]);
  });

  it("is a second grouping's values, keyed by the value, and the parts, stages, blocks, polygons, bubbles and nodes drawn", () => {
    expect(colorTargets(byStatus(), "stacked", { categoryColors: { rejected: "error" } }).map((t) => [t.key, t.label, t.color])).toEqual(
      byStatus().rows.slice(0, 3).map((r) => [r.d1, r.d1Label, r.d1 === "rejected" ? C.error : expect.any(String)]),
    );
    const numbers: QueryResult = { ...byBranch(), columns: [{ key: "d0", label: "سال", role: "dimension", type: "number", masked: false }, count("m0", "تعداد")], rows: [{ d0: 1404, d0Label: "۱۴۰۴", m0: 3 }, { d0: 1405, d0Label: "۱۴۰۵", m0: 4 }] };
    expect(colorTargets(numbers, "pie").map((t) => t.key)).toEqual(["1404", "1405"]);
    expect(colorTargets(stagesResult(null), "funnel").map((t) => t.key)).toEqual(["review", "fix", "register", "approve", "pay"]);
    expect(colorTargets(byBranch(), "treemap").map((t) => t.key)).toEqual(["tehran", "isfahan", "ahvaz"]);
    expect(colorTargets(byStatus(), "radar").map((t) => t.key)).toEqual(["تهران", "اصفهان"]);
    expect(colorTargets(branches(3), "bubble").map((t) => t.key)).toEqual(["b0", "b1", "b2"]);
    expect(colorTargets(byStatus(), "sankey").map((t) => t.key)).toEqual(["تهران", "اصفهان", "approved", "pending", "rejected"]);
    expect(colorTargets(byBranch(), "table")).toEqual([]);
  });
});
