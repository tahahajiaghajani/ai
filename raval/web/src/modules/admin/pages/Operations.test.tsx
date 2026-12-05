// «عملیات و پشتیبان» edits the documents and reports settings sections (permission manage_system, as the server's
// DocumentSettings and ReportSettings require): before these tabs they could only be changed through the API.
import { afterEach, describe, expect, it, vi } from "vitest";
import { message } from "antd";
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
  };
  const calls = fakeApi({
    "GET /admin/settings/documents": () => state.documents,
    "PUT /admin/settings/documents": (body) => (state.documents = { ...body }),
    "GET /admin/settings/reports": () => state.reports,
    "PUT /admin/settings/reports": (body) => (state.reports = { ...body }),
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

  it("are shown only with the sections' permission", async () => {
    auth.codes.add("health");
    fakeApi({
      "GET /admin/health": () => ({ status: "ok", version: "1.0.0", machine: "SRV", uptimeSeconds: 3600, checks: [] }),
      "GET /admin/alerts": () => ({ items: [] }),
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops");
    await waitFor(() => tabs(page.div).length > 0, "the tabs");
    expect(tabs(page.div)).not.toContain("اسناد");
    expect(tabs(page.div)).not.toContain("گزارش‌ها");
    expect(tabs(page.div)).not.toContain("پایگاه داده");
    await page.unmount();
  });
});

describe("database limits", () => {
  afterEach(() => {
    message.destroy();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
    auth.codes.clear();
  });

  it("saves the time limits of requests, exports and jobs", async () => {
    auth.codes.add("manage_system");
    let state: Record<string, any> = { requestSeconds: 30, requestLockSeconds: 5, exportSeconds: 300, jobSeconds: 600, backgroundLockSeconds: 30 };
    const calls = fakeApi({
      "GET /admin/settings/database": () => state,
      "PUT /admin/settings/database": (body) => (state = { ...body }),
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=database");
    await waitFor(() => !!page.div.querySelector("input#requestSeconds"), "the database settings");
    expect(tabs(page.div)).toContain("پایگاه داده");
    expect(input(page.div, "requestLockSeconds").value).toBe("5");
    expect(input(page.div, "jobSeconds").value).toBe("600");
    typeInto(input(page.div, "requestSeconds"), "45");
    typeInto(input(page.div, "exportSeconds"), "900");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.path).toBe("/admin/settings/database");
    expect(put.body).toEqual({ requestSeconds: 45, requestLockSeconds: 5, exportSeconds: 900, jobSeconds: 600, backgroundLockSeconds: 30 });
    await page.unmount();
  });
});

describe("health alerts and monitoring", () => {
  afterEach(() => {
    // the saved toast's close timer would fire after the test environment is gone
    message.destroy();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
    auth.codes.clear();
  });

  it("lists the open and the resolved alerts on the health tab", async () => {
    auth.codes.add("health");
    fakeApi({
      "GET /admin/health": () => ({ status: "warning", version: "1.0.0", machine: "SRV", uptimeSeconds: 7200, checks: [] }),
      "GET /admin/alerts": () => ({
        items: [
          {
            key: "queue:ingest", rule: "queue", severity: "critical", title: "صف کارهای ingest پیش نمی‌رود",
            message: "قدیمی‌ترین کار آماده در این خط ۷۵ دقیقه است که منتظر است.", since: "2026-12-01T08:00:00Z",
            checkedAt: "2026-12-01T09:15:00Z", checkedBy: "SRV-APP1", notifiedAt: "2026-12-01T08:30:00Z", notifiedSeverity: "critical", notices: 2,
          },
          {
            key: "disk:data@SRV-APP1", rule: "disk", severity: "ok", title: "فضای دیسک داده‌ها رو به پایان است",
            message: "۴۰ گیگابایت آزاد (۲۰٪) برای پوشهٔ D:\\Raval روی SRV-APP1.", since: "2026-12-01T07:00:00Z",
            checkedAt: "2026-12-01T09:15:00Z", checkedBy: "SRV-APP1", notifiedAt: "2026-12-01T07:10:00Z", notifiedSeverity: "ok", notices: 2,
          },
        ],
      }),
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=health");
    await waitFor(() => !!page.div.textContent?.includes("صف کارهای ingest پیش نمی‌رود"), "the alerts");
    const text = page.div.textContent ?? "";
    expect(text).toContain("بحرانی");
    expect(text).toContain("رفع شد");
    expect(text).toContain("SRV-APP1");
    expect(tabs(page.div)).not.toContain("پایش و هشدار");
    await page.unmount();
  });

  it("saves the monitoring settings and shows where monitoring tools read", async () => {
    auth.codes.add("manage_system");
    let state: Record<string, any> = {
      alertsEnabled: true, alertEmail: true, repeatHours: 12, queueStuckMinutes: 30, memoryPressureMinutes: 10, aiDownMinutes: 10,
      certificateWarnDays: 30, diskWarnPercent: 10, diskWarnGb: 10,
    };
    const calls = fakeApi({
      "GET /admin/settings/monitoring": () => state,
      "PUT /admin/settings/monitoring": (body) => (state = { ...body }),
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=monitoring");
    await waitFor(() => !!page.div.querySelector("input#queueStuckMinutes"), "the monitoring settings");
    expect(tabs(page.div)).toContain("پایش و هشدار");
    expect(page.div.textContent).toContain("/api/health/ready");
    expect(page.div.textContent).toContain("/api/admin/metrics");
    expect(input(page.div, "repeatHours").value).toBe("12");
    typeInto(input(page.div, "queueStuckMinutes"), "45");
    await click(input(page.div, "alertEmail"));
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.path).toBe("/admin/settings/monitoring");
    expect(put.body).toMatchObject({ queueStuckMinutes: 45, alertEmail: false, alertsEnabled: true, repeatHours: 12, diskWarnGb: 10 });
    await page.unmount();
  });
});
