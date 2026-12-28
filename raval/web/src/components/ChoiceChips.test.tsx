// ChoiceChips: one choice among a few as a radio group — one tab stop, the arrows in the order the chips are seen
// (right-to-left in the app) choosing the chip they reach, Space and Enter choose, the chosen chip stays chosen.
// Run: npx vitest run src/components/ChoiceChips.test.tsx
import { act, useState } from "react";
import { createRoot, type Root } from "react-dom/client";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it } from "vitest";
import { ChoiceChips } from "./ChoiceChips";
import { setupDom } from "@/modules/process/testing";

setupDom();

const OPTIONS = [{ value: "", label: "همه" }, { value: "hr", label: "منابع انسانی" }, { value: "pmo", label: "مدیریت پروژه" }, { value: "edms", label: "اسناد" }];

let root: Root | null = null;
let host: HTMLDivElement | null = null;
const chosen: string[] = [];

afterEach(() => {
  act(() => root?.unmount());
  host?.remove();
  root = host = null;
  chosen.length = 0;
});

/** The page's choice; a page that keeps its choice (fixed) hears of each one and changes nothing. */
function Chips({ start, fixed }: { start: string; fixed?: boolean }) {
  const [value, setValue] = useState(start);
  return <ChoiceChips label="فضای کاری" options={OPTIONS} value={value} onChange={(v) => { chosen.push(v); if (!fixed) setValue(v); }} />;
}

function show(direction: "rtl" | "ltr" = "rtl", start = "", fixed = false) {
  host = document.createElement("div");
  document.body.append(host);
  root = createRoot(host);
  act(() => root!.render(<ConfigProvider direction={direction}><Chips start={start} fixed={fixed} /></ConfigProvider>));
  return host;
}

const chips = () => [...host!.querySelectorAll<HTMLElement>("[role=radio]")];
const chip = (label: string) => chips().find((c) => c.textContent === label)!;
const checked = () => chips().filter((c) => c.getAttribute("aria-checked") === "true").map((c) => c.textContent);
const stops = () => chips().filter((c) => c.tabIndex === 0).map((c) => c.textContent);
const press = (el: HTMLElement, key: string) => act(() => {
  el.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true }));
});
const focused = () => (document.activeElement as HTMLElement | null)?.textContent;

describe("choice chips", () => {
  it("are a radio group named for screen readers, with one chip checked", () => {
    show();
    const group = host!.querySelector("[role=radiogroup]")!;
    expect(group.getAttribute("aria-label")).toBe("فضای کاری");
    expect(chips().map((c) => c.textContent)).toEqual(["همه", "منابع انسانی", "مدیریت پروژه", "اسناد"]);
    expect(host!.querySelector("[role=checkbox]")).toBeNull();
    expect(checked()).toEqual(["همه"]);
    // one tab stop: the checked chip
    expect(stops()).toEqual(["همه"]);
  });

  it("move with the arrows in the order they are seen right to left, wrapping, and choose the chip they reach", () => {
    show();
    act(() => chip("همه").focus());
    // the first chip is at the right: ArrowLeft goes on to the next and chooses it, as a radio group's arrows do
    press(chip("همه"), "ArrowLeft");
    expect(focused()).toBe("منابع انسانی");
    expect(checked()).toEqual(["منابع انسانی"]);
    expect(stops()).toEqual(["منابع انسانی"]);
    press(chip("منابع انسانی"), "ArrowLeft");
    expect(focused()).toBe("مدیریت پروژه");
    expect(checked()).toEqual(["مدیریت پروژه"]);
    press(chip("مدیریت پروژه"), "ArrowRight");
    expect(focused()).toBe("منابع انسانی");
    press(chip("منابع انسانی"), "ArrowDown");
    expect(focused()).toBe("مدیریت پروژه");
    press(chip("مدیریت پروژه"), "ArrowUp");
    expect(focused()).toBe("منابع انسانی");
    // past the ends it wraps; Home and End go to them
    press(chip("منابع انسانی"), "End");
    expect(focused()).toBe("اسناد");
    expect(checked()).toEqual(["اسناد"]);
    press(chip("اسناد"), "ArrowLeft");
    expect(focused()).toBe("همه");
    press(chip("همه"), "ArrowRight");
    expect(focused()).toBe("اسناد");
    press(chip("اسناد"), "Home");
    expect(focused()).toBe("همه");
    expect(checked()).toEqual(["همه"]);
    expect(stops()).toEqual(["همه"]);
    expect(chosen).toEqual(["hr", "pmo", "hr", "pmo", "hr", "edms", "", "edms", ""]);
  });

  it("choose the chip that has the focus with Space and Enter, as a click does", () => {
    show();
    act(() => chip("اسناد").focus());
    press(chip("اسناد"), " ");
    expect(checked()).toEqual(["اسناد"]);
    act(() => chip("مدیریت پروژه").focus());
    press(chip("مدیریت پروژه"), "Enter");
    expect(checked()).toEqual(["مدیریت پروژه"]);
    expect(stops()).toEqual(["مدیریت پروژه"]);
    expect(chosen).toEqual(["edms", "pmo"]);
  });

  it("keep the chosen chip when it is chosen again, by Space or a click", () => {
    show();
    act(() => chip("همه").focus());
    press(chip("همه"), " ");
    expect(checked()).toEqual(["همه"]);
    act(() => chip("اسناد").click());
    act(() => chip("اسناد").click());
    expect(checked()).toEqual(["اسناد"]);
    press(chip("اسناد"), "Enter");
    expect(checked()).toEqual(["اسناد"]);
  });

  it("give the tab stop back to the checked chip when focus leaves the row", () => {
    const outside = document.createElement("button");
    // a page that keeps its choice: the arrows reach a chip the page does not check
    show("rtl", "hr", true);
    document.body.append(outside);
    expect(stops()).toEqual(["منابع انسانی"]);
    act(() => chip("منابع انسانی").focus());
    press(chip("منابع انسانی"), "ArrowLeft");
    expect(chosen).toEqual(["pmo"]);
    expect(checked()).toEqual(["منابع انسانی"]);
    expect(focused()).toBe("مدیریت پروژه");
    expect(stops()).toEqual(["مدیریت پروژه"]);
    act(() => outside.focus());
    expect(stops()).toEqual(["منابع انسانی"]);
    outside.remove();
  });

  it("follow the page's direction: left to right, ArrowRight goes on", () => {
    show("ltr");
    act(() => chip("همه").focus());
    press(chip("همه"), "ArrowRight");
    expect(focused()).toBe("منابع انسانی");
    press(chip("منابع انسانی"), "ArrowLeft");
    expect(focused()).toBe("همه");
  });
});
