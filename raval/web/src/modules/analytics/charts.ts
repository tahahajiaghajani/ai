import type { EChartsOption } from "echarts";
import { faNum } from "@/lib/persian";
import { fmt, fmtCompact } from "@/modules/reports/format";
import { CONTAIN_LABELS, FONT, GRID, MUTED, SEQ, SERIES, SURFACE, TEXT, TEXT2 } from "@/modules/reports/charts/options";
import type { Forecast, Mining, MiningEdge } from "./api";

/** The text on a tag of the reports' warning amber (STATUS.warning), on which white cannot be read. */
export const WARNING_INK = "#5c3d00";

const START = "__start__";
const END = "__end__";

/**
 * Directly-follows graph laid out in layers from the start (right) to the end (left): breadth-first levels over the
 * most frequent transitions, nodes of a level stacked by frequency. Edge width = frequency; in performance mode the
 * edge carries the mean transition time and darker means slower.
 */
export function dfgOption(m: Mining, mode: "frequency" | "performance"): EChartsOption {
  const nodes = [
    { id: START, name: "شروع", count: m.summary.cases, kind: "start" },
    ...m.nodes.map((n) => ({ id: n.id, name: n.name, count: n.count, kind: "activity" })),
    ...(m.edges.some((e) => e.target === END) ? [{ id: END, name: "پایان", count: m.summary.completed, kind: "end" }] : []),
  ];
  const out = new Map<string, MiningEdge[]>();
  for (const e of m.edges) {
    if (!out.has(e.source)) out.set(e.source, []);
    out.get(e.source)!.push(e);
  }
  const level = new Map<string, number>([[START, 0]]);
  const queue = [START];
  while (queue.length) {
    const x = queue.shift()!;
    for (const e of [...(out.get(x) ?? [])].sort((a, b) => b.count - a.count)) {
      if (e.target === END || level.has(e.target)) continue;
      level.set(e.target, level.get(x)! + 1);
      queue.push(e.target);
    }
  }
  for (const n of nodes) if (!level.has(n.id) && n.id !== END) level.set(n.id, 1);
  const maxLevel = Math.max(1, ...[...level.values()]);
  level.set(END, maxLevel + 1);
  const byLevel = new Map<number, typeof nodes>();
  for (const n of nodes) {
    const l = level.get(n.id)!;
    if (!byLevel.has(l)) byLevel.set(l, []);
    byLevel.get(l)!.push(n);
  }
  const pos = new Map<string, { x: number; y: number }>();
  for (const [l, list] of byLevel) {
    list.sort((a, b) => b.count - a.count);
    list.forEach((n, i) => pos.set(n.id, { x: (maxLevel + 1 - l) * 230, y: (i - (list.length - 1) / 2) * 110 }));
  }
  const maxCount = Math.max(1, ...m.edges.map((e) => e.count));
  const slowest = Math.max(1e-9, ...m.edges.map((e) => e.meanHours ?? 0));
  const loops = new Map(m.edges.filter((e) => e.source === e.target).map((e) => [e.source, e.count]));
  const heat = (h?: number) => SEQ[Math.min(SEQ.length - 1, 2 + Math.round(((h ?? 0) / slowest) * (SEQ.length - 3)))];
  return {
    textStyle: { fontFamily: FONT },
    tooltip: {
      confine: true,
      textStyle: { fontFamily: FONT, color: TEXT },
      extraCssText: "direction: rtl; text-align: right;",
      formatter: (p: any) => {
        if (p.dataType === "edge") {
          const e: MiningEdge = p.data.edge;
          return `${p.data.sourceName} ← ${p.data.targetName}<br/>${faNum(e.count)} بار در ${faNum(e.cases)} پرونده<br/>میانگین فاصله: ${fmt(e.meanHours, "hours")} · میانه: ${fmt(e.medianHours, "hours")}`;
        }
        const n = m.nodes.find((x) => x.id === p.data.id);
        if (!n) return p.name;
        return `${n.name}<br/>${faNum(n.count)} بار در ${faNum(n.cases)} پرونده<br/>میانگین انجام: ${fmt(n.meanHours, "hours")} · انتظار پیش از آن: ${fmt(n.meanWaitHours, "hours")}${n.reworkCases ? `<br/>دوباره‌کاری در ${faNum(n.reworkCases)} پرونده` : ""}`;
      },
    },
    series: [{
      type: "graph",
      layout: "none",
      roam: true,
      draggable: false,
      edgeSymbol: ["none", "arrow"],
      edgeSymbolSize: 8,
      emphasis: { focus: "adjacency" },
      data: nodes.map((n) => ({
        id: n.id,
        name: n.name,
        ...pos.get(n.id)!,
        symbol: n.kind === "activity" ? "roundRect" : "circle",
        symbolSize: n.kind === "activity" ? [Math.min(190, 56 + n.name.length * 7), 44] : 30,
        itemStyle: n.kind === "activity" ? { color: "#eef5fd", borderColor: SERIES[0], borderWidth: 1.5 } : { color: n.kind === "start" ? SERIES[2] : TEXT2, borderColor: SURFACE, borderWidth: 2 },
        label: {
          show: true,
          position: n.kind === "activity" ? "inside" : "bottom",
          color: TEXT,
          fontFamily: FONT,
          formatter: n.kind === "activity" ? `{b}\n${faNum(n.count)}${loops.has(n.id) ? ` · ↻ ${faNum(loops.get(n.id)!)}` : ""}` : "{b}",
        },
      })),
      links: m.edges.filter((e) => e.source !== e.target).map((e) => {
        const back = (level.get(e.target) ?? 0) <= (level.get(e.source) ?? 0);
        return {
          source: e.source,
          target: e.target,
          edge: e,
          sourceName: nodes.find((n) => n.id === e.source)?.name,
          targetName: nodes.find((n) => n.id === e.target)?.name,
          lineStyle: {
            width: 1 + (5 * e.count) / maxCount,
            color: mode === "performance" ? heat(e.meanHours) : "#9aa4b2",
            curveness: back ? 0.4 : 0.08,
            opacity: 0.9,
          },
          label: {
            show: true,
            fontFamily: FONT,
            fontSize: 11,
            color: TEXT2,
            formatter: mode === "frequency" ? faNum(e.count) : fmt(e.meanHours, "hours"),
          },
        };
      }),
    }],
  } as EChartsOption;
}

