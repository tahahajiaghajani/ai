// The report builder's RQL entry: the text runs with the spec and is kept in it (saved with the report); a list of the rows
// («فهرست ردیف‌ها»): its columns, their order, how its rows are ordered and how many. Run: npx vitest run src/modules/reports
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import type { Catalog, QuerySpec } from "./api";
import { Builder } from "./Builder";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const catalog: Catalog = {
  datasets: [{
    key: "form:loan", label: "درخواست وام", noun: "درخواست وام", group: "form", canExport: true, defaultTime: "createdAt",
    fields: [
      { key: "amount", label: "مبلغ", type: "number", dimension: false, measure: true, filterable: true, aggs: ["count", "sum"], buckets: [], sensitive: false, masked: false, highCardinality: false },
      { key: "branch", label: "شعبه", type: "select", dimension: true, measure: false, filterable: true, aggs: ["count"], buckets: [], options: [{ value: "thr", label: "تهران" }], sensitive: false, masked: false, highCardinality: false },
      { key: "createdAt", label: "تاریخ ثبت", type: "date", dimension: true, measure: false, filterable: true, aggs: ["count"], buckets: ["jalali_month"], sensitive: false, masked: false, highCardinality: false },
      { key: "nationalCode", label: "کد ملی", type: "text", dimension: true, measure: false, filterable: false, aggs: ["count"], buckets: [], sensitive: true, masked: true, highCardinality: true },
    ],
    listFields: ["branch", "amount"],
  }],
  examples: [], aggregations: [], buckets: [], charts: [],
};

