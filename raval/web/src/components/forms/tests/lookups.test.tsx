// Lookups as relations in the browser (server: tests/Raval.Tests/Forms/LookupRelationsTests.cs): a lookup that fills fields
// or whose columns expressions read asks /pick for the chosen record and shows what the save takes (the server takes it
// again, as the person saving may read that record); a lookup of several records; the designer's quick checks; the
// related-records panel of a record page. Run: npx vitest run src/components/forms/tests/lookups.test.tsx
import { act, useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { FormRenderer } from "@/components/forms/FormRenderer";
import { formatValue } from "@/components/forms/format";
import {
  fillable, fillsInto, filledBy, lookupValueCalls, lookupValueLiteral, readsSource, type FieldComponent, type FormSchema,
} from "@/components/forms/schema";
import { quickLint } from "@/modules/forms/designer/lint";
import { isLaneField } from "@/modules/forms/views/board";
import { RelatedRecords } from "@/modules/forms/RelatedRecords";

afterEach(() => {
  document.body.innerHTML = "";
  vi.unstubAllGlobals();
});

const source = (formKey: string) => ({ type: "form" as const, formKey, valueField: "code", labelField: "name" });
const schema: FormSchema = {
  components: [
    { type: "lookup", key: "customer", label: "مشتری", optionsSource: source("cust"), fill: { customerName: "name", customerCode: "nationalCode" } },
    { type: "text", key: "customerName", label: "نام مشتری" },
    { type: "nationalCode", key: "customerCode", label: "کد ملی مشتری", sensitive: true },
    { type: "currency", key: "amount", label: "مبلغ" },
    { type: "calc", key: "headroom", label: "باقی‌ماندهٔ سقف", calc: "lookupValue(customer, 'creditLimit') - amount" },
    { type: "lookup", key: "items", label: "کالاها", multiple: true, optionsSource: source("prod") },
    { type: "calc", key: "total", label: "جمع", calc: "sum(lookupValue(items, 'price'))" },
  ],
};
const field = (s: FormSchema, key: string) => s.components.find((c) => c.key === key) as FieldComponent;

describe("lookups in the schema", () => {
  it("know which lookups read their record and which fields they fill", () => {
    expect(filledBy(schema)).toEqual(new Map([["customerName", "customer"], ["customerCode", "customer"]]));
    expect(readsSource(schema, field(schema, "customer"))).toBe(true);
    expect(readsSource(schema, field(schema, "items"))).toBe(true);                 // lookupValue(items, 'price')
    expect(readsSource({ components: [{ ...field(schema, "items"), key: "other" }] }, { ...field(schema, "items"), key: "other" })).toBe(false);
    expect([...lookupValueCalls(schema.components)].map(([k, v]) => [k, [...v]])).toEqual([["customer", ["creditLimit"]], ["items", ["price"]]]);
    expect(lookupValueLiteral(`lookupValue(customer, 'a') + lookupValue(items, "b")`)).toBe(true);
    expect(lookupValueLiteral("lookupValue(customer, col)")).toBe(false);
    expect([fillable("text"), fillable("currency"), fillable("calc"), fillable("file"), fillable("lookup"), fillable("grid")]).toEqual([true, true, false, false, false, false]);
    expect([fillsInto("select", "text"), fillsInto("number", "currency"), fillsInto("number", "date"), fillsInto("file", "text")]).toEqual([true, true, false, false]);
    expect(formatValue(field(schema, "items"), [{ value: "P1", label: "قلم" }, { value: "P2" }])).toBe("قلم، P2");
    expect(formatValue(field(schema, "customer"), { value: "C1", label: "علی" })).toBe("علی");
    expect(isLaneField("customer", field(schema, "customer"))).toBe(true);
    expect(isLaneField("items", field(schema, "items"))).toBe(false);
  });

  it("are checked while designing as the server checks them at publish", () => {
    const messages = quickLint({
      components: [
        { type: "lookup", key: "many", label: "چندتایی", multiple: true, unique: true, optionsSource: source("p"), fill: { plain: "x" } },
        { type: "lookup", key: "one", label: "یکی", optionsSource: source("c"), fill: { sum: "x", nope: "y", plain: "z", other: "" } },
        { type: "text", key: "plain", label: "متن" },
        { type: "text", key: "other", label: "دیگر" },
        { type: "calc", key: "sum", label: "محاسبه", calc: "lookupValue(plain, 'x') + lookupValue(one, col)" },
      ],
    }).filter((i) => i.severity === "error").map((i) => i.message);
    expect(messages).toEqual(expect.arrayContaining([
      "ارجاع چندرکوردی «چندتایی» نمی‌تواند یکتا یا نمایه‌دار باشد.",
      "«چندتایی» چند رکورد می‌گیرد؛ پر کردن فیلدها فقط از ارجاع تک‌رکوردی ممکن است.",
      "«محاسبه» از نوع «محاسباتی» از ارجاع پر نمی‌شود.",
      "فیلد «nope» که «یکی» پر می‌کند در این فرم نیست.",
      "ستونی که «دیگر» را پر می‌کند مشخص نیست.",
      "lookupValue فقط فیلد ارجاع را می‌خواند؛ «plain» ارجاع به فرم دیگر نیست.",
      "فرمول «sum»: lookupValue یک فیلد ارجاع و نام ستون به‌صورت متن ثابت می‌گیرد، مثل lookupValue(customer, 'creditLimit').",
    ]));
    expect(messages.some((m) => m.includes("«متن»"))).toBe(false);                 // filled by «one»: fine
  });
});

/** The form item of a field by its label. */
const item = (root: ParentNode, label: string) =>
  [...root.querySelectorAll<HTMLElement>(".ant-form-item")].find((x) => x.querySelector("label")?.textContent?.trim() === label)!;

/** Opens an AntD select (mousedown on its root, as a pointer does) unless it is open, and clicks the option with that label. */
async function choose(select: Element, label: string) {
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-dropdown:not(.ant-select-dropdown-hidden) .ant-select-item-option")]
    .find((o) => o.title === label);
  if (!option()) await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

function Harness({ onData }: { onData: (d: Record<string, any>) => void }) {
  const [data, setData] = useState<Record<string, any>>({ amount: 30 });
  return <FormRenderer schema={schema} value={data} formId="f1" version={2} onChange={(d) => { setData(d); onData(d); }} />;
}

describe("a lookup in the form", () => {
  it("asks for the chosen record and fills the form with what the save takes", async () => {
    const products: Record<string, { label: string; recordId: string; price: number }> = { P1: { label: "قلم", recordId: "p1", price: 10 }, P2: { label: "دفتر", recordId: "p2", price: 25 } };
    const calls = fakeApi({
      "GET /forms/f1/options/customer": () => [{ value: "C1", label: "علی", recordId: "r1" }, { value: "C2", label: "رضا", recordId: "r2" }],
      // the national code is one this person reads masked: withheld, left empty
      "GET /forms/f1/pick/customer": (_, q) => ({
        value: q.get("value"), label: "علی", recordId: "r1", fields: { creditLimit: 100 }, fill: { customerName: "علی", customerCode: null }, withheld: ["customerCode"],
      }),
      "GET /forms/f1/options/items": () => Object.entries(products).map(([value, p]) => ({ value, label: p.label, recordId: p.recordId })),
      "GET /forms/f1/pick/items": (_, q) => {
        const p = products[q.get("value")!];
        return { value: q.get("value"), label: p.label, recordId: p.recordId, fields: { price: p.price }, fill: {}, withheld: [] };
      },
    });
    let last: Record<string, any> = {};
    const page = await renderRoutes([{ path: "/", element: <Harness onData={(d) => { last = d; }} /> }], "/");

    await choose(item(page.div, "مشتری").querySelector(".ant-select")!, "علی");
    await waitFor(() => last.customerName === "علی", "the fields the record fills");
    expect(last.customer).toEqual({ value: "C1", label: "علی", recordId: "r1", fields: { creditLimit: 100 } });
    expect(last.customerCode).toBeNull();
    expect(last.headroom).toBe(70);                                                 // lookupValue in a calculation
    const asked = calls.find((c) => c.path === "/forms/f1/pick/customer")!;
    expect([asked.query.get("value"), asked.query.get("version")]).toEqual(["C1", "2"]);
    // what a lookup fills is read-only, as a calculation is
    expect(item(page.div, "کد ملی مشتری").querySelector<HTMLInputElement>("input")!.disabled).toBe(true);
    expect(item(page.div, "نام مشتری").querySelector(".ant-select-disabled")).not.toBeNull();

    // several records: each chosen one is asked for once, the ones held before stay as they are
    const items = item(page.div, "کالاها").querySelector(".ant-select")!;
    await choose(items, "قلم");
    await waitFor(() => last.total === 10, "the first record's columns");
    await choose(items, "دفتر");
    await waitFor(() => last.total === 35, "the second record's columns");
    expect(last.items).toEqual([
      { value: "P1", label: "قلم", recordId: "p1", fields: { price: 10 } },
      { value: "P2", label: "دفتر", recordId: "p2", fields: { price: 25 } },
    ]);
    expect(calls.filter((c) => c.path === "/forms/f1/pick/items").map((c) => c.query.get("value"))).toEqual(["P1", "P2"]);
    await page.unmount();
  });

  it("shows the records of a lookup of several records as tags when read-only", async () => {
    fakeApi({});
    const page = await renderRoutes([{
      path: "/",
      element: <FormRenderer schema={schema} readOnly value={{ items: [{ value: "P1", label: "قلم" }, { value: "P2", label: "دفتر" }] }} />,
    }], "/");
    expect([...item(page.div, "کالاها").querySelectorAll(".ant-tag")].map((t) => t.textContent)).toEqual(["قلم", "دفتر"]);
    await page.unmount();
  });
});

describe("the related records of a record", () => {
  const row = (id: string, title: string) => ({ id, number: `L-${id}`, title, status: "submitted", createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z" });
  const loans = { formId: "f2", formKey: "loan", formTitle: "وام", field: "customer", fieldLabel: "مشتری", multiple: false, total: 3, pageSize: 2 };

  it("lists them per form and lookup, a page of one group at a time", async () => {
    const calls = fakeApi({
      "GET /forms/f1/records/r1/related": (_, q) => q.get("form")
        ? { groups: [{ ...loans, page: 2, items: [row("3", "وام سوم")] }] }
        : {
          groups: [
            { ...loans, page: 1, items: [row("1", "وام نخست"), row("2", "وام دوم")] },
            { formId: "f3", formKey: "order", formTitle: "سفارش", field: "buyers", fieldLabel: "خریداران", multiple: true, total: 1, page: 1, pageSize: 10, items: [row("9", "سفارش یک")] },
          ],
        },
    });
    const page = await renderRoutes([{ path: "/", element: <RelatedRecords formId="f1" recordId="r1" active /> }], "/");
    await waitFor(() => page.div.textContent!.includes("وام نخست"), "the groups");
    expect(page.div.textContent).toContain("سفارش یک");
    expect(page.div.querySelector('a[href="/forms/f2/records/1"]')).not.toBeNull();
    expect(page.div.querySelector('a[href="/forms/f3/records/9"]')).not.toBeNull();
    expect(page.div.querySelectorAll(".ant-pagination")).toHaveLength(1);           // one page of orders: no pages shown

    await click(page.div.querySelector<HTMLElement>(".ant-pagination-next button")!);
    await waitFor(() => page.div.textContent!.includes("وام سوم"), "the second page");
    const asked = calls.filter((c) => c.path === "/forms/f1/records/r1/related").at(-1)!;
    expect([asked.query.get("form"), asked.query.get("field"), asked.query.get("page"), asked.query.get("pageSize")]).toEqual(["f2", "customer", "2", "2"]);
    expect(page.div.textContent).toContain("سفارش یک");
    await page.unmount();
  });

  it("says so when nothing points to the record, and asks nothing until its tab is open", async () => {
    const calls = fakeApi({ "GET /forms/f1/records/r1/related": () => ({ groups: [] }) });
    const closed = await renderRoutes([{ path: "/", element: <RelatedRecords formId="f1" recordId="r1" active={false} /> }], "/");
    await act(async () => { await new Promise((r) => setTimeout(r, 30)); });
    expect(calls).toHaveLength(0);
    await closed.unmount();
    const page = await renderRoutes([{ path: "/", element: <RelatedRecords formId="f1" recordId="r1" active /> }], "/");
    await waitFor(() => page.div.textContent!.includes("رکوردی به این رکورد ارجاع نداده است."), "the empty state");
    await page.unmount();
  });
});
