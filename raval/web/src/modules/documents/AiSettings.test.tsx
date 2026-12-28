// AI governance of a library: its AI is off until a holder of «مدیریت دسترسی» turns it on after seeing who reads the
// library (the access review); confidential and secret libraries have no AI; the document page says why its AI is off.
// Run: npx vitest run src/modules/documents
import { message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Workspace } from "@/app/modules";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { DocumentPage } from "./DocumentPage";
import { DEFAULT_SETTINGS, LibrariesTab, LibrarySettingsDrawer } from "./Libraries";
import type { AiReview, DocDetail, Library, LibrarySettings } from "./types";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1" } }, can: () => false }) }));

const library = (permissions: string[], settings: Partial<LibrarySettings> = {}): Library => ({
  id: "l1", workspaceId: "w1", securableId: "s1", key: "rules", name: "آیین‌نامه‌ها", createdAt: "2026-01-01T00:00:00Z", permissions,
  settings: { ...DEFAULT_SETTINGS, ...settings },
});

const review: AiReview = {
  sensitivity: "internal", aiEnabled: false, activeUsers: 420, readers: 420, uniqueFolders: 2, uniqueDocuments: 1,
  grants: [
    { principalType: "everyone", principalId: null, name: "همهٔ کاربران", level: "خواندن", people: 420, ai: true, conditional: false, large: true },
    { principalType: "group", principalId: "g1", name: "حقوقی", level: "ویرایش", people: 6, ai: true, conditional: false, large: false },
  ],
  warnings: ["همهٔ کاربران (۴۲۰ نفر) اسناد این کتابخانه را می‌خوانند و پاسخ‌های هوش مصنوعی همهٔ آن‌ها از این اسناد هم ساخته خواهد شد."],
};

