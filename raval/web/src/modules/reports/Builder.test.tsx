// The report builder's RQL entry: the text runs with the spec and is kept in it (saved with the report).
// Run: npx vitest run src/modules/reports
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
    ],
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
});
