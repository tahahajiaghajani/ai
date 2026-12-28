// «ساخت از توصیف» with a fake API (docs/spec/COMPOSER.md §9): what the organisation already has is shown before a second
// form like it is made. Run: npx vitest run src/modules/forms/generated
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "../process/testing";
import { AiDrawer } from "./designer/Designer";
import type { GeneratedForm } from "./generated";
import { NewFormModal } from "./MyForms";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const generated = (extra: Partial<GeneratedForm> = {}): GeneratedForm => ({
  title: "فرم درخواست وام", source: "rules", warnings: [], reused: ["کد ملی", "مبلغ وام"], similar: [],
  schema: { components: [{ type: "nationalCode", key: "nationalCode", label: "کد ملی" }, { type: "currency", key: "loanAmount", label: "مبلغ وام" }] } as any,
  ...extra,
});
const like = [{ id: "f9", key: "loan-file", title: "پرونده تسهیلات", shared: 4 }];
const DESCRIPTION = "فرم درخواست وام شامل کد ملی و مبلغ وام";

async function fill() {
  await waitFor(() => document.querySelector("#key") !== null, "the form");
  await click([...document.querySelectorAll<HTMLElement>(".ant-radio-wrapper")].find((r) => r.textContent?.includes("ساخت از توصیف"))!);
  await act(async () => typeInto(document.querySelector<HTMLInputElement>("#key")!, "loan-request"));
  await act(async () => typeInto(document.querySelector("textarea")!, DESCRIPTION));
}

describe("a new form from a description", () => {
  it("is made at once when nothing like it exists", async () => {
    const calls = fakeApi({ "POST /forms/ai/generate": () => generated(), "POST /forms": () => ({ id: "new1" }) });
    const created = vi.fn();
    await renderRoutes([{ path: "/", element: <NewFormModal open onClose={() => {}} workspaceId="w1" onCreated={created} /> }], "/");
    await fill();
    await click(button(document.body, "ساخت"));
    await waitFor(() => created.mock.calls.length > 0, "the new form");
    expect(created).toHaveBeenCalledWith("new1");
    expect(calls.find((c) => c.path === "/forms/ai/generate")!.body).toEqual({ workspaceId: "w1", description: DESCRIPTION });
    expect(calls.find((c) => c.path === "/forms")!.body).toMatchObject({ key: "loan-request", title: "فرم درخواست وام", schema: generated().schema });
  });

  it("shows the form like it first, and makes another only on the person's word", async () => {
    const calls = fakeApi({ "POST /forms/ai/generate": () => generated({ similar: like }), "POST /forms": () => ({ id: "new2" }) });
    const created = vi.fn();
    await renderRoutes([{ path: "/", element: <NewFormModal open onClose={() => {}} workspaceId="w1" onCreated={created} /> }], "/");
    await fill();
    await click(button(document.body, "ساخت"));
    await waitFor(() => document.body.textContent!.includes("پرونده تسهیلات"), "the similar form");
    expect(calls.some((c) => c.path === "/forms")).toBe(false);
    expect(document.querySelector<HTMLAnchorElement>('a[href="/forms/f9/records"]')!.textContent).toBe("پرونده تسهیلات");
    expect(document.body.textContent).toContain("۴ فیلد هم‌نام");
    await click(button(document.body, "با این حال ساخته شود"));
    await waitFor(() => created.mock.calls.length > 0, "the new form");
    // the draft already shown is used: it is not generated again
    expect(calls.filter((c) => c.path === "/forms/ai/generate")).toHaveLength(1);
  });

  it("shows everything the agent has to say before making it, not only its first line", async () => {
    const warnings = ["هوش مصنوعی راه‌اندازی نشده است؛ فرم با قواعد از توصیف ساخته شد.", "این بخش از توصیف در فرم نیامده است: «وقتی مشتری ویژه بود معرف هم پرسیده شود»."];
    const calls = fakeApi({ "POST /forms/ai/generate": () => generated({ warnings }), "POST /forms": () => ({ id: "new3" }) });
    const created = vi.fn();
    await renderRoutes([{ path: "/", element: <NewFormModal open onClose={() => {}} workspaceId="w1" onCreated={created} /> }], "/");
    await fill();
    await click(button(document.body, "ساخت"));
    await waitFor(() => document.body.textContent!.includes("در فرم نیامده است"), "what the form leaves out");
    expect(document.body.textContent).toContain("هوش مصنوعی راه‌اندازی نشده است");
    expect(calls.some((c) => c.path === "/forms")).toBe(false);
    await click(button(document.body, "با این حال ساخته شود"));
    await waitFor(() => created.mock.calls.length > 0, "the new form");
    expect(created).toHaveBeenCalledWith("new3");
    expect(calls.filter((c) => c.path === "/forms/ai/generate")).toHaveLength(1);
  });
});

describe("the form designer's drawer", () => {
  it("tells the reused fields, the similar forms and the warnings with the preview", async () => {
    fakeApi({ "POST /forms/ai/generate": () => generated({ source: "ai", similar: like, warnings: ["این فیلدها پیشنهاد هوش مصنوعی‌اند"] }), "GET /forms/context": () => null });
    const use = vi.fn();
    await renderRoutes([{ path: "/", element: <AiDrawer open onClose={() => {}} workspaceId="w1" onUse={use} /> }], "/");
    await waitFor(() => document.querySelector("textarea") !== null, "the drawer");
    await act(async () => typeInto(document.querySelector("textarea")!, DESCRIPTION));
    await click(button(document.body, "ساخت"));
    await waitFor(() => document.body.textContent!.includes("ساخته‌شده با هوش مصنوعی"), "the preview");
    expect(document.body.textContent).toContain("از فیلدهای موجود سازمان: کد ملی، مبلغ وام");
    expect(document.body.textContent).toContain("پرونده تسهیلات");
    expect(document.body.textContent).toContain("این فیلدها پیشنهاد هوش مصنوعی‌اند");
    await click(button(document.body, "جایگزینی طرح"));
    expect(use).toHaveBeenCalledWith(generated().schema, "replace");
  });
});
