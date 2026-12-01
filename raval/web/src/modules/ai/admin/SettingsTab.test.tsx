// AI admin → «تنظیمات» → «دستورهای مدل (prompt)»: saving an override and going back to the default each confirm what
// happened; a refused save keeps the dialog open and confirms nothing. Run: npx vitest run src/modules/ai/admin
import { act } from "react";
import { createRoot } from "react-dom/client";
import { App as AntApp, ConfigProvider, message } from "antd";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import type { AiSettings, PromptInfo } from "../types";
import { SettingsTab } from "./SettingsTab";

const settings = {
  enabled: true, features: {}, slots: 0, reservedInteractiveSlots: 1, perUserConcurrency: 2, maxQueue: 200, maxQueuePerUser: 20,
  maxInteractiveWaitSeconds: 30, agingSeconds: 60, adaptiveConcurrency: true, targetFirstTokenMs: 3000, minTokensPerSecond: 2,
  embedBatchSize: 32, dailyTokenQuota: 0, interactiveTimeoutSeconds: 120, standardTimeoutSeconds: 300, backgroundTimeoutSeconds: 900,
  bulkTimeoutSeconds: 3600, stallTimeoutSeconds: 60, brownoutMaxTokens: 256, brownoutContextTokens: 2048, backend: "auto", gpuLayers: -1,
  contextPerSlot: 0, threads: 0, preloadChat: false, idleUnloadMinutes: 0, unloadIdleOnlyUnderPressure: true, loadTimeoutSeconds: 300,
  extraArgs: [], sensitiveData: "redact_external", allowExternalProviders: false, assistantMaxTokens: 1024, assistantMaxInputChars: 20000,
} satisfies AiSettings;

const title = "دستیار هوشمند: دستور سامانه";
let prompt: PromptInfo;
let refuse = false;
const calls: { method: string; path: string; body?: any }[] = [];

/** The server's prompt endpoints over fetch: PUT stores an override (or refuses, as for an empty text), DELETE drops it. */
function fakeServer() {
  vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
    const path = new URL(input, "http://raval.test").pathname.replace(/^\/api/, "");
    const method = init?.method ?? "GET";
    const body = typeof init?.body === "string" ? JSON.parse(init.body) : undefined;
    calls.push({ method, path, body });
    const reply = (status: number, data: unknown) => ({ ok: status < 400, status, text: async () => JSON.stringify(data) });
    if (method === "GET" && path === "/admin/settings/ai") return reply(200, settings);
    if (method === "GET" && path === "/ai/admin/prompts") return reply(200, [prompt]);
    if (path === `/ai/admin/prompts/${prompt.key}` && method === "PUT") {
      if (refuse) return reply(400, { status: 400, code: "bad_request", title: "متن دستور لازم است (حداکثر ۵۰٬۰۰۰ نویسه)." });
      prompt = { ...prompt, override: body.template, updatedAt: "2026-12-01T08:00:00Z" };
      return reply(200, { ok: true });
    }
    if (path === `/ai/admin/prompts/${prompt.key}` && method === "DELETE") {
      prompt = { ...prompt, override: null, updatedAt: null };
      return reply(200, { ok: true });
    }
    return reply(404, { status: 404, code: "not_found", title: "پیدا نشد." });
  }));
}

async function render() {
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } } });
  await act(async () => {
    root.render(
      // no motion: the dialog closes at once instead of on an animation jsdom never ends
      <ConfigProvider direction="rtl" wave={{ disabled: true }} theme={{ token: { motion: false } }}>
        <AntApp>
          <QueryClientProvider client={client}>
            <SettingsTab />
          </QueryClientProvider>
        </AntApp>
      </ConfigProvider>,
    );
  });
  return { div, unmount: () => act(async () => root.unmount()) };
}

async function waitFor(check: () => boolean, what: string, ms = 8000) {
  const until = Date.now() + ms;
  while (!check()) {
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await act(async () => { await new Promise((r) => setTimeout(r, 10)); });
  }
}

