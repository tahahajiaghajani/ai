// Sections, columns and tabs of a form in the browser: one that shows nothing now — its fields wait for a later step of the
// process or for a condition — is left out, title and all, as the server's print leaves it out (RecordPdf.Fields).
// Run: npx vitest run src/components/forms/tests/containers.test.tsx
import { useState } from "react";
import { afterEach, describe, expect, it } from "vitest";
import { renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import { FormRenderer } from "@/components/forms/FormRenderer";
import type { FieldStates, FormSchema } from "@/components/forms/schema";

afterEach(() => {
  document.body.innerHTML = "";
});

const schema: FormSchema = {
  components: [
    { type: "section", key: "request", label: "اطلاعات درخواست", components: [
      { type: "text", key: "title", label: "عنوان" },
      { type: "number", key: "amount", label: "مبلغ" },
    ] },
    { type: "section", key: "over", label: "توجیه مبلغ", components: [{ type: "text", key: "why", label: "دلیل", visibleIf: "amount > 100" }] },
    // what the later steps enter
    { type: "section", key: "finance", label: "بررسی مالی", components: [
      { type: "divider", key: "line", label: "مالی" },
      { type: "columns", key: "cols", columns: [{ width: 12, components: [{ type: "text", key: "code", label: "کد بودجه" }] }, { width: 12, components: [] }] },
    ] },
    { type: "section", key: "guide", label: "راهنما", collapsible: true, components: [
      { type: "html", key: "note", label: "", content: "<p>مدارک را کامل بفرستید.</p>" },
      { type: "text", key: "seen", label: "دیده شد" },
    ] },
    { type: "tabs", key: "tabs", tabs: [
      { key: "t1", label: "خرید", components: [{ type: "text", key: "seller", label: "فروشنده" }] },
      { key: "t2", label: "تماس", components: [{ type: "text", key: "phone", label: "تلفن" }] },
    ] },
  ],
};
const titles = (root: ParentNode) => [...root.querySelectorAll(".ant-card-head-title, .ant-collapse-header, .ant-tabs-tab")].map((x) => x.textContent!.trim());

function Harness({ states }: { states?: FieldStates }) {
  const [data, setData] = useState<Record<string, any>>({});
  return <FormRenderer schema={schema} value={data} onChange={setData} fieldStates={states} />;
}
const show = (states?: FieldStates) => renderRoutes([{ path: "/", element: <Harness states={states} /> }], "/");

describe("a section with nothing to show", () => {
  it("is left out until its step comes, and so is a tab", async () => {
    const start = await show({ code: "hidden", seen: "hidden", seller: "hidden" });
    // the guide's text is shown whatever happens to its field
    expect(titles(start.div)).toEqual(["اطلاعات درخواست", "راهنما", "تماس"]);
    expect(start.div.textContent).toContain("مدارک را کامل بفرستید.");

    const none = await show({ code: "hidden", seen: "hidden", seller: "hidden", phone: "hidden" });
    expect(titles(none.div)).toEqual(["اطلاعات درخواست", "راهنما"]);

    const finance = await show({ title: "readonly", amount: "readonly", code: "required" });
    expect(titles(finance.div)).toEqual(["اطلاعات درخواست", "بررسی مالی", "راهنما", "خرید", "تماس"]);
  });

  it("comes with the first field a condition shows", async () => {
    const page = await show();
    expect(titles(page.div)).not.toContain("توجیه مبلغ");
    const amount = [...page.div.querySelectorAll<HTMLElement>(".ant-form-item")].find((x) => x.querySelector("label")?.textContent === "مبلغ")!;
    await typeInto(amount.querySelector("input")!, "150");
    await waitFor(() => titles(page.div).includes("توجیه مبلغ"), "the section of a large amount");
    expect(page.div.textContent).toContain("دلیل");
  });
});
