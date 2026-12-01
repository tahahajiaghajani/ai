// The designer pages with the bpmn-js canvas replaced by a stub that records the diagrams it is given
// (bpmn-js needs a real browser's SVG layout). Run: npx vitest run src/modules/process/designer
import { forwardRef, useEffect, useImperativeHandle } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ProcessDetail } from "../api";
import { appQueryClient, button, click, fakeApi, renderRoutes, waitFor } from "../testing";
import { DesignerPage } from "./DesignerPage";
import { SimpleDesigner } from "./SimpleDesigner";

const canvas = vi.hoisted(() => ({ loaded: [] as string[] }));

vi.mock("../bpmn/bpmn", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../bpmn/bpmn")>();
  const Stub = forwardRef(function StubModeler({ xml }: { xml: string }, ref) {
    useImperativeHandle(ref, () => ({ modeler: () => null, saveXml: async () => xml, importXml: async () => {}, select: () => {}, mark: () => {} }));
    useEffect(() => { if (xml) canvas.loaded.push(xml); }, [xml]);
    return <div className="bpmn-host" />;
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
];

afterEach(() => {
  canvas.loaded.length = 0;
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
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
