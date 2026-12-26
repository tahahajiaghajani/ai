// «عملیات و پشتیبان» edits the documents and reports settings sections (permission manage_system, as the server's
// DocumentSettings and ReportSettings require): before these tabs they could only be changed through the API.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act } from "react";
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

// AntD renders its static toasts through a React root of its own, outside the test's act: closing them schedules a render
// that, left pending after the last test, ran once the file's environment was gone ("window is not defined", an unhandled
// error that failed the run). Inside act React does that work before the hook ends, while the document exists.
const closeMessages = () => act(async () => { message.destroy(); });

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
    fakeApi({
      "GET /admin/health": () => ({ status: "ok", version: "1.0.0", machine: "SRV", uptimeSeconds: 3600, checks: [] }),
      "GET /admin/alerts": () => ({ items: [] }),
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops");
    await waitFor(() => tabs(page.div).length > 0, "the tabs");
    expect(tabs(page.div)).not.toContain("اسناد");
    expect(tabs(page.div)).not.toContain("گزارش‌ها");
    expect(tabs(page.div)).not.toContain("فرم‌ها");
    expect(tabs(page.div)).not.toContain("پایگاه داده");
    await page.unmount();
  });
});

describe("database limits", () => {
  afterEach(async () => {
    await closeMessages();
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

// «کلید اصلی»: backups never hold the master key, so a system administrator takes its escrow here (a file of the key
// encrypted with a passphrase, downloaded and never kept by the server) and tests a file; others only see the status.
describe("master key escrow", () => {
  const keyId = "3f5a91c2d0e47b18";
  const escrowFile = { format: "raval-master-key-escrow", version: 1, id: "0193a5e1-0000-7000-8000-000000000001", keyId, source: "web" };
  let downloads: { name: string; blob: Blob }[] = [];

  function escrowApi(mayHold = true, extra: Record<string, (body: any) => unknown> = {}) {
    const state = { items: [] as any[] };
    const calls = fakeApi({
      ...extra,
      "GET /admin/key-escrow": () => ({ keyId, machine: "SRV-APP1", mayHold, minPassphrase: 12, items: state.items }),
      "POST /admin/key-escrow/export": (body) => {
        state.items = [{
          id: escrowFile.id, keyId, source: "web", createdAt: "2026-12-01T08:00:00Z", createdByName: "مدیر سامانه", machine: "SRV-APP1",
          note: body.note ?? null, verifiedAt: null, current: true,
        }];
        return { fileName: `raval-master-key-${keyId}.json`, file: escrowFile };
      },
      "POST /admin/key-escrow/verify": (body) => (body.file.includes("other-key")
        ? { keyId: "0123456789abcdef", current: false, currentKeyId: keyId }
        : { keyId, current: true, currentKeyId: keyId, escrowId: escrowFile.id }),
    });
    return { state, calls };
  }

  beforeEach(() => {
    downloads = [];
    let last: Blob | undefined;
    Object.assign(URL, { createObjectURL: (b: Blob) => { last = b; return "blob:escrow"; }, revokeObjectURL: () => {} });
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      downloads.push({ name: this.download, blob: last! });
    });
    vi.spyOn(message, "success");
    vi.spyOn(message, "error");
  });

  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
    auth.codes.clear();
  });

  async function choose(root: ParentNode, name: string, text: string) {
    const picker = root.querySelector<HTMLInputElement>('input[type="file"]');
    if (!picker) throw new Error("no file input");
    Object.defineProperty(picker, "files", { value: [new File([text], name, { type: "application/json" })], configurable: true });
    await act(async () => { picker.dispatchEvent(new Event("change", { bubbles: true })); });
  }

  it("takes an escrow with the passphrase given twice and downloads the file", async () => {
    auth.codes.add("manage_system");
    const { calls } = escrowApi();
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=key");
    await waitFor(() => !!page.div.querySelector("input#escrowExport_passphrase"), "the export form");
    expect(page.div.textContent).toContain(keyId);
    expect(page.div.textContent).toContain("از کلید فعلی نسخهٔ امانی گرفته نشده است.");

    typeInto(input(page.div, "escrowExport_passphrase"), "a long passphrase 1403");
    typeInto(input(page.div, "escrowExport_repeat"), "a long passphrase 1404");
    await click(button(page.div, "گرفتن و دریافت فایل"));
    await waitFor(() => !!page.div.textContent?.includes("دو گذرواژه یکی نیستند."), "the mismatch");
    expect(calls.some((c) => c.method === "POST")).toBe(false);

    typeInto(input(page.div, "escrowExport_repeat"), "a long passphrase 1403");
    typeInto(input(page.div, "escrowExport_note"), "گاوصندوق شعبهٔ ۱۲");
    await click(button(page.div, "گرفتن و دریافت فایل"));
    await waitFor(() => downloads.length > 0, "the download");
    const post = calls.find((c) => c.method === "POST")!;
    expect(post.path).toBe("/admin/key-escrow/export");
    expect(post.body).toEqual({ passphrase: "a long passphrase 1403", note: "گاوصندوق شعبهٔ ۱۲" });
    expect(downloads[0].name).toBe(`raval-master-key-${keyId}.json`);
    expect(JSON.parse(await downloads[0].blob.text())).toEqual(escrowFile);
    expect(message.success).toHaveBeenCalledWith("نسخهٔ امانی ساخته شد؛ فایل و گذرواژه را جدا از پشتیبان‌ها نگه دارید.");
    await waitFor(() => !!page.div.textContent?.includes("از کلید فعلی نسخهٔ امانی گرفته شده است."), "the escrowed status");
    expect(page.div.textContent).toContain("گاوصندوق شعبهٔ ۱۲");
    expect(page.div.textContent).toContain("آزموده نشده");
    expect(input(page.div, "escrowExport_passphrase").value).toBe("");
    await page.unmount();
  });

  it("tests a file with its passphrase and tells a file of another key apart", async () => {
    auth.codes.add("manage_system");
    const { calls } = escrowApi();
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=key");
    await waitFor(() => !!page.div.querySelector("input#escrowVerify_passphrase"), "the test form");
    expect(button(page.div, "آزمودن").disabled).toBe(true);

    await choose(page.div, "raval-master-key.json", JSON.stringify(escrowFile));
    await waitFor(() => !!page.div.textContent?.includes("raval-master-key.json"), "the chosen file");
    typeInto(input(page.div, "escrowVerify_passphrase"), "a long passphrase 1403");
    await click(button(page.div, "آزمودن"));
    await waitFor(() => !!page.div.textContent?.includes("کلید اصلی همین سرور را نگه می‌دارد"), "the result");
    const post = calls.find((c) => c.path === "/admin/key-escrow/verify")!;
    expect(post.body).toEqual({ file: JSON.stringify(escrowFile), passphrase: "a long passphrase 1403" });

    await choose(page.div, "old-server.json", JSON.stringify({ ...escrowFile, note: "other-key" }));
    await waitFor(() => !!page.div.textContent?.includes("old-server.json"), "the second file");
    typeInto(input(page.div, "escrowVerify_passphrase"), "a long passphrase 1403");
    await click(button(page.div, "آزمودن"));
    await waitFor(() => !!page.div.textContent?.includes("کلید دیگری"), "the other key");
    expect(page.div.textContent).toContain("0123456789abcdef");
    await page.unmount();
  });

  it("shows the status but neither form to whoever may not hold the key", async () => {
    auth.codes.add("health");
    escrowApi(false, {
      "GET /admin/health": () => ({ status: "ok", version: "1.0.0", machine: "SRV", uptimeSeconds: 3600, checks: [] }),
      "GET /admin/alerts": () => ({ items: [] }),
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=key");
    await waitFor(() => !!page.div.textContent?.includes("فقط برای مدیر سامانه"), "the notice");
    expect(tabs(page.div)).toContain("کلید اصلی");
    expect(page.div.querySelector("input#escrowExport_passphrase")).toBeNull();
    expect(page.div.querySelector("input#escrowVerify_passphrase")).toBeNull();
    expect(page.div.textContent).toContain(keyId);
    await page.unmount();
  });

  it("warns on the backups tab while the key has no escrow", async () => {
    auth.codes.add("backups");
    fakeApi({
      "GET /admin/backups": () => ({ folder: "D:\\RavalData\\backups", freeBytes: 1e11, pgDump: "pg_dump", keyId, keyEscrowed: false, items: [] }),
      "GET /admin/settings/backup": () => ({ enabled: true, at: "02:00", keepDays: 14, path: null }),
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=backup");
    await waitFor(() => !!page.div.textContent?.includes("از کلید اصلی نسخهٔ امانی گرفته نشده است"), "the warning");
    expect(page.div.querySelector('a[href="/admin/ops?tab=key"]')).not.toBeNull();
    expect(page.div.textContent).toContain("--key-file");
    // a command longer than its card scrolls inside it, on the theme's fill, instead of running out of the card
    const command = [...page.div.querySelectorAll<HTMLElement>("pre")].find((p) => p.textContent!.includes("--key-file"))!;
    expect(command.style.overflowX).toBe("auto");
    expect(command.style.background).toBe("rgba(0, 0, 0, 0.04)");
    await page.unmount();
  });

  it("shows raval.json's backup folder read-only, and names one the settings kept until the section is saved", async () => {
    auth.codes.add("backups");
    const state = { earlierFolder: "\\\\nas\\backups" as string | null, saved: {} as Record<string, any> };
    const calls = fakeApi({
      "GET /admin/backups": () => ({ folder: "D:\\RavalData\\backups", machine: "SRV-APP1", earlierFolder: state.earlierFolder, freeBytes: 1e11, pgDump: "pg_dump", items: [] }),
      "GET /admin/settings/backup": () => ({ enabled: true, at: "02:00", keepDays: 14, maxImportGb: 50 }),
      "PUT /admin/settings/backup": (body) => { state.saved = body; state.earlierFolder = null; return body; },
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=backup");
    await waitFor(() => !!page.div.textContent?.includes("دیگر به کار نمی‌رود"), "the earlier folder");
    // the folder is shown, never an input of the form
    expect(page.div.querySelector("input#path")).toBeNull();
    const shown = [...page.div.querySelectorAll<HTMLElement>("pre")].map((p) => p.textContent);
    expect(shown).toEqual(expect.arrayContaining(["D:\\RavalData\\backups", "\\\\nas\\backups"]));
    expect(page.div.textContent).toContain("paths.backups");
    expect(page.div.textContent).toContain("SRV-APP1");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    expect(state.saved).not.toHaveProperty("path");
    // the save drops it: the list is read again and the warning goes
    await waitFor(() => !page.div.textContent?.includes("دیگر به کار نمی‌رود"), "the warning gone");
    await closeMessages();
    await page.unmount();
  });
});

describe("health alerts and monitoring", () => {
  afterEach(async () => {
    await closeMessages();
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

describe("hardware tier", () => {
  afterEach(async () => {
    await closeMessages();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
    auth.codes.clear();
  });

  const status = (over: Record<string, any> = {}) => ({
    machine: "LAPTOP-7", tier: "laptop", configured: "auto", source: "خودکار: این دستگاه لپ‌تاپ است.", saved: "auto", pending: false,
    environment: null, auto: "laptop", server: "medium", canRestart: true, mayChange: true, maxConnections: 60, chassis: "نوت‌بوک",
    hardware: {
      cpuName: "Intel(R) Core(TM) i7-1165G7 @ 2.80GHz", cpuClass: "mobile", logicalCores: 8, physicalCores: 4, totalRamMb: 32768,
      gpus: [{ name: "Intel(R) Iris(R) Xe Graphics", vendor: "Intel", totalMb: 128, class: "mobile" }], battery: true, virtual: false,
      kind: { laptop: true, reason: "portable chassis (notebook)", persian: "بدنهٔ دستگاه قابل حمل است (نوت‌بوک)." },
    },
    tiers: [
      { tier: "laptop", dbPoolSize: 12, workers: 10, aiSlots: 1, aiContext: 4096, aiThreads: 2, modelTier: "lite", fits: true },
      { tier: "small", dbPoolSize: 20, workers: 11, aiSlots: 2, aiContext: 8192, aiThreads: 3, modelTier: "standard", fits: true },
      { tier: "medium", dbPoolSize: 30, workers: 18, aiSlots: 4, aiContext: 16384, aiThreads: 3, modelTier: "standard", fits: true },
      { tier: "large", dbPoolSize: 50, workers: 24, aiSlots: 6, aiContext: 32768, aiThreads: 3, modelTier: "large", fits: false },
      { tier: "xlarge", dbPoolSize: 80, workers: 32, aiSlots: 8, aiContext: 65536, aiThreads: 3, modelTier: "large", fits: false },
    ],
    ...over,
  });

  const radio = (root: ParentNode, label: string) => {
    const found = [...root.querySelectorAll<HTMLLabelElement>("label.ant-radio-wrapper")].find((l) => l.textContent?.startsWith(label));
    if (!found) throw new Error(`no choice ${label}`);
    return found.querySelector("input")!;
  };

  it("shows why the machine got its tier and changes it with a restart of the service", async () => {
    auth.codes.add("manage_system");
    let state = status();
    const calls = fakeApi({
      "GET /admin/hardware": () => state,
      "PUT /admin/hardware/profile": (body) => {
        state = status({ saved: body.profile });
        return { profile: body.profile, tier: "medium", pending: false, restarting: true };
      },
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=hardware");
    await waitFor(() => !!page.div.textContent?.includes("بدنهٔ دستگاه قابل حمل است"), "the decision");
    const text = page.div.textContent ?? "";
    expect(tabs(page.div)).toContain("سخت‌افزار");
    expect(text).toContain("لپ‌تاپ یا آزمایشی");
    expect(text).toContain("i7-1165G7");
    expect(text).toContain("نوت‌بوک");
    expect(text).toContain("سبک (لپ‌تاپ)");
    // large and xlarge need PostgreSQL set up for them first: shown, not offered
    expect(text).toContain("با raval setup");
    expect(radio(page.div, "سرور بزرگ").disabled).toBe(true);
    expect(radio(page.div, "خودکار").checked).toBe(true);
    expect(button(page.div, "ثبت").disabled).toBe(true);
    await click(radio(page.div, "سرور"));
    await click(button(page.div, "ثبت"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the change");
    expect(calls.find((c) => c.method === "PUT")!.body).toEqual({ profile: "server", restart: true });
    // the page finishes the change before the test ends: its notice shown (closed after the test), the tier read again
    await waitFor(() => calls.filter((c) => c.method === "GET" && c.path === "/admin/hardware").length > 1, "the tier read again");
    await page.unmount();
  });

  it("shows operators the tier and a change waiting for the next start, without the form", async () => {
    auth.codes.add("health");
    fakeApi({
      "GET /admin/hardware": () => status({ mayChange: false, canRestart: false, saved: "server", pending: true }),
    });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=hardware");
    await waitFor(() => !!page.div.textContent?.includes("فقط برای مدیر سامانه"), "the notice");
    expect(page.div.textContent).toContain("در raval.json «سرور» ثبت شده");
    expect(page.div.querySelector("label.ant-radio-wrapper")).toBeNull();
    await page.unmount();
  });
});
