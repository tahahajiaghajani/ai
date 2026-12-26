// AI admin → «وضعیت»: the hardware profile is named in Persian (HARDWARE_TIERS, as «پایش منابع» names it), not by its
// code («laptop», «xlarge»). Run: npx vitest run src/modules/ai/admin
import { afterEach, describe, expect, it, vi } from "vitest";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { AiOverview } from "../types";
import { StatusTab } from "./StatusTab";

function overview(tier: string, modelTier: string): AiOverview {
  return {
    status: {
      enabled: true, queued: 0, running: 0, pressure: "normal",
      capabilities: [{ capability: "chat", available: true, model: "qwen3-4b", provider: "local", state: "ready", message: null }],
    },
    embeddingModel: "bge-m3", embeddingDimensions: 1024,
    runtime: { enabled: true, llamaDir: "C:\\Raval\\llama", builds: [], roles: [] },
    profile: { tier, aiSlots: 2, aiContext: 8192, aiThreads: 6, modelTier },
    hardware: {
      os: "Windows Server 2022", machine: "SRV-01", logicalCores: 16, physicalCores: 8, avx2: true, avx512: false, totalRamMb: 65536,
      availableRamMb: 32768, dataDiskFreeMb: 204800, gpus: [],
    },
    pressure: "normal", availableRamMb: 32768, queue: { waiting: 0, running: 0 },
    metrics: {
      waitP50Ms: 0, waitP95Ms: 0, tokensPerSecond: 0, generationTokensPerSecond: 0, completedLastHour: 0, errorsLastHour: 0, timeoutsLastHour: 0,
      cancelledLastHour: 0, rejectedLastHour: 0, tokensLastHour: 0, totalCompleted: 0, totalRejected: 0, classes: [],
    },
    settings: { enabled: true, slots: 0, dailyTokenQuota: 0, perUserConcurrency: 2, maxQueue: 200 },
  };
}

async function profileText(tier: string, modelTier: string) {
  fakeApi({ "GET /ai/admin/overview": () => overview(tier, modelTier) });
  const page = await renderRoutes([{ path: "/ai/admin", element: <StatusTab /> }], "/ai/admin");
  await waitFor(() => !!page.div.textContent?.includes("سخت‌افزار و نمایهٔ منابع"), "the status tab");
  const row = [...page.div.querySelectorAll(".ant-descriptions-row")].find((r) => r.textContent?.includes("نمایه") && r.textContent.includes("مدل پیشنهادی"));
  const text = row?.textContent ?? "";
  await page.unmount();
  return text;
}

describe("AI status tab", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("names the hardware profile and the suggested model size in Persian", async () => {
    const laptop = await profileText("laptop", "lite");
    expect(laptop).toContain("لپ‌تاپ یا آزمایشی");
    expect(laptop).toContain("سبک (لپ‌تاپ)");
    expect(laptop).not.toMatch(/laptop|lite/);
    const xlarge = await profileText("xlarge", "large");
    expect(xlarge).toContain("سرور خیلی بزرگ");
    expect(xlarge).not.toMatch(/xlarge/);
  });
});
