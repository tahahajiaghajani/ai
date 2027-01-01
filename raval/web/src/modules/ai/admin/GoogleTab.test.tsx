// The web edition's «هوش مصنوعی ← Google AI Studio»: a key is tried before it is kept, and what the page says of it.
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { setEdition } from "@/app/edition";
import { button, click, fakeApi, problem, renderRoutes, typeInto, waitFor, type ApiCall } from "@/modules/process/testing";
import type { GoogleConnection, GoogleTest } from "../types";
import { AiAdminPage } from "./AiAdminPage";

const connection = (provider: Partial<NonNullable<GoogleConnection["provider"]>> | null): GoogleConnection => ({
  provider: provider && { id: "p1", name: "Google AI Studio", enabled: true, apiKey: "••••••••", models: ["gemini-helium", "gemini-3.8-flash"], large: null, embed: "gemini-embedding-2", updatedAt: "2026-12-01T08:00:00Z", ...provider },
  aiEnabled: !!provider, allowed: !!provider, masked: true, maxModels: 8, resetAt: "2026-12-02T08:00:00Z",
  known: [
    { id: "gemini-helium", use: "chat", free: true, note: "سریع و قوی" },
    { id: "gemini-4-hydrogen", use: "chat", free: true, note: "کارهای روزمره" },
    { id: "gemini-3.8-flash", use: "chat", free: true, note: "نسل پیش" },
    { id: "gemini-4-carbon", use: "chat", free: false, note: "قوی‌ترین" },
    { id: "gemini-embedding-2", use: "embed", free: true, note: "تازه" },
  ],
  defaults: { models: ["gemini-helium", "gemini-4-hydrogen"], embed: "gemini-embedding-2" },
  targets: provider ? [
    { role: "chat", model: "gemini-helium", state: "resting", until: "2026-12-02T08:00:00Z", lastError: "سهمیهٔ امروز این مدل تمام شده است." },
    { role: "chat", model: "gemini-3.8-flash", state: "ready", until: null, lastError: null },
  ] : [],
} as GoogleConnection);

const passed: GoogleTest = { ok: true, taken: true, checks: [{ name: "models", model: null, ok: true, ms: 120, detail: "۱۴ مدل" }, { name: "chat", model: "gemini-helium", ok: true, ms: 800, detail: "سلام" }], available: ["gemini-helium", "gemini-9-new"] } as any;
const keyRefused: GoogleTest = { ok: false, taken: false, checks: [{ name: "models", model: null, ok: false, ms: 90, detail: "کلید پذیرفته نشد." }], available: [] } as any;

/** Google lists the models for the key, and every one of them refuses it. */
const knownOnly: GoogleTest = { ok: false, taken: false, checks: [{ name: "models", model: null, ok: true, ms: 90, detail: null }, { name: "chat", model: "gemini-helium", ok: false, ms: 70, detail: "پروژهٔ این کلید را تأیید کنید." }], available: ["gemini-helium"] } as any;
const oneRests: GoogleTest = { ok: false, taken: true, checks: [{ name: "models", model: null, ok: true, ms: 90, detail: null }, { name: "chat", model: "gemini-helium", ok: false, ms: 70, detail: "سهمیهٔ امروز تمام شده است." }], available: ["gemini-helium"] } as any;

let calls: ApiCall[];
async function open(stored: GoogleConnection, test: () => unknown, put: (body: any) => unknown = () => stored) {
  setEdition("web");
  history.replaceState(null, "", "/admin/ai");
  calls = fakeApi({ "GET /ai/admin/google": () => stored, "POST /ai/admin/google/test": test, "PUT /ai/admin/google": put });
  const page = await renderRoutes([{ path: "/admin/ai", element: <AiAdminPage /> }], "/admin/ai");
  await waitFor(() => !!page.div.querySelector("input[type=password]"), "the connection's form");
  return page;
}
const key = (div: ParentNode) => div.querySelector<HTMLInputElement>("input[type=password]")!;
const type = (div: ParentNode, value: string) => act(async () => typeInto(key(div), value));
const sent = (method: string) => calls.filter((c) => c.method === method && c.path.startsWith("/ai/admin/google"));
const order = (div: ParentNode) => [...div.querySelectorAll("button[aria-label$=': برداشتن']")].map((b) => b.getAttribute("aria-label")!.split(":")[0]);

