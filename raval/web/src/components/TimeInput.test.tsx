// A form's time field in 24 hours whatever the browser's language (an <input type="time"> showed «04:00 PM» in an English
// browser): AntD's TimePicker left to right, picked from its columns or typed (Persian digits too), the value the "HH:mm"
// text validateForm and the server check; the read-only view shows the same.
// Run: npx vitest run src/components/TimeInput.test.tsx
import { act, useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { FormRenderer, validateForm } from "@/components/forms/FormRenderer";
import type { FormSchema } from "@/components/forms/schema";
import { renderRoutes, waitFor } from "@/modules/process/testing";
import { timeValue } from "./TimeInput";

afterEach(() => {
  document.body.innerHTML = "";
  vi.unstubAllGlobals();
});

const schema: FormSchema = { components: [{ type: "time", key: "at", label: "ساعت شروع" }] };

function Form({ initial, readOnly, seen }: { initial: Record<string, unknown>; readOnly?: boolean; seen?: (v: Record<string, unknown>) => void }) {
  const [value, setValue] = useState(initial);
  return <FormRenderer schema={schema} value={value} readOnly={readOnly} onChange={(v) => { setValue(v); seen?.(v); }} />;
}

const render = (initial: Record<string, unknown>, readOnly?: boolean, seen?: (v: Record<string, unknown>) => void) =>
  renderRoutes([{ path: "*", element: <Form initial={initial} readOnly={readOnly} seen={seen} /> }], "/");

const input = (root: ParentNode) => root.querySelector<HTMLInputElement>(".ant-picker input")!;

const press = (el: Element, key: string) =>
  act(async () => { el.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true })); });

/** A cell of the open panel's hour (0) or minute (1) column. */
const cell = (column: number, text: string) =>
  [...document.querySelectorAll(".ant-picker-dropdown .ant-picker-time-panel-column")[column].querySelectorAll<HTMLElement>(".ant-picker-time-panel-cell-inner")]
    .find((c) => c.textContent === text)!;

describe("a form's time field", () => {
  it("shows the stored time in 24 hours, left to right", async () => {
    const page = await render({ at: "16:00" });
    await waitFor(() => !!input(page.div), "the picker");
    expect(input(page.div).value).toBe("16:00");
    expect(input(page.div).type).not.toBe("time");
    // inside the right-to-left form the field itself runs left to right (not only without AntD's -rtl look: the page's
    // direction is inherited otherwise)
    expect(page.div.querySelector(".ant-picker")!.className).not.toContain("ant-picker-rtl");
    expect(page.div.querySelector<HTMLElement>(".ant-picker")!.style.direction).toBe("ltr");
    await page.unmount();
  });

  it("is picked from the hour and minute columns as HH:mm", async () => {
    const seen = vi.fn();
    const page = await render({}, false, seen);
    await waitFor(() => !!input(page.div), "the picker");
    await act(async () => {
      input(page.div).focus();
      input(page.div).dispatchEvent(new MouseEvent("mousedown", { bubbles: true }));
      input(page.div).click();
    });
    await waitFor(() => document.querySelectorAll(".ant-picker-dropdown .ant-picker-time-panel-column").length === 2, "the panel");
    // left to right too, 24 hours, no AM/PM column
    expect(document.querySelector<HTMLElement>(".ant-picker-dropdown")!.style.direction).toBe("ltr");
    const hours = [...document.querySelectorAll(".ant-picker-dropdown .ant-picker-time-panel-column")[0].querySelectorAll(".ant-picker-time-panel-cell-inner")];
    expect(hours.map((h) => h.textContent)).toEqual(Array.from({ length: 24 }, (_, i) => String(i).padStart(2, "0")));
    await act(async () => { cell(0, "17").click(); });
    await act(async () => { cell(1, "45").click(); });
    expect(input(page.div).value).toBe("17:45");
    // taken as the picker closes (the person goes on to another field)
    await act(async () => { input(page.div).blur(); });
    await waitFor(() => seen.mock.calls.some(([v]) => v.at === "17:45"), "the picked time");
    expect(input(page.div).value).toBe("17:45");
    await page.unmount();
  });

  it("is typed into its mask, Persian digits too, and cleared to nothing", async () => {
    const seen = vi.fn();
    const page = await render({ at: "08:00" }, false, seen);
    await waitFor(() => !!input(page.div), "the picker");
    const box = input(page.div);
    await act(async () => { box.focus(); });
    for (const key of ["۰", "۹", "3", "۰"]) await press(box, key);
    await press(box, "Enter");
    await waitFor(() => seen.mock.calls.some(([v]) => v.at === "09:30"), "the typed time");
    expect(seen.mock.calls.every(([v]) => v.at === null || /^\d\d:\d\d$/.test(v.at))).toBe(true);

    await act(async () => { box.blur(); });
    const clear = page.div.querySelector<HTMLElement>(".ant-picker-clear")!;
    await act(async () => {
      clear.dispatchEvent(new MouseEvent("mousedown", { bubbles: true }));
      clear.click();
    });
    await waitFor(() => seen.mock.calls.at(-1)?.[0].at === null, "the cleared field");
    await page.unmount();
  });

  it("reads the same in the read-only view", async () => {
    const page = await render({ at: "21:05" }, true);
    await waitFor(() => !!input(page.div), "the picker");
    expect(input(page.div).value).toBe("21:05");
    expect(input(page.div).disabled).toBe(true);
    await page.unmount();
  });

  it("keeps the text forms store and the checks they make", () => {
    expect(timeValue("07:05")!.format("HH:mm")).toBe("07:05");
    expect(timeValue("۰۷:۰۵")!.format("HH:mm")).toBe("07:05");
    expect(timeValue("23:59:30")!.format("HH:mm:ss")).toBe("23:59:30");
    for (const bad of ["", "24:00", "7:05", "ساعت", null, 705]) expect(timeValue(bad)).toBeNull();
    expect(validateForm(schema, { at: "16:00" })).toEqual({});
    expect(validateForm(schema, { at: "4:00 PM" }).at).toBeTruthy();
  });
});
