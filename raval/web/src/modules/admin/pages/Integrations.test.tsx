// «یکپارچه‌سازی»: the process settings (the allow-list webhooks and service tasks are checked against) and the automation
// settings are edited here; before this page they could only be changed through the API.
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import IntegrationsPage from "./Integrations";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

const MASK = "••••••••";

function sections() {
  const state = {
    process: {
      connectorAllowedHosts: [] as string[], connectorTimeoutSeconds: 30, connectorMaxResponseKb: 4096, connectorRetries: 3,
      aiCaseSummary: true, aiProcessGeneration: true, aiComposer: true, aiTasks: true, maxStepsPerTransaction: 5000, livePushLimit: 300,
    } as Record<string, any>,
    automation: {
      enabled: true, dispatchSeconds: 3, maxChainDepth: 3, defaultRateLimit: 10, maxRunsPerRulePerHour: 1000, scheduleBatch: 500,
      maxRecipients: 200, keepRunsDays: 180, keepSkippedRunsDays: 30, webhookSigningSecret: MASK, depth: 3,
    } as Record<string, any>,
  };
  const calls = fakeApi({
    "GET /admin/settings/process": () => state.process,
    "PUT /admin/settings/process": (body) => (state.process = { ...body }),
    "GET /admin/settings/automation": () => state.automation,
    "PUT /admin/settings/automation": (body) => (state.automation = { ...body }),
  });
  return { state, calls };
}

const input = (root: ParentNode, id: string) => {
  const el = root.querySelector<HTMLInputElement>(`input#${id}`);
  if (!el) throw new Error(`no input #${id}`);
  return el;
};

async function typeHosts(root: ParentNode, text: string) {
  const search = root.querySelector<HTMLInputElement>(".ant-select-input");
  if (!search) throw new Error("no host input");
  await act(async () => typeInto(search, text));
}

describe("integrations settings", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("saves the allowed hosts as the server matches them, with the other process settings", async () => {
    const { calls } = sections();
    const page = await renderRoutes([{ path: "/admin/integrations", element: <IntegrationsPage /> }], "/admin/integrations");
    await waitFor(() => !!page.div.querySelector("input#connectorTimeoutSeconds"), "the process settings");

    // a pasted URL becomes its host; a list separated by commas becomes several entries
    await typeHosts(page.div, "https://ESB.bank.local/hooks/loans,");
    await typeHosts(page.div, "*.cbi.ir, esb.bank.local,");
    await waitFor(() => page.div.querySelectorAll(".ant-select-selection-item").length === 2, "two hosts");
    expect(page.div.textContent).toContain("esb.bank.local");
    expect(page.div.textContent).toContain("*.cbi.ir");
    typeInto(input(page.div, "connectorTimeoutSeconds"), "45");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.path).toBe("/admin/settings/process");
    expect(put.body.connectorAllowedHosts).toEqual(["esb.bank.local", "*.cbi.ir"]);
    expect(put.body.connectorTimeoutSeconds).toBe(45);
    expect(put.body).toMatchObject({ connectorRetries: 3, aiTasks: true, maxStepsPerTransaction: 5000, livePushLimit: 300 });
    await page.unmount();
  });

  it("shows an entry stored with a scheme as the host it stands for, and saves it so", async () => {
    const { state, calls } = sections();
    state.process.connectorAllowedHosts = ["https://ESB.bank.local/hooks", "esb.bank.local"];
    const page = await renderRoutes([{ path: "/admin/integrations", element: <IntegrationsPage /> }], "/admin/integrations");
    await waitFor(() => page.div.querySelectorAll(".ant-select-selection-item").length === 1, "the stored host");
    expect(page.div.querySelector(".ant-select-selection-item")!.textContent).toBe("esb.bank.local");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    expect(calls.find((c) => c.method === "PUT")!.body.connectorAllowedHosts).toEqual(["esb.bank.local"]);
    await page.unmount();
  });

  it("does not save an entry that can never match a host", async () => {
    const { calls } = sections();
    const page = await renderRoutes([{ path: "/admin/integrations", element: <IntegrationsPage /> }], "/admin/integrations");
    await waitFor(() => !!page.div.querySelector("input#connectorTimeoutSeconds"), "the process settings");
    await typeHosts(page.div, "bank..local,");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => !!page.div.textContent?.includes("نام میزبان نیست"), "the error");
    expect(calls.some((c) => c.method === "PUT")).toBe(false);
    await page.unmount();
  });

  it("keeps an address range as typed and refuses it as a range", async () => {
    const { calls } = sections();
    const page = await renderRoutes([{ path: "/admin/integrations", element: <IntegrationsPage /> }], "/admin/integrations");
    await waitFor(() => !!page.div.querySelector("input#connectorTimeoutSeconds"), "the process settings");
    await typeHosts(page.div, "10.0.0.0/8,");
    await waitFor(() => page.div.querySelectorAll(".ant-select-selection-item").length === 1, "the entry");
    expect(page.div.querySelector(".ant-select-selection-item")!.textContent).toBe("10.0.0.0/8"); // not «10.0.0.0»
    await click(button(page.div, "ذخیره"));
    await waitFor(() => !!page.div.textContent?.includes("بازهٔ نشانی است"), "the error");
    expect(page.div.textContent).toContain("«10.0.0.0/8» بازهٔ نشانی است؛ این فهرست بازه نمی‌پذیرد، میزبان‌ها را یکی‌یکی بنویسید.");
    expect(calls.some((c) => c.method === "PUT")).toBe(false);
    await page.unmount();
  });

  it("switches automation off and keeps the stored webhook signing key", async () => {
    const { calls } = sections();
    const page = await renderRoutes([{ path: "/admin/integrations", element: <IntegrationsPage /> }], "/admin/integrations?tab=automation");
    await waitFor(() => !!page.div.querySelector("input#maxChainDepth"), "the automation settings");
    await click(input(page.div, "enabled"));
    typeInto(input(page.div, "maxRecipients"), "50");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.path).toBe("/admin/settings/automation");
    expect(put.body).toMatchObject({ enabled: false, maxRecipients: 50, maxChainDepth: 3, webhookSigningSecret: MASK });
    await page.unmount();
  });
});
