// The resource monitor names AI capabilities, their states and the hardware profile in Persian, not by their API codes.
import { afterEach, describe, expect, it, vi } from "vitest";
import ResourcesPage from "./Resources";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";

// the chart needs a canvas, which jsdom does not have; it is not what this checks
vi.mock("echarts-for-react", () => ({ default: () => null }));

const resources = {
  snapshot: {
    at: "2026-12-01T10:00:00Z", cpuPercent: 12.5, totalRamMb: 8192, availableRamMb: 4096, memoryLoadPercent: 50, processWorkingSetMb: 300,
    gcHeapMb: 80, pressure: "normal", offPeak: false, activeRequests: 2,
  },
  cpuAverage: 10,
  profile: { tier: "laptop", dbPoolSize: 12, laneConcurrency: {}, aiSlots: 1, aiContext: 4096, aiThreads: 2, modelTier: "lite" },
  hardware: { os: "Windows Server 2022", physicalCores: 4, logicalCores: 4, totalRamMb: 8192, avx2: true, avx512: false, gpus: [], dataDiskFreeMb: 40960 },
  lanes: [{ lane: "engine", concurrency: 2, running: 0, paused: false, throttled: false, completed: 0, failed: 0, avgMs: 0 }],
  ai: {
    enabled: false, queued: 0, running: 0, pressure: "normal",
    capabilities: [
      { capability: "chat", available: false, model: null, provider: null, state: "off", message: "هوش مصنوعی در سامانه خاموش است." },
      { capability: "chatLarge", available: false, model: null, provider: null, state: "off", message: "هوش مصنوعی در سامانه خاموش است." },
      { capability: "embed", available: true, model: "bge-m3", provider: "local", state: "ready", message: null },
      { capability: "rerank", available: false, model: "bge-reranker", provider: "local", state: "unavailable", message: "سرویس مدل در دسترس نیست." },
    ],
  },
};

describe("resource monitor", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows capabilities, their states and the hardware profile in Persian", async () => {
    fakeApi({ "GET /admin/resources": () => resources });
    const page = await renderRoutes([{ path: "/admin/resources", element: <ResourcesPage /> }], "/admin/resources");
    await waitFor(() => !!page.div.textContent?.includes("رده سخت‌افزار"), "the page");
    const text = page.div.textContent ?? "";
    for (const label of ["گفتگو", "گفتگوی دقیق (مدل بزرگ)", "بردار معنایی (embedding)", "رتبه‌بندی دوباره (rerank)", "خاموش", "آماده", "در دسترس نیست", "لپ‌تاپ یا آزمایشی"])
      expect(text).toContain(label);
    // the codes themselves are gone (the model names stay as they are)
    expect(text).not.toMatch(/chatLarge|laptop|\boff\b|\bready\b|\bunavailable\b/);
    await page.unmount();
  });
});
