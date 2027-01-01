// The summary tab of a document: a long document is summarised part by part, and the tab says how far its summary has
// got until the summary of the whole is written.
// Run: npx vitest run src/modules/documents
import { message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { DocumentPage } from "./DocumentPage";
import { DEFAULT_SETTINGS } from "./Libraries";
import type { DocDetail } from "./types";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1" } }, can: () => false }) }));

beforeEach(() => {
  for (const kind of ["success", "error", "info"] as const) vi.spyOn(message, kind).mockImplementation((() => Promise.resolve(true)) as any);
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const detail = (extra: Partial<DocDetail>) => ({
  id: "d1", libraryId: "l1", folderId: null, name: "آیین‌نامهٔ تسهیلات.pdf", status: "published", versionLabel: "1.0", metadata: {}, tags: [],
  indexStatus: "indexed", createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z", seesCurrent: true, visibleVersionId: "v1",
  version: { id: "v1", label: "1.0", status: "published", size: 10, createdAt: "2026-12-01T08:00:00Z", indexStatus: "indexed" },
  library: { id: "l1", name: "آیین‌نامه‌ها", workspaceId: "w1", securableId: "s1", settings: { ...DEFAULT_SETTINGS, aiEnabled: true }, aiOff: null },
  folderPath: [], permissions: ["view", "edit", "ai"], effectiveSecurableId: "s1", preview: "text", summary: null, summarizing: null,
  ...extra,
}) as DocDetail;

async function summaryTab(doc: () => DocDetail) {
  const calls = fakeApi({
    "GET /documents/d1": () => doc(),
    "GET /documents/d1/preview": () => "متن",
    "GET /rag/status": () => ({ chat: true, embed: true, rerank: false }),
    "GET /rag/conversations": () => [],
  });
  const page = await renderRoutes([{ path: "/documents/:id", element: <DocumentPage /> }], "/documents/d1");
  const tab = () => [...page.div.querySelectorAll<HTMLElement>(".ant-tabs-tab-btn")].find((t) => t.textContent === "خلاصه");
  await waitFor(() => !!tab(), "the tabs");
  await click(tab()!);
  return { calls, page };
}

const has = (div: HTMLElement, text: string) => div.textContent!.includes(text);
const makeButton = (div: HTMLElement) => [...div.querySelectorAll<HTMLButtonElement>("button")].find((b) => /ساخت (خلاصه|دوباره)/.test(b.textContent ?? ""));

describe("the summary of a long document", () => {
  it("says how far it has got and shows the summary once it is written", async () => {
    let current = detail({ summarizing: { status: "running", done: 3, total: 9 } });
    const { calls, page } = await summaryTab(() => current);
    await waitFor(() => has(page.div, "در حال ساخت خلاصه: ۳ بخش از ۹ بخش سند خوانده شده است."), "the progress");
    await waitFor(() => !!makeButton(page.div), "the button");
    expect(makeButton(page.div)!.className).toContain("ant-btn-loading");
    expect(has(page.div, "خلاصه‌ای ساخته نشده است")).toBe(false);

    // the tab asks again while the summary is being made
    const asked = calls.filter((c) => c.path === "/documents/d1").length;
    current = detail({ summary: "این آیین‌نامه شرایط همهٔ تسهیلات کارکنان را از درخواست تا بازپرداخت تعیین می‌کند.", summaryAt: "2026-12-05T08:00:00Z" });
    await waitFor(() => has(page.div, "از درخواست تا بازپرداخت"), "the summary", 9000);
    expect(calls.filter((c) => c.path === "/documents/d1").length).toBeGreaterThan(asked);
    expect(has(page.div, "در حال ساخت خلاصه")).toBe(false);
    expect(makeButton(page.div)!.className).not.toContain("ant-btn-loading");
    await page.unmount();
  }, 15000);

  it("is not asked for in a tab out of sight", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    let hidden = false;
    Object.defineProperty(document, "hidden", { configurable: true, get: () => hidden });
    try {
      const { calls, page } = await summaryTab(() => detail({ summarizing: { status: "running", done: 3, total: 9 } }));
      await waitFor(() => has(page.div, "در حال ساخت خلاصه"), "the progress");
      const asked = () => calls.filter((c) => c.path === "/documents/d1").length;
      const before = asked();
      hidden = true;
      await vi.advanceTimersByTimeAsync(30_000);
      expect(asked()).toBe(before);
      hidden = false;
      await vi.advanceTimersByTimeAsync(5000);
      await waitFor(() => asked() > before, "the next look");
      await page.unmount();
    } finally {
      vi.useRealTimers();
      delete (document as any).hidden;
    }
  });

  it("says when every part is read and the whole is being summarised, or when it waits in the queue", async () => {
    const reading = await summaryTab(() => detail({ summarizing: { status: "queued", done: 9, total: 9 } }));
    await waitFor(() => has(reading.page.div, "هر ۹ بخش سند خوانده شده است؛ خلاصهٔ کل سند در حال ساخت است."), "the last step");
    await reading.page.unmount();
    document.body.innerHTML = "";

    const queued = await summaryTab(() => detail({ summarizing: { status: "queued", done: null, total: null } }));
    await waitFor(() => has(queued.page.div, "خلاصه در صف ساخت است."), "the queue");
    await queued.page.unmount();
    document.body.innerHTML = "";

    const running = await summaryTab(() => detail({ summarizing: { status: "running", done: null, total: null } }));
    await waitFor(() => has(running.page.div, "خلاصه در حال ساخت است."), "a short document's summary");
    await running.page.unmount();
  });
});
