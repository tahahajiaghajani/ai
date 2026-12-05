// The decision table editor, and what a case's history says about its decisions. Run: npx vitest run src/modules/process/decisions.test.tsx
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { TimelineEntry } from "./api";
import { AUTHORITY_MATRIX, DecisionEditor } from "./DecisionsPage";
import { CaseTimeline } from "./shared";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "./testing";

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const decision = { id: "d1", key: "loan-authority", name: "ماتریس اختیارات تسهیلات", version: 1, canEdit: true, definition: AUTHORITY_MATRIX };

async function openEditor(data: object = decision, routes: Parameters<typeof fakeApi>[0] = {}) {
  const calls = fakeApi({ "GET /decisions/d1": () => data, ...routes });
  const page = await renderRoutes([{ path: "/decisions/:id", element: <DecisionEditor /> }, { path: "/decisions", element: <p>list</p> }], "/decisions/d1");
  await waitFor(() => page.div.textContent!.includes("سطح تأیید"), "the editor");
  return { ...page, calls };
}

/** Types text one key at a time, as a person does. */
async function typeKeys(input: HTMLInputElement, text: string) {
  for (const ch of text) await act(async () => { typeInto(input, input.value + ch); });
}

describe("decision editor", () => {
  it("«مقادیر مجاز» keeps commas and spaces while typing", async () => {
    const page = await openEditor();
    const head = [...page.div.querySelectorAll("th a")].find((a) => a.textContent!.includes("سطح تأیید")) as HTMLElement;
    await click(head);
    await waitFor(() => document.body.textContent!.includes("مقادیر مجاز"), "the column dialog");
    const item = [...document.querySelectorAll(".ant-form-item")].find((i) => i.textContent!.includes("مقادیر مجاز"))!;
    const input = item.querySelector("input")!;
    expect(input.value).toBe("board, committee, region, branch");

    await act(async () => { input.focus(); });
    await typeKeys(input, ", special");
    expect(input.value).toBe("board, committee, region, branch, special");

    await act(async () => { typeInto(input, ""); });
    await typeKeys(input, "x، y, z");
    expect(input.value).toBe("x، y, z");

    // the table follows: the next rule's output column lists the values the person typed
    await act(async () => { input.blur(); });
    await click([...document.querySelectorAll<HTMLElement>(".ant-modal button")].find((b) => b.textContent === "بستن")!);
    await click(head);
    await waitFor(() => !!document.querySelector(".ant-modal input"), "the dialog again");
    const again = [...document.querySelectorAll(".ant-form-item")].find((i) => i.textContent!.includes("مقادیر مجاز"))!.querySelector("input")!;
    expect(again.value).toBe("x, y, z");
    await page.unmount();
  }, 30_000);

  it("asks before leaving with unsaved changes (and the browser asks before closing the tab)", async () => {
    const page = await openEditor();
    const unload = () => { const e = new Event("beforeunload", { cancelable: true }); window.dispatchEvent(e); return e.defaultPrevented; };
    expect(unload()).toBe(false);

    const cell = page.div.querySelector<HTMLInputElement>(".raval-rules tbody input")!;
    await act(async () => { typeInto(cell, "<= 600_000_000"); });
    await waitFor(() => page.div.textContent!.includes("ذخیره نشده"), "the unsaved tag");
    expect(unload()).toBe(true);

    await act(async () => { page.router.navigate("/decisions"); });
    await waitFor(() => document.body.textContent!.includes("تغییرهای ذخیره‌نشده"), "the confirmation");
    expect(page.router.state.location.pathname).toBe("/decisions/d1");
    await click([...document.querySelectorAll<HTMLElement>(".ant-modal-confirm button")].find((b) => b.textContent === "ماندن")!);
    await waitFor(() => page.router.state.navigation.state === "idle", "the blocked navigation to end");
    expect(page.router.state.location.pathname).toBe("/decisions/d1");

    await act(async () => { page.router.navigate("/decisions"); });
    await waitFor(() => [...document.querySelectorAll(".ant-modal-confirm button")].some((b) => b.textContent === "خروج بدون ذخیره"), "the confirmation again");
    await click([...document.querySelectorAll<HTMLElement>(".ant-modal-confirm button")].find((b) => b.textContent === "خروج بدون ذخیره")!);
    await waitFor(() => page.router.state.location.pathname === "/decisions", "leaving");
    await page.unmount();
  }, 30_000);
});