/** History (solid), forecast (dashed: a projection) and its 80% / 95% prediction intervals as washes. */
export function forecastOption(f: Forecast): EChartsOption {
  const n = f.history.length;
  const labels = [...f.history.map((h) => h.label), ...f.forecast.map((p) => p.label)];
  const pad = f.history.map(() => null);
  const actual = [...f.history.map((h) => h.value), ...f.forecast.map(() => null)];
  const predicted = [...f.history.map((h, i) => (i === n - 1 ? h.value : null)), ...f.forecast.map((p) => p.value)];
  const band = (lo: (p: Forecast["forecast"][number]) => number, hi: (p: Forecast["forecast"][number]) => number) => ({
    lower: [...pad, ...f.forecast.map(lo)],
    width: [...pad, ...f.forecast.map((p) => hi(p) - lo(p))],
  });
  const b95 = band((p) => p.lower95, (p) => p.upper95);
  const b80 = band((p) => p.lower80, (p) => p.upper80);
  const hidden = { type: "line" as const, symbol: "none", lineStyle: { opacity: 0 }, areaStyle: { opacity: 0 }, itemStyle: { color: SERIES[1] }, silent: true };
  return {
    textStyle: { fontFamily: FONT, color: TEXT2 },
    color: [SERIES[0], SERIES[1]],
    legend: { top: 0, right: 0, align: "right", itemWidth: 12, itemHeight: 8, data: ["واقعی", "پیش‌بینی", "بازهٔ ۸۰٪", "بازهٔ ۹۵٪"], textStyle: { color: TEXT2, fontFamily: FONT } },
    grid: { left: 12, right: 12, top: 40, bottom: 8, ...CONTAIN_LABELS },
    tooltip: {
      trigger: "axis",
      confine: true,
      textStyle: { fontFamily: FONT, color: TEXT },
      extraCssText: "direction: rtl; text-align: right;",
      formatter: (ps: any) => {
        const i = ps[0]?.dataIndex ?? 0;
        if (i < n) return `${labels[i]}: ${fmtCompact(f.history[i].value)}`;
        const p = f.forecast[i - n];
        return `${labels[i]}<br/>پیش‌بینی: ${fmtCompact(p.value)}<br/>بازهٔ ۸۰٪: ${fmtCompact(p.lower80)} تا ${fmtCompact(p.upper80)}<br/>بازهٔ ۹۵٪: ${fmtCompact(p.lower95)} تا ${fmtCompact(p.upper95)}`;
      },
    },
    xAxis: { type: "category", data: labels, inverse: true, axisTick: { show: false }, axisLine: { lineStyle: { color: GRID } }, axisLabel: { color: TEXT2, fontFamily: FONT, hideOverlap: true } },
    yAxis: { type: "value", position: "right", splitLine: { lineStyle: { color: GRID } }, axisLabel: { color: TEXT2, fontFamily: FONT, formatter: (v: number) => fmtCompact(v) } },
    series: [
      { ...hidden, name: "بازهٔ ۹۵٪", data: b95.lower, stack: "b95" },
      { ...hidden, name: "بازهٔ ۹۵٪", data: b95.width, stack: "b95", areaStyle: { color: SERIES[1], opacity: 0.08 }, itemStyle: { color: SERIES[1] } },
      { ...hidden, name: "بازهٔ ۸۰٪", data: b80.lower, stack: "b80" },
      { ...hidden, name: "بازهٔ ۸۰٪", data: b80.width, stack: "b80", areaStyle: { color: SERIES[1], opacity: 0.16 }, itemStyle: { color: SERIES[1] } },
      { name: "واقعی", type: "line", data: actual, showSymbol: false, lineStyle: { width: 2, color: SERIES[0] }, itemStyle: { color: SERIES[0] } },
      { name: "پیش‌بینی", type: "line", data: predicted, symbol: "circle", symbolSize: 6, lineStyle: { width: 2, type: "dashed", color: SERIES[1] }, itemStyle: { color: SERIES[1], borderColor: SURFACE, borderWidth: 2 } },
    ],
  } as EChartsOption;
}

export { MUTED };