beforeEach(() => {
  for (const kind of ["success", "error", "info"] as const) vi.spyOn(message, kind).mockImplementation((() => Promise.resolve(true)) as any);
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const aiSwitch = () => document.querySelector<HTMLButtonElement>('button[role="switch"][aria-label="هوش مصنوعی"]')!;
const summarySwitch = () => document.querySelector<HTMLButtonElement>('button[role="switch"][aria-label="خلاصهٔ خودکار"]')!;
const classification = () => [...document.querySelectorAll<HTMLElement>(".ant-form-item")]
  .find((f) => f.querySelector("label")?.textContent === "طبقه‌بندی")?.querySelector<HTMLElement>(".ant-select");
const hasText = (text: string) => document.body.textContent!.includes(text);

async function drawer(lib: Library, routes: Record<string, (body: any) => unknown> = {}) {
  const calls = fakeApi({ "GET /directory/search": () => [], "PUT /libraries/l1": () => ({ ok: true }), ...routes });
  const page = await renderRoutes([{ path: "/x", element: <LibrarySettingsDrawer library={lib} open onClose={() => {}} /> }], "/x");
  await waitFor(() => !!aiSwitch(), "the AI switch");
  return { calls, page };
}

describe("a library's AI", () => {
  it("is turned on after the access review", async () => {
    const { calls, page } = await drawer(library(["view", "manage_lists", "manage_permissions"], { aiExcluded: [] }), {
      "GET /libraries/l1/ai-review": () => review,
    });
    expect(aiSwitch().getAttribute("aria-checked")).toBe("false");
    expect(summarySwitch().disabled).toBe(true); // summaries are AI too
    expect(hasText("هوش مصنوعی برای این افراد خاموش باشد")).toBe(false);

    await click(aiSwitch());
    const modal = () => [...document.querySelectorAll<HTMLElement>(".ant-modal")].find((m) => m.textContent!.includes("روشن کردن هوش مصنوعی"));
    await waitFor(() => !!modal()?.textContent!.includes("۴۲۰ نفر"), "the review");
    expect(calls.some((c) => c.path === "/libraries/l1/ai-review")).toBe(true);
    expect(modal()!.textContent).toContain("گسترده");
    expect(modal()!.textContent).toContain("حقوقی");
    expect(aiSwitch().getAttribute("aria-checked")).toBe("false"); // not before it is confirmed
    await click(button(modal()!, "روشن شود"));
    await waitFor(() => aiSwitch().getAttribute("aria-checked") === "true", "the switch on");
    expect(summarySwitch().disabled).toBe(false);
    expect(hasText("هوش مصنوعی برای این افراد خاموش باشد")).toBe(true);

    await click(button(document.body, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const sent = calls.find((c) => c.method === "PUT")!.body.settings;
    expect(sent.aiEnabled).toBe(true);
    expect(sent.sensitivity).toBe("internal");
    expect(sent.aiExcluded).toEqual([]);
    await page.unmount();
  });

  it("is left as it is by those who do not manage the library's permissions", async () => {
    const { calls, page } = await drawer(library(["view", "manage_lists"], { aiEnabled: true }));
    expect(aiSwitch().disabled).toBe(true);
    expect(classification()?.className).toContain("ant-select-disabled");
    expect(hasText("هوش مصنوعی برای این افراد خاموش باشد")).toBe(false);
    // the automatic summaries of a library whose AI is on are theirs to change
    expect(summarySwitch().disabled).toBe(false);
    await click(summarySwitch());
    await click(button(document.body, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const sent = calls.find((c) => c.method === "PUT")!.body.settings;
    expect(sent.autoSummary).toBe(true);
    expect(sent.aiEnabled).toBe(true);
    expect("aiExcluded" in sent).toBe(false); // never sent: the server keeps the exclusions
    await page.unmount();
  });

  it("cannot be turned on for a secret library", async () => {
    const { page } = await drawer(library(["view", "manage_lists", "manage_permissions"], { sensitivity: "secret", aiExcluded: [] }));
    expect(aiSwitch().disabled).toBe(true);
    expect(summarySwitch().disabled).toBe(true);
    expect(hasText("اسناد محرمانه و سری به هیچ مدل هوش مصنوعی داده نمی‌شوند.")).toBe(true);
    await page.unmount();
  });

  it("shows on the library cards with the classification", async () => {
    const ws: Workspace = { id: "w1", securableId: "ws1", key: "legal", name: "حقوقی", permissions: ["view"] };
    fakeApi({
      "GET /libraries": () => [
        { ...library(["view"], { sensitivity: "secret" }), id: "l1", name: "پرونده‌های سری" },
        { ...library(["view"], { aiEnabled: true }), id: "l2", name: "بخشنامه‌ها" },
      ],
    });
    const page = await renderRoutes([{ path: "/w", element: <LibrariesTab ws={ws} /> }], "/w");
    const card = (name: string) => [...page.div.querySelectorAll<HTMLElement>(".ant-card")].find((c) => c.textContent!.includes(name));
    await waitFor(() => !!card("بخشنامه‌ها"), "the cards");
    expect(card("پرونده‌های سری")!.textContent).toContain("سری");
    expect(card("پرونده‌های سری")!.textContent).toContain("بدون هوش مصنوعی");
    expect(card("بخشنامه‌ها")!.textContent).not.toContain("بدون هوش مصنوعی");
    expect(card("بخشنامه‌ها")!.textContent).toContain("هوش مصنوعی");
    await page.unmount();
  });
});

describe("a document whose AI is off for the person", () => {
  const detail = (aiOff: string | null) => ({
    id: "d1", libraryId: "l1", folderId: null, name: "آیین‌نامه.txt", status: "published", versionLabel: "1.0", metadata: {}, tags: [],
    indexStatus: "indexed", createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z", seesCurrent: true, visibleVersionId: "v1",
    version: { id: "v1", label: "1.0", status: "published", size: 10, createdAt: "2026-12-01T08:00:00Z", indexStatus: "indexed" },
    library: { id: "l1", name: "آیین‌نامه‌ها", workspaceId: "w1", securableId: "s1", settings: { ...DEFAULT_SETTINGS, aiEnabled: true }, aiOff },
    folderPath: [], permissions: ["view", "edit", "ai"], effectiveSecurableId: "s1", preview: "text",
  }) as DocDetail;

  it("says why, and offers neither questions nor a summary", async () => {
    fakeApi({
      "GET /documents/d1": () => detail("هوش مصنوعی این کتابخانه برای شما خاموش است."),
      "GET /documents/d1/preview": () => "متن",
      "GET /rag/status": () => ({ chat: true, embed: true, rerank: false }),
      "GET /rag/conversations": () => [],
    });
    const page = await renderRoutes([{ path: "/documents/:id", element: <DocumentPage /> }], "/documents/d1");
    const tab = (label: string) => [...page.div.querySelectorAll<HTMLElement>(".ant-tabs-tab-btn")].find((t) => t.textContent === label)!;
    await waitFor(() => !!tab("پرسش از این سند"), "the tabs");
    await click(tab("پرسش از این سند"));
    await waitFor(() => page.div.textContent!.includes("هوش مصنوعی این کتابخانه برای شما خاموش است."), "the reason");
    await click(tab("خلاصه"));
    await waitFor(() => [...page.div.querySelectorAll(".ant-empty-description")].some((e) => e.textContent!.includes("برای شما خاموش")), "the summary tab");
    expect([...page.div.querySelectorAll("button")].some((b) => b.textContent?.includes("ساخت خلاصه"))).toBe(false);
    await page.unmount();
  });
});