describe("the connection to Google AI Studio", () => {
  afterEach(async () => {
    setEdition("server");
    vi.unstubAllGlobals();
    await act(async () => { message.destroy(); });
    document.body.innerHTML = "";
  });

  it("is the page's first tab in the web edition, without the models of a server of one's own", async () => {
    const page = await open(connection(null), () => passed);
    const tabs = [...page.div.querySelectorAll(".ant-tabs-tab-btn")].map((t) => t.textContent?.trim());
    expect(tabs).toEqual(["Google AI Studio", "وضعیت", "سرویس‌های مدل", "صف زنده", "مصرف", "تنظیمات"]);
    expect(page.div.querySelector<HTMLAnchorElement>("a[href='https://aistudio.google.com/apikey']")).toBeTruthy();
    expect(page.div.querySelector("a[href='/admin/setup-guide#google']")).toBeTruthy();
    expect(order(page.div)).toEqual(["gemini-helium", "gemini-4-hydrogen"]);
  });

  it("is kept when Google takes the key, with the models in the order chosen", async () => {
    const page = await open(connection(null), () => passed);
    // a key is asked for first
    await click(button(page.div, "آزمایش و ذخیره"));
    await waitFor(() => page.div.textContent!.includes("کلید API را بگذارید."), "the missing key's message");
    expect(sent("POST")).toHaveLength(0);

    await type(page.div, "AQ.Ab8-test");
    await click(page.div.querySelector<HTMLElement>("button[aria-label='gemini-4-hydrogen: زودتر']")!);
    expect(order(page.div)).toEqual(["gemini-4-hydrogen", "gemini-helium"]);
    await click(button(page.div, "آزمایش و ذخیره"));
    await waitFor(() => page.div.textContent!.includes("همه‌چیز کار می‌کند و ذخیره شد."), "the result");
    const body = { apiKey: "AQ.Ab8-test", models: ["gemini-4-hydrogen", "gemini-helium"], embed: "gemini-embedding-2", enabled: true };
    expect([sent("POST")[0].body, sent("PUT")[0].body]).toEqual([body, body]);
    // the test's rows are read from the page
    expect(page.div.textContent).toContain("کلید و فهرست مدل‌ها");
  });

  it("is not kept when Google refuses the key, unless the person insists", async () => {
    const page = await open(connection({}), () => keyRefused);
    await type(page.div, "AQ.wrong");
    await click(button(page.div, "آزمایش و ذخیره"));
    await waitFor(() => page.div.textContent!.includes("اتصال برقرار نشد و چیزی ذخیره نشد."), "the refusal");
    expect(page.div.textContent).toContain("کلید پذیرفته نشد.");
    expect(sent("PUT")).toHaveLength(0);
    await click(button(page.div, "با این حال ذخیره شود"));
    await waitFor(() => sent("PUT").length === 1, "the save");
    expect(sent("PUT")[0].body.apiKey).toBe("AQ.wrong");
  });

  it("does not put a key no model answers in the place of one that works", async () => {
    const page = await open(connection({}), () => knownOnly);
    await type(page.div, "AQ.unverified");
    await click(button(page.div, "آزمایش و ذخیره"));
    await waitFor(() => page.div.textContent!.includes("هیچ مدل گفتگویی با آن پاسخ نداد. چیزی ذخیره نشد."), "the result");
    expect(page.div.textContent).toContain("پروژهٔ این کلید را تأیید کنید.");
    expect(sent("PUT")).toHaveLength(0);
    await click(button(page.div, "با این حال ذخیره شود"));
    await waitFor(() => sent("PUT").length === 1, "the save");
  });

  it("is kept when its models only rest for now", async () => {
    const page = await open(connection({}), () => oneRests);
    await type(page.div, "AQ.used-up-today");
    await click(button(page.div, "آزمایش و ذخیره"));
    await waitFor(() => page.div.textContent!.includes("کلید پذیرفته شد، ولی همهٔ مدل‌ها پاسخ ندادند. ذخیره شد."), "the result");
    expect(sent("PUT")[0].body.apiKey).toBe("AQ.used-up-today");
  });

  it("keeps the stored key when none is typed, and only tests when asked to", async () => {
    const page = await open(connection({}), () => passed);
    expect(key(page.div).value).toBe("");
    await click(button(page.div, "فقط آزمایش"));
    await waitFor(() => page.div.textContent!.includes("همه‌چیز کار می‌کند."), "the result");
    expect(sent("POST")[0].body).toEqual({ models: ["gemini-helium", "gemini-3.8-flash"], embed: "gemini-embedding-2", enabled: true });
    expect(sent("PUT")).toHaveLength(0);
  });

  it("tells which model rests until its quota begins anew", async () => {
    const page = await open(connection({}), () => passed);
    const row = [...page.div.querySelectorAll("tbody tr")].find((r) => r.textContent!.includes("gemini-helium"))!;
    expect(row.textContent).toContain("در استراحت");
    expect(row.textContent).toContain("سهمیهٔ امروز این مدل تمام شده است.");
    expect(page.div.textContent).toContain("۱۴۰۵/۰۹/۱۱");
  });

  it("is switched off and keeps its key", async () => {
    const page = await open(connection({}), () => passed);
    await click(button(page.div, "خاموش کردن"));
    await waitFor(() => !!document.querySelector(".ant-popconfirm .ant-btn-primary"), "the question");
    await click(document.querySelector<HTMLElement>(".ant-popconfirm .ant-btn-primary")!);
    await waitFor(() => sent("PUT").length === 1, "the save");
    expect(sent("PUT")[0].body).toMatchObject({ enabled: false, models: ["gemini-helium", "gemini-3.8-flash"] });
    expect(sent("PUT")[0].body.apiKey).toBeUndefined();
  });

  it("shows an error of a field at the field", async () => {
    const refusal = problem(422, "validation", "برخی مقدارها درست نیست.");
    (refusal.data as any).errors = { models: ["نام این مدل درست نیست."] };
    const page = await open(connection({}), () => refusal);
    await click(button(page.div, "آزمایش و ذخیره"));
    await waitFor(() => !!page.div.querySelector(".ant-form-item-explain-error"), "the field's error");
    expect(page.div.querySelector(".ant-form-item-explain-error")!.textContent).toBe("نام این مدل درست نیست.");
    expect(sent("PUT")).toHaveLength(0);
  });
});
