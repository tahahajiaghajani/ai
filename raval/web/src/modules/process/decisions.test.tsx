// The decision table editor. Run: npx vitest run src/modules/process/decisions.test.tsx
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { AUTHORITY_MATRIX, DecisionEditor } from "./DecisionsPage";
import { click, fakeApi, renderRoutes, typeInto, waitFor } from "./testing";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const decision = { id: "d1", key: "loan-authority", name: "ماتریس اختیارات تسهیلات", version: 1, canEdit: true, definition: AUTHORITY_MATRIX };

async function openEditor() {
  fakeApi({ "GET /decisions/d1": () => decision });
  const page = await renderRoutes([{ path: "/decisions/:id", element: <DecisionEditor /> }, { path: "/decisions", element: <p>list</p> }], "/decisions/d1");
  await waitFor(() => page.div.textContent!.includes("سطح تأیید"), "the editor");
  return page;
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
