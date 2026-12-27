// The designer pages with the bpmn-js canvas replaced by a stub that records the diagrams it is given
// (bpmn-js needs a real browser's SVG layout). Run: npx vitest run src/modules/process/designer
import { act, forwardRef, useEffect, useImperativeHandle } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { LintIssue, ProcessDetail } from "../api";
import { appQueryClient, button, click, fakeApi, renderRoutes, typeInto, waitFor } from "../testing";
import { DesignerPage, lintMarkers } from "./DesignerPage";
import { SimpleDesigner } from "./SimpleDesigner";

// what the stub canvas was given, and a name its one properties-style field (commits on blur) writes into the diagram
const canvas = vi.hoisted(() => ({ loaded: [] as string[], name: "" }));

vi.mock("../bpmn/bpmn", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../bpmn/bpmn")>();
  const { LazyInput } = await import("./editors");
  const Stub = forwardRef(function StubModeler({ xml, onChange }: { xml: string; onChange?: () => void }, ref) {
    const saveXml = async () => (canvas.name ? xml.replace("</definitions>", `<name>${canvas.name}</name></definitions>`) : xml);
    useImperativeHandle(ref, () => ({ modeler: () => null, saveXml, importXml: async () => {}, select: () => {}, mark: () => {} }));
    useEffect(() => { if (xml) canvas.loaded.push(xml); }, [xml]);
    return <div className="bpmn-host"><LazyInput value={canvas.name} onCommit={(v) => { canvas.name = v; onChange?.(); }} /></div>;
  });
  return { ...actual, BpmnModelerView: Stub, BpmnViewerView: () => null };
});

const START_END = "<definitions><!-- start → end --></definitions>";
const CHAIN = "<definitions><!-- start → «تأیید مدیر مستقیم» → gateway → ends --></definitions>";

const process = (draftXml: string): ProcessDetail => ({
  id: "p1", workspaceId: "w1", securableId: "s1", key: "leave", name: "درخواست مرخصی", status: "draft", updatedAt: "2026-12-01T08:00:00Z",
  permissions: ["design_process"], settings: {}, createdAt: "2026-12-01T08:00:00Z", draftUpdatedAt: "2026-12-01T08:00:00Z", draftXml, versions: [],
});
const reference = { roles: [], decisions: [], processes: [], unitKinds: [] };
const routes = [
  { path: "/processes/:id/design", element: <DesignerPage /> },
  { path: "/processes/:id/simple", element: <SimpleDesigner /> },
  { path: "/processes", element: <p>فرایندها</p> },
];

