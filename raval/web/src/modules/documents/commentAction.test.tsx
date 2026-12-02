// The submit / approve / reject dialog: a missing reason or a refused request keeps it open and throws nothing (AntD's
// static confirm turns a rejected onOk into an unhandled rejection, a page error); the reviewed version is sent.
import { ConfigProvider, message } from "antd";
import { createElement } from "react";
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { commentAction } from "./commentAction";

const tick = (ms = 30) => new Promise((r) => setTimeout(r, ms));

async function until<T>(get: () => T | null | undefined, ms = 8000): Promise<T> {
  for (let waited = 0; waited < ms; waited += 20) {
    const v = get();
    if (v) return v;
    await tick(20);
  }
  throw new Error("timed out");
}

const okButton = () => document.querySelector<HTMLButtonElement>(".ant-modal-confirm .ant-btn-primary");
const dialogOpen = () => !!document.querySelector(".ant-modal-confirm") && getComputedStyle(document.querySelector(".ant-modal-wrap")!).display !== "none";

function type(text: string) {
  const area = document.querySelector<HTMLTextAreaElement>(".ant-modal-confirm textarea")!;
  Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(area, text);
  area.dispatchEvent(new Event("input", { bubbles: true }));
}

function reply(status: number, body: unknown) {
  return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
}

describe("commentAction", () => {
  const rejections: unknown[] = [];
  const onRejection = (reason: unknown) => rejections.push(reason);
  beforeAll(() => {
    process.on("unhandledRejection", onRejection);
    // the toasts are not what this checks, and their own React root keeps working after the file ends; the dialog closes
    // without its animation and the buttons without the click wave (both finish on timers jsdom would outlive)
    for (const kind of ["warning", "error"] as const) vi.spyOn(message, kind).mockImplementation((() => Promise.resolve(true)) as any);
    ConfigProvider.config({ holderRender: (children) => createElement(ConfigProvider, { wave: { disabled: true }, theme: { token: { motion: false } } }, children) });
    window.matchMedia ??= ((q: string) => ({ matches: false, media: q, onchange: null, addListener() {}, removeListener() {},
      addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false })) as any;
    globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as any;
  });
  afterAll(() => {
    process.off("unhandledRejection", onRejection);
  });
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("keeps the dialog open without an exception when the reason is missing or the server refuses", async () => {
    const fetch = vi.fn(() => reply(403, { status: 403, code: "forbidden", title: "تأییدکننده نمی‌تواند نویسندهٔ همین نسخه باشد (اصل چهار چشم)." }));
    vi.stubGlobal("fetch", fetch);
    const done = vi.fn();
    commentAction("رد سند", "/documents/d1/reject", done, { required: true, versionId: "v1" });

    (await until(okButton)).click();
    await tick();
    expect(fetch).not.toHaveBeenCalled();
    expect(dialogOpen()).toBe(true);

    type("سقف با مصوبه نمی‌خواند");
    okButton()!.click();
    await until(() => fetch.mock.calls.length > 0);
    await tick(60);
    const [url, init] = fetch.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toBe("/api/documents/d1/reject");
    expect(JSON.parse(String(init.body))).toEqual({ comment: "سقف با مصوبه نمی‌خواند", versionId: "v1" });
    expect(done).not.toHaveBeenCalled();
    expect(dialogOpen()).toBe(true);
    expect(rejections).toEqual([]);
  });

  it("closes and refreshes on success and when another version became current", async () => {
    const fetch = vi.fn(() => reply(200, { ok: true }));
    vi.stubGlobal("fetch", fetch);
    const done = vi.fn();
    commentAction("تأیید و انتشار سند", "/documents/d1/approve", done, { versionId: "v2" });
    (await until(okButton)).click();
    await until(() => done.mock.calls.length > 0);

    const conflict = vi.fn(() => reply(409, { status: 409, code: "version_changed", title: "نسخهٔ تازه‌ای ثبت شده است." }));
    vi.stubGlobal("fetch", conflict);
    const refreshed = vi.fn();
    // the second dialog renders in its own root, later than a fixed pause on a slow machine: wait for its own button
    // (the first dialog's may still be in the document while it closes)
    const before = new Set(document.querySelectorAll(".ant-modal-confirm .ant-btn-primary"));
    commentAction("تأیید و انتشار سند", "/documents/d1/approve", refreshed, { versionId: "v2" });
    (await until(() => [...document.querySelectorAll<HTMLButtonElement>(".ant-modal-confirm .ant-btn-primary")].find((b) => !before.has(b)))).click();
    await until(() => refreshed.mock.calls.length > 0);
    expect(rejections).toEqual([]);
  });
});
