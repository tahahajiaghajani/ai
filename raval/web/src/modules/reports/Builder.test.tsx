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
});

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}