describe("decision governance", () => {
  const used = {
    ...decision, version: 2,
    usedBy: [
      { processId: "p1", processName: "درخواست تسهیلات", processVersion: 1, decisionVersion: 1, current: false },
      { processId: "p1", processName: "درخواست تسهیلات", processVersion: 2, decisionVersion: 2, current: true },
    ],
  };

  it("the editor lists the process versions that decide with the table and with which of its versions", async () => {
    const page = await openEditor(used);
    await waitFor(() => page.div.textContent!.includes("فرایندهایی که با این جدول تصمیم می‌گیرند"), "the processes");
    const items = [...page.div.querySelectorAll(".ant-list-item")].map((i) => i.textContent!);
    expect(items).toHaveLength(2);
    expect(items[0]).toContain("نسخهٔ ۱ فرایند با نسخهٔ ۱ جدول");
    expect(items[0]).toContain("نسخهٔ پیشین جدول");
    expect(items[0]).not.toContain("نسخهٔ جاری فرایند");
    expect(items[1]).toContain("نسخهٔ ۲ فرایند با نسخهٔ ۲ جدول");
    expect(items[1]).toContain("نسخهٔ جاری فرایند");
    expect(items[1]).not.toContain("نسخهٔ پیشین جدول");
    await page.unmount();

    // a table no process decides with shows no such list
    const unused = await openEditor();
    expect(unused.div.textContent).not.toContain("فرایندهایی که با این جدول تصمیم می‌گیرند");
    await unused.unmount();
  }, 30_000);

  it("saving keeps the edit as the table's draft, which no process takes until the table is published", async () => {
    // the toasts render through their own React root, which keeps working after the file ends: record them instead
    vi.spyOn(message, "success").mockImplementation((() => Promise.resolve(true)) as any);
    const page = await openEditor(used, { "PUT /decisions/d1": () => ({ version: 2, draft: true }) });
    // nothing to publish yet
    expect(button(page.div, "انتشار").disabled).toBe(true);
    await click(button(page.div, "ذخیره"));
    await waitFor(() => !!document.querySelector(".ant-modal"), "the note dialog");
    await click(button(document.querySelector(".ant-modal")!, "ذخیره"));
    await waitFor(() => vi.mocked(message.success).mock.calls.length > 0, "the message");
    expect(vi.mocked(message.success).mock.calls[0][0]).toBe("پیش‌نویس ذخیره شد؛ تا انتشار جدول، فرایندها با نسخهٔ ۲ آن تصمیم می‌گیرند.");
    expect(page.calls.find((c) => c.method === "PUT")!.body.key).toBe("loan-authority");
    await page.unmount();
  }, 30_000);

  it("a draft opens in the editor, is published with a note, or is dropped", async () => {
    vi.spyOn(message, "success").mockImplementation((() => Promise.resolve(true)) as any);
    const draft = { ...AUTHORITY_MATRIX, rules: AUTHORITY_MATRIX.rules.map((r, i) => (i === 1 ? { ...r, outputs: ['"board"'] } : r)) };
    const page = await openEditor({ ...used, draft, draftNote: "سقف منطقه برداشته شد" }, {
      "POST /decisions/d1/publish": () => ({ version: 3 }),
      "DELETE /decisions/d1/draft": () => ({ ok: true }),
    });
    // the editor shows the draft (not the published rules) and says it is not published
    expect(page.div.textContent).toContain("پیش‌نویس منتشرنشده");
    expect(page.div.textContent).toContain("نسخهٔ منتشرشده ۲");
    const outputs = [...page.div.querySelectorAll<HTMLInputElement>(".raval-dmn-output input")].map((i) => i.value);
    expect(outputs[1]).toBe('"board"');

    await click(button(page.div, "انتشار"));
    await waitFor(() => !!document.querySelector(".ant-modal"), "the note dialog");
    await click(button(document.querySelector(".ant-modal")!, "انتشار"));
    await waitFor(() => vi.mocked(message.success).mock.calls.length > 0, "the message");
    expect(vi.mocked(message.success).mock.calls[0][0]).toBe("نسخهٔ ۳ جدول منتشر شد؛ هر فرایند از انتشار بعدی خود با آن تصمیم می‌گیرد.");
    expect(page.calls.filter((c) => c.method === "POST" && c.path === "/decisions/d1/publish")).toHaveLength(1);

    // «دور انداختن پیش‌نویس» from the header's menu (it opens on hover), then the confirmation
    const more = [...page.div.querySelectorAll<HTMLElement>("button")].find((b) => b.querySelector(".anticon-more"))!;
    await act(async () => { more.dispatchEvent(new MouseEvent("mouseover", { bubbles: true })); });
    const item = () => [...document.querySelectorAll<HTMLElement>(".ant-dropdown-menu-item")].find((i) => i.textContent!.includes("دور انداختن پیش‌نویس"));
    await waitFor(() => !!item(), "the menu");
    await click(item()!);
    const confirm = () => [...document.querySelectorAll<HTMLElement>(".ant-modal-confirm button")].find((b) => b.textContent === "دور انداختن");
    await waitFor(() => !!confirm(), "the confirmation");
    await click(confirm()!);
    await waitFor(() => page.calls.some((c) => c.method === "DELETE" && c.path === "/decisions/d1/draft"), "the draft dropped");
    await page.unmount();
  }, 30_000);

  it("deleting a table older process versions decide with says it was kept for them; a refusal shows the server's reason", async () => {
    vi.spyOn(message, "success").mockImplementation((() => Promise.resolve(true)) as any);
    vi.spyOn(message, "error").mockImplementation((() => Promise.resolve(true)) as any);
    const page = await openEditor(used, { "DELETE /decisions/d1": () => ({ ok: true, keptFor: 2 }) });
    const answering = globalThis.fetch;

    /** «حذف جدول» from the header's menu (it opens on hover), then «حذف» in the confirmation. */
    async function remove() {
      const more = [...page.div.querySelectorAll<HTMLElement>("button")].find((b) => b.querySelector(".anticon-more"))!;
      await act(async () => { more.dispatchEvent(new MouseEvent("mouseover", { bubbles: true })); });
      const item = () => [...document.querySelectorAll<HTMLElement>(".ant-dropdown-menu-item")].find((i) => i.textContent!.includes("حذف جدول"));
      await waitFor(() => !!item(), "the menu");
      await click(item()!);
      const confirm = () => [...document.querySelectorAll<HTMLElement>(".ant-modal-confirm button")].find((b) => b.textContent === "حذف");
      await waitFor(() => !!confirm(), "the confirmation");
      await click(confirm()!);
    }

    // the server refuses while the current version of a process decides with it: its reason is shown, the page stays
    const reason = "نسخهٔ جاری فرایند «درخواست تسهیلات» با این جدول تصمیم می‌گیرد؛ نخست نسخه‌ای بی این جدول منتشر کنید.";
    vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => init?.method === "DELETE"
      ? { ok: false, status: 409, text: async () => JSON.stringify({ status: 409, code: "in_use", title: reason }) }
      : answering(input, init)));
    await remove();
    await waitFor(() => vi.mocked(message.error).mock.calls.length > 0, "the refusal");
    expect(vi.mocked(message.error).mock.calls[0][0]).toBe(reason);
    expect(page.router.state.location.pathname).toBe("/decisions/d1");

    vi.stubGlobal("fetch", answering);
    await remove();
    await waitFor(() => page.router.state.location.pathname === "/decisions", "leaving the deleted table");
    expect(vi.mocked(message.success).mock.calls[0][0]).toBe("جدول حذف شد؛ برای ۲ نسخهٔ پیشین فرایندها که با آن تصمیم می‌گیرند نگه داشته شد.");
    await page.unmount();
  }, 30_000);

  it("the case history says which table version decided and which rules matched", async () => {
    const at = "2026-12-01T08:00:00Z";
    const record = (matchedRules: number[]) => ({ key: "loan-authority", id: "d1", name: "ماتریس اختیارات تسهیلات", version: 2, hitPolicy: "FIRST", matchedRules });
    const items: TimelineEntry[] = [
      { type: "activity", key: "1", at, endedAt: at, nodeType: "businessRuleTask", nodeName: "تعیین سطح اختیار", decision: record([3]) },
      { type: "activity", key: "2", at, endedAt: at, nodeType: "serviceTask", nodeName: "امتیاز مشتری", decision: record([1, 4]) },
      { type: "activity", key: "3", at, endedAt: at, nodeType: "businessRuleTask", nodeName: "کارمزد", decision: record([]) },
      { type: "activity", key: "4", at, endedAt: at, nodeType: "userTask", nodeName: "بررسی کارشناس", outcome: "done" },
    ];
    const page = await renderRoutes([{ path: "/", element: <CaseTimeline items={items} /> }], "/");
    const steps = [...page.div.querySelectorAll(".ant-timeline-item")].map((i) => i.textContent!);
    expect(steps[0]).toContain("جدول تصمیم «ماتریس اختیارات تسهیلات» نسخهٔ ۲ — قاعدهٔ منطبق: ۳");
    expect(steps[1]).toContain("قاعده‌های منطبق: ۱، ۴");
    expect(steps[2]).toContain("هیچ قاعده‌ای منطبق نشد");
    expect(steps[3]).not.toContain("جدول تصمیم");
    await page.unmount();
  });
});