describe("the report builder", () => {
  it("has an RQL entry whose text runs with the report and stays in its spec", async () => {
    const calls = fakeApi({
      "GET /query/rql/fields": () => [
        { key: "amount", label: "مبلغ", type: "number", filterable: true },
        { key: "branch", label: "شعبه", type: "select", options: [{ value: "thr", label: "تهران" }], filterable: true },
        { key: "$createdBy", label: "ثبت‌کننده", type: "user", filterable: true },
      ],
      "POST /query/rql/parse": (body) => ({ condition: { field: "amount", op: "gt", value: 5 }, sort: [], errors: [], text: body.text }),
    });
    const runs: QuerySpec[] = [];
    const spec: QuerySpec = { dataset: "form:loan", dimensions: [{ field: "branch" }], measures: [{ agg: "count" }] };
    const page = await renderRoutes([{ path: "/", element: <Builder catalog={catalog} spec={spec} onRun={(s) => runs.push(s)} /> }], "/");
    const box = () => page.div.querySelector<HTMLTextAreaElement>('textarea[aria-label="عبارت جستجوی پیشرفته (RQL)"]');
    await waitFor(() => !!box(), "the RQL entry");
    await waitFor(() => calls.some((c) => c.path === "/query/rql/fields" && c.query.get("datasetKey") === "form:loan"), "the dataset's RQL fields");

    await act(async () => typeInto(box()!, "مبلغ > 5"));
    await click(button(page.div, "اجرای گزارش"));
    expect(runs.at(-1)).toMatchObject({ dataset: "form:loan", dimensions: [{ field: "branch" }], rql: "مبلغ > 5" });

    // Enter in the entry runs it too, once the server has checked the text for this dataset
    await act(async () => { box()!.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true })); });
    await waitFor(() => runs.length === 2, "the run from Enter");
    expect(calls.find((c) => c.path === "/query/rql/parse")!.body).toEqual({ text: "مبلغ > 5", datasetKey: "form:loan" });
    expect(runs[1].rql).toBe("مبلغ > 5");

    // an empty entry adds nothing to the spec
    await act(async () => typeInto(box()!, "  "));
    await click(button(page.div, "اجرای گزارش"));
    expect(runs.at(-1)!.rql).toBeNull();
    await page.unmount();
  });

  it("lists the rows themselves: the dataset's columns, reordered and changed, ordered and capped as asked", async () => {
    fakeApi({ "GET /query/rql/fields": () => [], "GET /lookups/users": () => [] });
    const runs: QuerySpec[] = [];
    const spec: QuerySpec = { dataset: "form:loan", dimensions: [{ field: "createdAt", bucket: "jalali_month" }], measures: [{ agg: "count" }], sort: [] };
    const page = await renderRoutes([{ path: "/", element: <Builder catalog={catalog} spec={spec} onRun={(s) => runs.push(s)} /> }], "/");
    const item = (text: string) => [...page.div.querySelectorAll<HTMLElement>(".ant-segmented-item")].find((x) => x.textContent === text)!;
    const selects = (label: string) => [...page.div.querySelectorAll(`input[aria-label="${label}"]`)].map((x) => x.closest(".ant-select")!);
    const shown = (label: string) => selects(label).map((x) => x.textContent);
    const labelled = (label: string) => [...page.div.querySelectorAll<HTMLButtonElement>(`button[aria-label="${label}"]`)];
    const has = (text: string) => page.div.textContent!.includes(text);
    expect(has("بُعدها (تفکیک)")).toBe(true);

    // a month's figures become the rows of the dataset's own columns: no groupings, measures or chart to choose
    await click(item("فهرست ردیف‌ها"));
    await waitFor(() => selects("ستون").length === 2, "the list's columns");
    expect(shown("ستون")).toEqual(["شعبه", "مبلغ"]);
    expect(has("بُعدها (تفکیک)") || has("انتخاب خودکار") || has("بدون مقایسه")).toBe(false);

    await click(labelled("ستون بعد")[0]);
    expect(shown("ستون")).toEqual(["مبلغ", "شعبه"]);
    // a new column is the first field the list does not show yet; a sensitive one is marked so
    await click(button(page.div, "ستون"));
    expect(shown("ستون")).toEqual(["مبلغ", "شعبه", "تاریخ ثبت"]);
    await click(button(page.div, "ستون"));
    expect(shown("ستون")).toEqual(["مبلغ", "شعبه", "تاریخ ثبت", "کد ملی (محرمانه)"]);
    await click(labelled("حذف ستون")[3]);
    await click(labelled("حذف ستون")[2]);

    // ordered by the first column, largest first, at most 30 rows
    await click(button(page.div, "ترتیب"));
    expect(shown("ترتیب بر اساس")).toEqual(["مبلغ"]);
    await pick(selects("جهت ترتیب")[0], "نزولی");
    await act(async () => typeInto(page.div.querySelector<HTMLInputElement>('input[aria-label="حداکثر ردیف"]')!, "30"));
    await click(button(page.div, "اجرای گزارش"));
    expect(runs.at(-1)).toEqual({
      dataset: "form:loan", measures: [], dimensions: [{ field: "amount" }, { field: "branch" }], sort: [{ by: "amount", dir: "desc" }],
      limit: 30, compare: null, others: false, chart: null, rql: null,
    });

    // the column a sort reads gone: so is the sort
    await click(labelled("حذف ستون")[0]);
    expect(selects("ترتیب بر اساس")).toHaveLength(0);

    // figures again: the rows counted by the first column that groups them
    await click(item("سنجه‌ها"));
    await waitFor(() => has("بُعدها (تفکیک)"), "the groupings and measures");
    await click(button(page.div, "اجرای گزارش"));
    expect(runs.at(-1)).toEqual({
      dataset: "form:loan", measures: [{ agg: "count" }], dimensions: [{ field: "branch", bucket: null }], sort: [],
      limit: null, compare: null, others: false, chart: null, rql: null,
    });
    await page.unmount();
  });

  it("works out calculated measures: a measure's own condition, a formula over others, a running total and a condition on measures", async () => {
    fakeApi({ "GET /query/rql/fields": () => [], "GET /lookups/users": () => [] });
    const runs: QuerySpec[] = [];
    const tehran = { all: [{ field: "branch", op: "eq", value: "thr" }] };
    const spec: QuerySpec = {
      dataset: "form:loan", dimensions: [{ field: "createdAt", bucket: "jalali_month" }],
      measures: [{ agg: "sum", field: "amount" }, { agg: "count", filter: tehran }, { agg: "count" }], sort: [{ by: "m0", dir: "desc" }],
    };
    const page = await renderRoutes([{ path: "/", element: <Builder catalog={catalog} spec={spec} onRun={(s) => runs.push(s)} /> }], "/");
    const selects = (label: string) => [...page.div.querySelectorAll(`input[aria-label="${label}"]`)].map((x) => x.closest(".ant-select")!);
    const labelled = (label: string) => [...page.div.querySelectorAll<HTMLButtonElement>(`button[aria-label="${label}"]`)];
    const input = (label: string) => page.div.querySelector<HTMLInputElement>(`input[aria-label="${label}"]`)!;
    const has = (text: string) => page.div.textContent!.includes(text);
    await waitFor(() => selects("نوع سنجه").length === 3, "the measures");
    // each measure's key is what formulas read; the one with a condition shows it (the report's filters are the other editor)
    expect([...page.div.querySelectorAll(".ant-tag")].map((t) => t.textContent)).toEqual(["m0", "m1", "m2"]);
    expect([...page.div.querySelectorAll("button")].filter((b) => b.textContent === "گروه")).toHaveLength(2);

    // a formula: the share of Tehran's loans, as a percentage
    await click(button(page.div, "سنجه"));
    await choose(selects("نوع سنجه")[3], "فرمول");
    await act(async () => typeInto(input("فرمول"), "m1 ÷ m2"));
    await choose(selects("قالب فرمول")[0], "درصد");
    // checked as it is typed, as the server checks it
    await act(async () => typeInto(input("فرمول"), "m1 ÷ m9"));
    expect(has("فرمول m3 سنجهٔ m9 را به کار برده که در گزارش نیست.")).toBe(true);
    await act(async () => typeInto(input("فرمول"), "m1 ÷ m2"));
    // a running total along the months; a share of the total is no measure for a formula
    await choose(selects("نمایش سنجه")[0], "تجمعی");
    await choose(selects("نمایش سنجه")[2], "سهم از کل");
    expect(has("فرمول m3 نمی‌تواند سنجهٔ سهم از کل یا تجمعی (m2) را به کار ببرد.")).toBe(true);
    await choose(selects("نمایش سنجه")[2], "مقدار");

    // the months whose share is above half, entered in percent
    await click(button(page.div, "شرط روی سنجه"));
    await choose(selects("سنجهٔ شرط")[0], "m3: فرمول m1 ÷ m2");
    await act(async () => typeInto(input("مقدار سنجه"), "50"));

    // the measures a formula reads stay; one before them goes, and the formula, the sort and the condition follow
    expect(labelled("حذف سنجه").map((b) => b.disabled)).toEqual([false, true, true, false]);
    await click(labelled("حذف سنجه")[0]);
    await click(button(page.div, "اجرای گزارش"));
    expect(runs.at(-1)).toMatchObject({
      measures: [{ agg: "count", filter: tehran }, { agg: "count", window: null }, { agg: "formula", formula: "m0 / m1", format: "percent" }],
      having: { all: [{ field: "m2", op: "gt", value: 0.5 }] },
      sort: [],
    });
    await page.unmount();
  });
});

/** Each select's dropdown, once it opened one. */
const dropdowns = new WeakMap<Element, HTMLElement[]>();

/** Opens this select and clicks the option with that label in its own dropdown (a page has several selects with the same options,
 * and every select's id is the same under test: its dropdown is the one that appeared when it first opened). */
async function choose(select: Element, label: string) {
  const all = () => [...document.querySelectorAll<HTMLElement>(".ant-select-dropdown")];
  const before = new Set(all());
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const own = () => dropdowns.get(select) ?? all().filter((d) => !before.has(d));
  const option = () => own().flatMap((d) => [...d.querySelectorAll<HTMLElement>(".ant-select-item-option")]).find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  if (!dropdowns.has(select)) dropdowns.set(select, own());
  await click(option()!);
}

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}
