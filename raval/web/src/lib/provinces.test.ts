// Iran's provinces against province-cases.json, the data set the server (tests/Reports/ProvinceTests.cs) and the bundled map
// (public/maps/iran-provinces.json, scripts/iran-map.py) read too: the same table, and names written any way match alike.
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { matchProvince, PROVINCE_OPTIONS, PROVINCES, provinceGrouping, provinceKey } from "./provinces";

interface Cases {
  provinces: { code: string; name: string; en: string; aliases: string[] }[];
  matches: { text: string; code: string | null; note?: string }[];
  groupings: { labels: string[]; province: boolean; unmatched: string[]; note?: string }[];
}

const CASES = "server/tests/Raval.Tests/Reports/province-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const cases = JSON.parse(readFileSync(where, "utf8")) as Cases;

const MAP = "web/public/maps/iran-provinces.json";
const mapAt = import.meta.url.startsWith("file:") ? new URL("../../../" + MAP, import.meta.url) : `${(globalThis as any).process.cwd()}/../${MAP}`;

/** A result of one grouping whose values and labels are these, one count each. */
const byGroup = (rows: { value: unknown; label?: unknown; isOther?: boolean }[], bucket: string | null = null) => ({
  columns: [
    { key: "d0", role: "dimension", bucket },
    { key: "m0", role: "measure" },
  ],
  rows: rows.map((r, i) => ({ d0: r.value, d0Label: r.label, m0: i + 1, ...(r.isOther ? { isOther: true } : {}) })),
});

describe("provinces", () => {
  it("are the table the server and the map read", () => {
    expect(PROVINCES).toEqual(cases.provinces);
    expect(PROVINCE_OPTIONS).toEqual(cases.provinces.map((p) => ({ value: p.code, label: p.name })));
    expect(new Set(PROVINCES.map((p) => p.code)).size).toBe(31);
  });

  it("match a name however it is written", () => {
    for (const c of cases.matches) expect([c.text, matchProvince(c.text)?.code ?? null]).toEqual([c.text, c.code]);
    // every name of the table, with Arabic yeh and kaf, and after «استان»
    for (const p of PROVINCES)
      for (const name of [p.code, p.name, p.en, ...p.aliases]) {
        expect(matchProvince(name)).toBe(p);
        expect(matchProvince(name.replace(/ی/g, "ي").replace(/ک/g, "ك"))).toBe(p);
        expect(matchProvince("استان " + name)).toBe(p);
      }
    expect(matchProvince(null)).toBeNull();
    expect(provinceKey("استانِ  آذربايجان‌شرقي")).toBe(provinceKey("آذربایجان شرقی"));
  });

  it("tell a grouping by provinces, and the names that match none", () => {
    for (const c of cases.groupings) {
      const g = provinceGrouping(byGroup(c.labels.map((l) => ({ value: l, label: l }))));
      expect([c.labels, g !== null]).toEqual([c.labels, c.province]);
      expect(c.labels.filter((l) => matchProvince(l) === null)).toEqual(c.unmatched);
      if (g) expect(g.unmatched).toEqual(c.unmatched);
    }
    // the option set's codes with their names, a code without a label; «سایر» and the empty group are no province
    const coded = byGroup([
      { value: "IR-23", label: "تهران" }, { value: "IR-10", label: "اصفهان" }, { value: "IR-09", label: "خراسان رضوی" },
      { value: "", label: "" }, { value: null }, { value: "IR-07" }, { value: null, label: "سایر", isOther: true },
    ]);
    const g = provinceGrouping(coded)!;
    expect(g.rows.map((x) => x.province.code)).toEqual(["IR-23", "IR-10", "IR-09", "IR-07"]);
    expect(g.rows[0].row).toBe(coded.rows[0]);
    expect(g.unmatched).toEqual([]);
    // nor are months, or two groupings
    expect(provinceGrouping(byGroup([{ value: "1405-01", label: "تهران" }, { value: "1405-02", label: "اصفهان" }, { value: "1405-03", label: "فارس" }], "jalali_month"))).toBeNull();
    const two = byGroup([{ value: "IR-23" }, { value: "IR-10" }, { value: "IR-07" }]);
    two.columns.splice(1, 0, { key: "d1", role: "dimension", bucket: null });
    expect(provinceGrouping(two)).toBeNull();
  });

  it("are the regions of the bundled map, by their Persian names", () => {
    const map = JSON.parse(readFileSync(mapAt, "utf8"));
    expect(map.features.map((f: any) => [f.properties.code, f.properties.name])).toEqual(PROVINCES.map((p) => [p.code, p.name]));
  });
});