const click = (el: Element) => act(async () => { (el as HTMLElement).click(); });
const buttonIn = (root: ParentNode, text: string) => [...root.querySelectorAll("button")].find((b) => b.textContent?.trim() === text);
const promptRow = (div: HTMLElement) => [...div.querySelectorAll("tbody tr")].find((r) => r.textContent!.includes(prompt.key));
const status = (div: HTMLElement) => promptRow(div)?.querySelector(".ant-tag")?.textContent ?? "";
const dialog = () => document.querySelector<HTMLElement>(".ant-modal");
const dialogOpen = () => !!dialog() && getComputedStyle(dialog()!.closest(".ant-modal-wrap")!).display !== "none";

function typeInto(area: HTMLTextAreaElement, value: string) {
  Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(area, value);
  area.dispatchEvent(new Event("input", { bubbles: true }));
}

async function editAndSave(div: HTMLElement, text: string) {
  await click(buttonIn(promptRow(div)!, "ویرایش")!);
  await waitFor(() => !!dialog()?.querySelector("textarea"), "the prompt dialog");
  await act(async () => typeInto(dialog()!.querySelector("textarea")!, text));
  await click(dialog()!.querySelector(".ant-modal-footer .ant-btn-primary")!);
}

describe("prompt overrides", () => {
  beforeAll(() => {
    (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
    window.matchMedia ??= ((q: string) => ({ matches: false, media: q, onchange: null, addListener() {}, removeListener() {},
      addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false })) as any;
    globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as any;
  });
  beforeEach(() => {
    prompt = { key: "assistant.system", title, description: "متن راهنمای مدل در گفتگوی عمومی", default: "تو «دستیار روال» هستی.", override: null };
    refuse = false;
    calls.length = 0;
    // the toasts render through their own React root, which keeps working after the file ends: record them instead
    for (const kind of ["success", "error"] as const) vi.spyOn(message, kind).mockImplementation((() => Promise.resolve(true)) as any);
    fakeServer();
  });
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("confirms saving an override and going back to the default", async () => {
    const page = await render();
    await waitFor(() => status(page.div) === "پیش‌فرض", "the prompt list");

    await editAndSave(page.div, "تو دستیار بانک هستی؛ کوتاه پاسخ بده.");
    await waitFor(() => status(page.div).startsWith("تغییریافته"), "the saved override in the list");
    expect(calls.filter((c) => c.method === "PUT")).toEqual([
      { method: "PUT", path: "/ai/admin/prompts/assistant.system", body: { template: "تو دستیار بانک هستی؛ کوتاه پاسخ بده." } },
    ]);
    expect(dialogOpen()).toBe(false);
    expect(message.success).toHaveBeenCalledTimes(1);
    expect(message.success).toHaveBeenLastCalledWith(`«${title}» ذخیره شد.`);

    await click(buttonIn(promptRow(page.div)!, "بازگشت به پیش‌فرض")!);
    await waitFor(() => status(page.div) === "پیش‌فرض", "the default back in the list");
    expect(calls.filter((c) => c.method === "DELETE").map((c) => c.path)).toEqual(["/ai/admin/prompts/assistant.system"]);
    expect(message.success).toHaveBeenCalledTimes(2);
    expect(message.success).toHaveBeenLastCalledWith(`«${title}» به متن پیش‌فرض بازگشت.`);
    expect(message.error).not.toHaveBeenCalled();
    await page.unmount();
  }, 30_000);

  it("keeps the dialog open and confirms nothing when the server refuses the text", async () => {
    refuse = true;
    const page = await render();
    await waitFor(() => status(page.div) === "پیش‌فرض", "the prompt list");

    await editAndSave(page.div, " ");
    await waitFor(() => (message.error as unknown as { mock: { calls: unknown[] } }).mock.calls.length > 0, "the refusal");
    expect(message.error).toHaveBeenCalledWith("متن دستور لازم است (حداکثر ۵۰٬۰۰۰ نویسه).");
    expect(message.success).not.toHaveBeenCalled();
    expect(dialogOpen()).toBe(true);
    expect(status(page.div)).toBe("پیش‌فرض");
    await page.unmount();
  }, 30_000);
});