afterEach(() => {
  canvas.loaded.length = 0;
  canvas.name = "";
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

describe("a draft from a description", () => {
  it("is asked for the process being designed and says what it leaves to the person, beside the diagram", async () => {
    const calls = fakeApi({
      "GET /processes/p1": () => process(START_END),
      "GET /processes/reference": () => reference,
      "POST /processes/ai/generate": () => ({
        xml: CHAIN, issues: [], ai: false, name: "درخواست مرخصی", variables: [{ key: "days", label: "تعداد روز", type: "number" }],
        notes: ["منظور از «آقای محمدی» کدام شخص است؟ در مشخصات مرحله تعیین کنید."],
        similar: [{ id: "p1", key: "leave", name: "درخواست مرخصی" }, { id: "p7", key: "leave-hourly", name: "مرخصی ساعتی" }],
      }),
    });
    const page = await renderRoutes(routes, "/processes/p1/design?ai=1");
    await waitFor(() => document.querySelector("textarea") !== null, "the description");
    await act(async () => typeInto(document.querySelector("textarea")!, "کارمند درخواست می‌دهد و آقای محمدی تأیید می‌کند."));
    await click(button(document.body, "ساخت پیش‌نویس"));
    await waitFor(() => canvas.loaded.includes(CHAIN), "the draft in the canvas");
    expect(calls.find((c) => c.path === "/processes/ai/generate")!.body).toEqual({ description: "کارمند درخواست می‌دهد و آقای محمدی تأیید می‌کند.", workspaceId: "w1", processId: "p1" });
    expect(page.div.textContent).toContain("منظور از «آقای محمدی» کدام شخص است؟");
    // another process like it is one click away; this one itself is not named
    expect(page.div.querySelector('a[href="/processes/p7"]')!.textContent).toBe("مرخصی ساعتی");
    expect(page.div.querySelector('a[href="/processes/p1"]')).toBeNull();
  });

  it("«انصراف» while it is made cancels the request, and the diagram stays as it was", async () => {
    let asked: AbortSignal | undefined;
    fakeApi({
      "GET /processes/p1": () => process(START_END),
      "GET /processes/reference": () => reference,
      // (a model takes its time: the answer comes only if the request is not cancelled)
      "POST /processes/ai/generate": (_body, _query, signal) => new Promise((_, reject) => {
        asked = signal;
        signal?.addEventListener("abort", () => reject(new DOMException("cancelled", "AbortError")));
      }),
    });
    await renderRoutes(routes, "/processes/p1/design?ai=1");
    await waitFor(() => document.querySelector("textarea") !== null, "the description");
    await act(async () => typeInto(document.querySelector("textarea")!, "کارمند درخواست می‌دهد و آقای محمدی تأیید می‌کند."));
    await click(button(document.body, "ساخت پیش‌نویس"));
    await waitFor(() => asked !== undefined, "the draft to be asked for");
    expect(asked!.aborted).toBe(false);
    await click(button(document.body, "انصراف"));
    await waitFor(() => asked!.aborted, "the request to be cancelled");
    // (what the page does once the request has failed)
    await act(async () => { await new Promise((r) => setTimeout(r, 50)); });
    expect(canvas.loaded).toEqual([START_END]);
    expect(document.querySelector(".ant-message-error")).toBeNull();
  });
});

describe("lint markers", () => {
  it("an element with an error is marked as an error even when it also has warnings", () => {
    const issues: LintIssue[] = [
      { severity: "error", code: "no_condition", message: "شرط ندارد", elementId: "Gateway_Amount" },
      { severity: "warning", code: "no_default", message: "مسیر پیش‌فرض ندارد", elementId: "Gateway_Amount" },
      { severity: "error", code: "no_assignee", message: "انجام‌دهنده ندارد", elementId: "Activity_Review" },
      { severity: "warning", code: "no_due", message: "مهلت ندارد", elementId: "Activity_Sign" },
      { severity: "warning", code: "unused", message: "بدون عنصر" },
    ];
    expect(lintMarkers(issues)).toEqual({
      "raval-lint-error": ["Gateway_Amount", "Activity_Review"],
      "raval-lint-warning": ["Activity_Sign"],
    });
  });
});

describe("process designer and the simple designer's draft", () => {
  it("the designer opens the draft the server has, not an older copy in the cache", async () => {
    const client = appQueryClient();
    client.setQueryData(["process", "p1"], process(START_END)); // read moments ago by another page
    fakeApi({ "GET /processes/p1": () => process(CHAIN), "GET /processes/reference": () => reference });

    const page = await renderRoutes(routes, "/processes/p1/design", client);
    await waitFor(() => canvas.loaded.length > 0, "the canvas to get a diagram");
    await waitFor(() => page.client.isFetching() === 0, "requests to finish");
    expect(canvas.loaded).toEqual([CHAIN]);
    await page.unmount();
  }, 30_000);

  it("after «ذخیره در پیش‌نویس» the designer shows the saved chain, and publishing sends it", async () => {
    let draft = START_END;
    const calls = fakeApi({
      "GET /processes/p1": () => process(draft),
      "GET /processes/reference": () => reference,
      "POST /processes/simple": () => ({ xml: CHAIN }),
      "PUT /processes/p1/draft": (body) => { draft = body.xml; return { issues: [], canPublish: true }; },
      "POST /processes/p1/publish": () => ({ version: 1, warnings: [] }),
    });

    const page = await renderRoutes(routes, "/processes/p1/simple");
    await waitFor(() => page.div.textContent!.includes("ذخیره در پیش‌نویس"), "the simple designer");
    await click(button(page.div, "ذخیره در پیش‌نویس"));
    await waitFor(() => page.router.state.location.pathname === "/processes/p1/design", "the designer to open");
    await waitFor(() => canvas.loaded.length > 0, "the canvas to get a diagram");
    await waitFor(() => page.client.isFetching() === 0, "requests to finish");
    expect(canvas.loaded).toEqual([CHAIN]);
    expect(page.client.getQueryData<ProcessDetail>(["process", "p1"])?.draftXml).toBe(CHAIN);

    await click(button(page.div, "انتشار"));
    await waitFor(() => !!document.querySelector(".ant-modal"), "the publish dialog");
    await click(button(document.querySelector(".ant-modal")!, "انتشار"));
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/processes/p1/publish"), "the publish request");
    expect(calls.find((c) => c.path === "/processes/p1/publish")!.body.xml).toBe(CHAIN);
    await page.unmount();
  }, 30_000);

  it("Ctrl+S saves the text still being typed in a properties field", async () => {
    const calls = fakeApi({
      "GET /processes/p1": () => process(CHAIN),
      "GET /processes/reference": () => reference,
      "PUT /processes/p1/draft": () => ({ issues: [], canPublish: true }),
    });
    const page = await renderRoutes(routes, "/processes/p1/design");
    await waitFor(() => canvas.loaded.length > 0, "the canvas to get a diagram");
    const field = page.div.querySelector<HTMLInputElement>(".bpmn-host input")!;
    await act(async () => { field.focus(); typeInto(field, "پایان کار"); });
    await act(async () => { window.dispatchEvent(new KeyboardEvent("keydown", { key: "s", ctrlKey: true, cancelable: true })); });
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save request");
    expect(calls.find((c) => c.method === "PUT")!.body.xml).toContain("<name>پایان کار</name>");
    // what was saved is what is on the canvas: no «ذخیره نشده» once the save is back
    await waitFor(() => !page.div.querySelector(".ant-btn-loading"), "the save to finish");
    expect(page.div.textContent).not.toContain("ذخیره نشده");
    // and the person is still in the field, though the save commits what it holds by leaving it: what they type goes on in it
    expect(document.activeElement).toBe(field);
    await act(async () => { typeInto(field, "پایان کار تازه"); });
    expect(field.value).toBe("پایان کار تازه");
    expect(document.activeElement).toBe(field);
    await page.unmount();
  }, 30_000);

  it("asks before leaving the designer with unsaved changes", async () => {
    fakeApi({ "GET /processes/p1": () => process(CHAIN), "GET /processes/reference": () => reference });
    const page = await renderRoutes(routes, "/processes/p1/design");
    await waitFor(() => canvas.loaded.length > 0, "the canvas to get a diagram");
    await act(async () => { page.router.navigate("/processes"); }); // nothing changed: no question
    expect(page.router.state.location.pathname).toBe("/processes");

    await act(async () => { page.router.navigate("/processes/p1/design"); });
    await waitFor(() => !!page.div.querySelector(".bpmn-host input"), "the designer again");
    const field = page.div.querySelector<HTMLInputElement>(".bpmn-host input")!;
    await act(async () => { field.focus(); typeInto(field, "پایان کار"); field.blur(); });
    await waitFor(() => page.div.textContent!.includes("ذخیره نشده"), "the unsaved tag");
    await act(async () => { page.router.navigate("/processes"); });
    await waitFor(() => document.body.textContent!.includes("تغییرهای ذخیره‌نشده"), "the confirmation");
    expect(page.router.state.location.pathname).toBe("/processes/p1/design");
    await page.unmount();
  }, 30_000);

  it("numbers in the designers' Persian text use Persian digits", async () => {
    fakeApi({ "GET /processes/p1": () => ({ ...process(CHAIN), currentVersion: 3 }), "GET /processes/reference": () => reference });
    const designer = await renderRoutes(routes, "/processes/p1/design");
    await waitFor(() => designer.div.textContent!.includes("نسخهٔ منتشرشده"), "the designer");
    expect(designer.div.textContent).toContain("نسخهٔ منتشرشده: ۳");
    await designer.unmount();

    const simple = await renderRoutes(routes, "/processes/p1/simple");
    await waitFor(() => simple.div.textContent!.includes("مرحلهٔ تازه"), "the simple designer");
    await click(button(simple.div, "مرحلهٔ تازه"));
    expect(simple.div.textContent).toContain("مرحلهٔ ۱");
    expect(simple.div.textContent).toContain("مرحلهٔ ۲");
    await simple.unmount();
  }, 30_000);

  it("the simple designer sends the field state each step shows («فقط خواندنی» unless changed)", async () => {
    const calls = fakeApi({
      "GET /processes/p1": () => process(START_END),
      "GET /processes/reference": () => reference,
      "POST /processes/simple": () => ({ xml: CHAIN }),
    });
    const page = await renderRoutes(routes, "/processes/p1/simple");
    await waitFor(() => page.div.textContent!.includes("مرحلهٔ تازه"), "the simple designer");
    expect(page.div.textContent).toContain("فقط خواندنی");
    await click(button(page.div, "مرحلهٔ تازه"));
    await click(button(page.div, "پیش‌نمایش"));
    await waitFor(() => calls.some((c) => c.path === "/processes/simple"), "the chain request");
    const steps = calls.find((c) => c.path === "/processes/simple")!.body.steps;
    expect(steps.map((s: any) => s.defaultFieldState)).toEqual(["readonly", "readonly"]);
    await page.unmount();
  }, 30_000);
});

describe("the designer's «دسترسی‌ها»", () => {
  const permissions = () => ({
    securable: { id: "s1", type: "process", inherits: false, title: "درخواست مرخصی", sensitivity: "internal" },
    effectiveSensitivity: "internal",
    canManage: true,
    mine: ["design_process", "manage_permissions"],
    assignments: [{
      id: "a1", principal: { type: "group", id: "g1", name: "کارکنان" }, levelId: "l7", levelCode: "submit", levelName: "ثبت و شروع", effect: "allow",
      includeDescendants: false, grantedAt: "2026-11-01T10:00:00Z", grantedByName: "مدیر",
    }],
  });
  const permissionButtons = (root: ParentNode) => [...root.querySelectorAll("button")].filter((b) => b.textContent?.trim() === "دسترسی‌ها");

  it("is a button in the header for whoever manages the process's permissions, opening its panel", async () => {
    const calls = fakeApi({
      "GET /processes/p1": () => ({ ...process(CHAIN), permissions: ["design_process", "manage_permissions"] }),
      "GET /processes/reference": () => reference,
      "GET /securables/s1/permissions": permissions,
      "GET /permission-levels": () => [],
      "GET /permission-levels/catalog": () => [],
    });
    const page = await renderRoutes(routes, "/processes/p1/design");
    await waitFor(() => canvas.loaded.length > 0, "the designer");
    const header = page.div.querySelector<HTMLElement>(".raval-page-header")!;
    expect(permissionButtons(header)).toHaveLength(1);
    await click(permissionButtons(header)[0]);
    await waitFor(() => !!document.querySelector('.ant-drawer tr[data-row-key="a1"]'), "the permissions panel");
    expect(document.querySelector(".ant-drawer-title")!.textContent).toBe("دسترسی‌های «درخواست مرخصی»");
    expect(document.querySelector('.ant-drawer tr[data-row-key="a1"]')!.textContent).toContain("شروع فرایند (ثبت و شروع)");
    expect(calls.some((c) => c.path === "/securables/s1/permissions")).toBe(true);
    await page.unmount();
  }, 30_000);

  it("is no button for a designer who does not manage them", async () => {
    fakeApi({ "GET /processes/p1": () => process(CHAIN), "GET /processes/reference": () => reference });
    const page = await renderRoutes(routes, "/processes/p1/design");
    await waitFor(() => canvas.loaded.length > 0, "the designer");
    expect(permissionButtons(page.div)).toHaveLength(0);
    await page.unmount();
  }, 30_000);
});
