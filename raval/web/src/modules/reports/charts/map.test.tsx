// The map of Iran: a measure by provinces fits it (the server's ChartAdvisor rule), is drawn on the bundled provinces by
// their Persian names with a colour scale in Persian digits, the map is fetched once from the app's own files, and the
// groups it does not draw are said under it. Run: npx vitest run src/modules/reports
import { readFileSync } from "node:fs";
import { act } from "react";
import { createRoot } from "react-dom/client";
import * as echarts from "echarts";
import { afterEach, describe, expect, it, vi } from "vitest";
import { fakeApi, setupDom, waitFor } from "@/modules/process/testing";
import type { QueryResult, ResultColumn } from "../api";
import { CHART_NAMES } from "../format";
import { IRAN_MAP_URL } from "./map";
import { buildOption, fittingTypes, IRAN_MAP, provinceValues } from "./options";
import { ReportChart } from "./ReportChart";

const drawn = vi.hoisted(() => [] as any[]);
vi.mock("echarts-for-react", async () => {
  const React = await import("react");
  return {
    default: (props: { option: unknown }) => {
      drawn.push(props.option);
      return React.createElement("div", { className: "fake-chart" });
    },
  };
});

const MAP = "web/public/maps/iran-provinces.json";
const mapAt = import.meta.url.startsWith("file:") ? new URL("../../../../../" + MAP, import.meta.url) : `${(globalThis as any).process.cwd()}/../${MAP}`;
const geo = () => JSON.parse(readFileSync(mapAt, "utf8"));

const count: ResultColumn = { key: "m0", label: "تعداد درخواست", role: "measure", type: "number", agg: "count", format: "integer", masked: false };
const average: ResultColumn = { key: "m0", label: "میانگین مبلغ", role: "measure", type: "number", agg: "avg", format: "currency", masked: false };

const byGroup = (rows: [unknown, string | null, number][], m: ResultColumn = count): QueryResult => ({
  dataset: "form:loan", datasetLabel: "درخواست وام", noun: "درخواست",
  columns: [{ key: "d0", label: "استان واحد ثبت", role: "dimension", type: "text", masked: false }, m],
  rows: rows.map(([v, l, n]) => ({ d0: v, d0Label: l, m0: n })),
  truncated: false, cached: false, elapsedMs: 1, warnings: [],
});

// the option set's codes, one more group of Tehran written another way, and a group no province matches
const provinces = byGroup([["IR-23", "تهران", 40], ["IR-10", "اصفهان", 25], ["IR-07", "فارس", 12_000], ["teh", "استان تهران", 2], ["?", "نامشخص", 3]]);

async function render(result: QueryResult) {
  setupDom();
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  await act(async () => root.render(<ReportChart result={result} type="map" />));
  return { div, unmount: async () => { await act(async () => root.unmount()); div.remove(); } };
}

afterEach(() => {
  vi.unstubAllGlobals();
  drawn.length = 0;
});

describe("the map of Iran", () => {
  it("fits a measure by provinces, as the server's advisor does, and not the seeded branches", () => {
    expect(fittingTypes(provinces)).toContain("map");
    expect(CHART_NAMES.map).toBe("نقشهٔ ایران");
    // two provinces and a city
    expect(fittingTypes(byGroup([["tehran", "تهران", 5], ["isfahan", "اصفهان", 3], ["mashhad", "مشهد", 2]]))).not.toContain("map");
    // nor months
    const months = byGroup([["1405-01", "تهران", 1], ["1405-02", "اصفهان", 2], ["1405-03", "فارس", 3]]);
    months.columns[0].bucket = "jalali_month";
    expect(fittingTypes(months)).not.toContain("map");
  });

  it("colours each province by its Persian name, adds up a count, and reads its scale in Persian digits", () => {
    const o: any = buildOption(provinces, "map");
    const series = o.series[0];
    expect([series.type, series.map]).toEqual(["map", IRAN_MAP]);
    expect(Object.fromEntries(series.data.map((d: any) => [d.name, d.value]))).toEqual({ تهران: 42, اصفهان: 25, فارس: 12_000 });
    // every name drawn is a region of the bundled map
    const regions = new Set(geo().features.map((f: any) => f.properties.name));
    for (const d of series.data) expect(regions.has(d.name)).toBe(true);
    expect([o.visualMap.min, o.visualMap.max, o.visualMap.text]).toEqual([0, 12_000, ["بیشتر", "کمتر"]]);
    expect(o.visualMap.formatter(12_000)).toBe("۱۲ هزار");
    expect(o.tooltip.formatter({ name: "فارس" })).toBe("فارس: ۱۲٬۰۰۰");
    expect(o.tooltip.formatter({ name: "یزد" })).toBe("یزد: بدون داده");
    expect(provinceValues(provinces)!.notDrawn).toEqual(["نامشخص"]);
  });

  it("draws an average of a province once: another group of it is said, not added", () => {
    const avg = byGroup([["IR-23", "تهران", 900], ["IR-10", "اصفهان", 500], ["IR-07", "فارس", 300], ["teh", "استان تهران", 100]], average);
    const v = provinceValues(avg)!;
    expect(v.values.get("تهران")).toBe(900);
    expect(v.notDrawn).toEqual(["استان تهران (تکرار تهران)"]);
  });

  it("says so when the map cannot be fetched", async () => {
    fakeApi({});
    const page = await render(provinces);
    await waitFor(() => !!page.div.textContent?.includes("نقشهٔ ایران بارگیری نشد"), "the error");
    expect(drawn).toEqual([]);
    await page.unmount();
  });

  it("fetches the map once from the app's own files and says what it does not draw", async () => {
    expect(IRAN_MAP_URL).toBe("/maps/iran-provinces.json");
    const calls = fakeApi({ "GET /maps/iran-provinces.json": () => geo() });
    const page = await render(provinces);
    await waitFor(() => drawn.length > 0, "the map");
    expect(echarts.getMap(IRAN_MAP)).toBeTruthy();
    expect((drawn.at(-1) as any).series[0].map).toBe(IRAN_MAP);
    expect(page.div.querySelector(".rpt-map-note")?.textContent).toBe("۱ گروه روی نقشه نیامد: «نامشخص»");
    // a second map is drawn at once
    const again = await render(provinces);
    expect(again.div.querySelector(".fake-chart")).not.toBeNull();
    expect(calls.filter((c) => c.path === "/maps/iran-provinces.json")).toHaveLength(1);
    await again.unmount();
    await page.unmount();
  });
});
