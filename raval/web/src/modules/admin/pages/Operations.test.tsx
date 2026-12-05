// «عملیات و پشتیبان» edits the documents and reports settings sections (permission manage_system, as the server's
// DocumentSettings and ReportSettings require): before these tabs they could only be changed through the API.
import { afterEach, describe, expect, it, vi } from "vitest";
import OperationsPage from "./Operations";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

const auth = vi.hoisted(() => ({ codes: new Set<string>() }));
vi.mock("@/app/auth", () => ({
  useAuth: () => ({ can: (c: string) => auth.codes.has(c), canAny: (cs: string[]) => cs.some((c) => auth.codes.has(c)) }),
}));

function sections() {
  const state = {
    documents: {
      recycleBinDays: 93, chunkTargetTokens: 650, chunkMaxTokens: 800, chunkOverlapTokens: 80, maxExtractChars: 4_000_000, embedBatch: 32,
      ragContextChunks: 6, ragContextChars: 14_000, minRelevance: 0.5, minVectorSimilarity: 0.55, maxZipEntries: 2000, maxZipTotalMb: 2048,
    } as Record<string, any>,
    reports: {
      queryTimeoutSeconds: 20, maxRows: 5000, cacheSeconds: 60, aiQuestions: true, aiNarrative: true, insightsEnabled: true, insightsAt: "05:30",
      aiRecommendations: true,
    } as Record<string, any>,
    forms: { commentEditMinutes: 60 } as Record<string, any>,
  };
  const calls = fakeApi({
    "GET /admin/settings/documents": () => state.documents,
    "PUT /admin/settings/documents": (body) => (state.documents = { ...body }),
    "GET /admin/settings/reports": () => state.reports,
    "PUT /admin/settings/reports": (body) => (state.reports = { ...body }),
    "GET /admin/settings/forms": () => state.forms,
    "PUT /admin/settings/forms": (body) => (state.forms = { ...body }),
  });
  return { state, calls };
}

const input = (root: ParentNode, id: string) => {
  const el = root.querySelector<HTMLInputElement>(`input#${id}`);
  if (!el) throw new Error(`no input #${id}`);
  return el;
};

const tabs = (root: ParentNode) => [...root.querySelectorAll(".ant-tabs-tab-btn")].map((t) => t.textContent?.trim());

describe("operations settings tabs", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
    auth.codes.clear();
  });

  it("saves the documents settings", async () => {
    auth.codes.add("manage_system");
    const { calls } = sections();
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=documents");
    await waitFor(() => !!page.div.querySelector("input#recycleBinDays"), "the documents settings");
    expect(tabs(page.div)).toEqual(expect.arrayContaining(["اسناد", "گزارش‌ها"]));
    expect(input(page.div, "ragContextChunks").value).toBe("6");
    typeInto(input(page.div, "recycleBinDays"), "30");
    typeInto(input(page.div, "ragContextChunks"), "8");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.path).toBe("/admin/settings/documents");
    expect(put.body).toMatchObject({ recycleBinDays: 30, ragContextChunks: 8, chunkTargetTokens: 650, minRelevance: 0.5, maxZipTotalMb: 2048 });
    await page.unmount();
  });

  it("saves the reports settings, and not an insights time that is no time", async () => {
    auth.codes.add("manage_system");
    const { calls } = sections();
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=reports");
    await waitFor(() => !!page.div.querySelector("input#queryTimeoutSeconds"), "the reports settings");
    typeInto(input(page.div, "insightsAt"), "25:00");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => !!page.div.textContent?.includes("به شکل ۰۷:۳۰"), "the time error");
    expect(calls.some((c) => c.method === "PUT")).toBe(false);

    typeInto(input(page.div, "insightsAt"), "04:45");
    typeInto(input(page.div, "queryTimeoutSeconds"), "45");
    await click(input(page.div, "aiQuestions"));
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.path).toBe("/admin/settings/reports");
    expect(put.body).toMatchObject({ queryTimeoutSeconds: 45, insightsAt: "04:45", aiQuestions: false, aiNarrative: true, maxRows: 5000 });
    await page.unmount();
  });

  it("saves how long the author of a comment may still change it", async () => {
    auth.codes.add("manage_system");
    const { calls } = sections();
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=forms");
    await waitFor(() => !!page.div.querySelector("input#commentEditMinutes"), "the forms settings");
    expect(input(page.div, "commentEditMinutes").value).toBe("60");
    typeInto(input(page.div, "commentEditMinutes"), "0");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.path).toBe("/admin/settings/forms");
    expect(put.body).toMatchObject({ commentEditMinutes: 0 });
    await page.unmount();
  });

  it("are shown only with the sections' permission", async () => {
    auth.codes.add("health");
    fakeApi({ "GET /admin/health": () => ({ status: "ok", version: "1.0.0", machine: "SRV", uptimeSeconds: 3600, checks: [] }) });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops");
    await waitFor(() => tabs(page.div).length > 0, "the tabs");
    expect(tabs(page.div)).not.toContain("اسناد");
    expect(tabs(page.div)).not.toContain("گزارش‌ها");
    expect(tabs(page.div)).not.toContain("فرم‌ها");
    await page.unmount();
  });
});
