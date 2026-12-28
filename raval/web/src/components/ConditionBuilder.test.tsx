// ConditionBuilder: «بین» takes a [from, to] pair and «یکی از» / «هیچ‌کدام از» a list — numbers on a number field (an amount
// in a gateway, a report or records filter, a row filter, an automation rule) — the shapes the evaluators here and on the
// server read: one number under «بین» or «یکی از» never matched, and under «هیچ‌کدام از» always did. A list typed in its box
// keeps the separator being typed, and switching the operator reshapes the value. Numbers are read as people type them —
// Persian or Arabic digits, «٬» or "," between thousands, «٫» before decimals — in a number box as in a list (the number box
// dropped Persian digits), and a yes/no field offers yes and no.
import { act, useState } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, it } from "vitest";
import { ConditionBuilder, typedList, typedNumber, valueFor, type FieldDef } from "./ConditionBuilder";
import { evaluate, type Condition } from "@/lib/conditions";

describe("values of the operators", () => {
  it("gives each operator its shape, keeping what fits", () => {
    expect(valueFor("between", 500)).toEqual([500, null]);
    expect(valueFor("between", [1, 2])).toEqual([1, 2]);
    expect(valueFor("between", "")).toEqual([null, null]);
    expect(valueFor("in", 500)).toEqual([500]);
    expect(valueFor("in", "")).toEqual([]);
    expect(valueFor("nin", [500, null])).toEqual([500]);
    expect(valueFor("eq", [500, 900])).toBe(500);
    expect(valueFor("eq", [])).toBe("");
    expect(valueFor("gt", 7)).toBe(7);
    expect(valueFor("empty", 5)).toBeUndefined();
  });

  it("reads lists as people type them", () => {
    expect(typedList("۵۰۰، 600,7٬000", true)).toEqual([500, 600, 7000]);
    expect(typedList("12٫5، abc", true)).toEqual([12.5]);
    expect(typedList("الف، ب ,", false)).toEqual(["الف", "ب"]);
    // a "," between a digit and three more is a thousands separator, as the server reads 1,500 in a record
    expect(typedList("1,500، 2,000", true)).toEqual([1500, 2000]);
    expect(typedList("1,500,000، ۲,۰۰۰,۰۰۰", true)).toEqual([1500000, 2000000]);
    expect(typedList("500, 600,70,8000", true)).toEqual([500, 600, 70, 8000]);
  });

  it("reads a number as the server reads text of one", () => {
    expect(typedNumber("۱٬۵۰۰٫۲۵")).toBe(1500.25);
    expect(typedNumber("١,٥٠٠")).toBe(1500);
    expect(typedNumber(" -۷ ")).toBe(-7);
    expect(typedNumber("")).toBeNull();
    expect(typedNumber("1e3")).toBeNull();
    expect(typedNumber("0x10")).toBeNull();
    expect(typedNumber("Infinity")).toBeNull();
  });
});

describe("ConditionBuilder", () => {
  const cleanups: Array<() => void> = [];
  afterEach(() => { cleanups.splice(0).forEach((c) => c()); });

  const amount: FieldDef[] = [{ key: "amount", label: "مبلغ", type: "number" }];
  const city: FieldDef[] = [{ key: "city", label: "شهر" }];

  async function mount(leaf: Condition, fields: FieldDef[]) {
    (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
    const div = document.createElement("div");
    document.body.appendChild(div);
    const root = createRoot(div);
    const seen: Array<Condition | null> = [];
    function Host() {
      const [v, setV] = useState<Condition | null>({ all: [leaf] });
      return <ConditionBuilder value={v} fields={fields} onChange={(x) => { seen.push(x); setV(x); }} />;
    }
    await act(async () => root.render(<Host />));
    cleanups.push(() => { act(() => root.unmount()); div.remove(); });
    return { div, last: () => seen.at(-1) as Condition };
  }

  const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
  /** Types the text at once (a number box commits whole numbers). */
  async function fill(input: HTMLInputElement, text: string) {
    await act(async () => {
      input.focus();
      setter.call(input, text);
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await act(async () => { input.blur(); input.dispatchEvent(new Event("blur", { bubbles: true })); });
  }
  /** Types the text a key at a time after what the box shows, as a person does (a box that drops a separator just typed
   * — the builder did, re-showing its list — joins the next value to the one before). */
  async function typeKeys(input: HTMLInputElement, text: string) {
    for (const ch of text)
      await act(async () => { setter.call(input, input.value + ch); input.dispatchEvent(new Event("input", { bubbles: true })); });
  }
  /** Types the text into a number box a key at a time, each key pressed and released, then leaves the box. */
  async function pressKeys(input: HTMLInputElement, text: string) {
    await act(async () => { input.focus(); });
    for (const ch of text)
      await act(async () => {
        input.dispatchEvent(new KeyboardEvent("keydown", { key: ch, bubbles: true }));
        setter.call(input, input.value + ch);
        input.dispatchEvent(new Event("input", { bubbles: true }));
        input.dispatchEvent(new KeyboardEvent("keyup", { key: ch, bubbles: true }));
      });
    await act(async () => { input.blur(); input.dispatchEvent(new Event("blur", { bubbles: true })); });
  }
  const leafOf = (c: Condition) => (c as any).all[0];

  it("«بین» on a number field takes two numbers", async () => {
    const { div, last } = await mount({ field: "amount", op: "between", value: [null, null] }, amount);
    const boxes = [...div.querySelectorAll<HTMLInputElement>("input.ant-input-number-input")];
    expect(boxes).toHaveLength(2);
    await fill(boxes[0], "500");
    expect(evaluate(last(), () => 700)).toBe(false); // half a range matches nothing yet
    await fill(boxes[1], "900");
    expect(leafOf(last())).toEqual({ field: "amount", op: "between", value: [500, 900] });
    expect(evaluate(last(), () => 700)).toBe(true);
    expect(evaluate(last(), () => 1000)).toBe(false);
  });

  it("a number box takes Persian and Arabic digits, «٬» and «٫» (a Persian keyboard types them)", async () => {
    const { div, last } = await mount({ field: "amount", op: "gt", value: "" }, amount);
    const box = div.querySelector<HTMLInputElement>("input.ant-input-number-input")!;
    await pressKeys(box, "۵۰۰");
    expect(leafOf(last()).value).toBe(500);
    await fill(box, "١٬٢٠٠٫٥");
    expect(leafOf(last()).value).toBe(1200.5);
    expect(evaluate(last(), () => "۱٬۳۰۰")).toBe(true);
    await fill(box, "abc"); // no number: the value stays
    expect(leafOf(last()).value).toBe(1200.5);
    await fill(box, "");
    await pressKeys(box, "۲٫۷۵");
    expect(leafOf(last()).value).toBe(2.75);
  });

  it("«بین» on a number field takes numbers typed with Persian digits", async () => {
    const { div, last } = await mount({ field: "amount", op: "between", value: [null, null] }, amount);
    const boxes = [...div.querySelectorAll<HTMLInputElement>("input.ant-input-number-input")];
    await pressKeys(boxes[0], "۵۰۰");
    await pressKeys(boxes[1], "۹۰۰");
    expect(leafOf(last()).value).toEqual([500, 900]);
    expect(evaluate(last(), () => 700)).toBe(true);
  });

  it("«یکی از» on a number field reads amounts written with thousands separators", async () => {
    const { div, last } = await mount({ field: "amount", op: "in", value: [] }, amount);
    await typeKeys(div.querySelector<HTMLInputElement>("input.ant-input")!, "1,500، 2,000");
    expect(leafOf(last()).value).toEqual([1500, 2000]);
    expect(evaluate(last(), () => "1,500")).toBe(true);
    expect(evaluate(last(), () => 500)).toBe(false);
  });

  it("a yes/no field offers yes and no, which compare as true and false", async () => {
    const urgent: FieldDef[] = [{ key: "urgent", label: "فوری", type: "bool" }];
    const one = await mount({ field: "urgent", op: "eq", value: "true" }, urgent);
    expect(one.div.querySelectorAll("input.ant-input")).toHaveLength(0); // no free text: «بله» typed matched nothing
    expect(one.div.textContent).toContain("بله");
    const list = await mount({ field: "urgent", op: "in", value: ["false"] }, urgent);
    expect(list.div.querySelectorAll("input.ant-input")).toHaveLength(0);
    expect(list.div.textContent).toContain("خیر");
    expect(evaluate({ field: "urgent", op: "eq", value: "true" }, () => true)).toBe(true);
    expect(evaluate({ field: "urgent", op: "in", value: ["false"] }, () => false)).toBe(true);
    expect(evaluate({ field: "urgent", op: "eq", value: "بله" }, () => true)).toBe(false);
  });

  it("«یکی از» on a number field takes a list of numbers, separators typed key by key", async () => {
    const { div, last } = await mount({ field: "amount", op: "in", value: [] }, amount);
    expect(div.querySelectorAll("input.ant-input-number-input")).toHaveLength(0);
    const box = div.querySelector<HTMLInputElement>("input.ant-input")!;
    await typeKeys(box, "۵۰۰، ۶۰۰");
    expect(box.value).toBe("۵۰۰، ۶۰۰");
    expect(leafOf(last()).value).toEqual([500, 600]);
    expect(evaluate(last(), () => 600)).toBe(true);
    expect(evaluate(last(), () => 700)).toBe(false);
  });

  it("«هیچ‌کدام از» on a number field leaves out the numbers listed", async () => {
    const { div, last } = await mount({ field: "amount", op: "nin", value: [] }, amount);
    await typeKeys(div.querySelector<HTMLInputElement>("input.ant-input")!, "500");
    expect(leafOf(last()).value).toEqual([500]);
    expect(evaluate(last(), () => 500)).toBe(false);
    expect(evaluate(last(), () => 7)).toBe(true);
  });

  it("a list on a text field keeps the separator being typed", async () => {
    const { div, last } = await mount({ field: "city", op: "in", value: [] }, city);
    const box = div.querySelector<HTMLInputElement>("input.ant-input")!;
    await typeKeys(box, "تهران،شیراز");
    expect(box.value).toBe("تهران،شیراز");
    expect(leafOf(last()).value).toEqual(["تهران", "شیراز"]);
    expect(evaluate(last(), () => "شيراز")).toBe(true); // Arabic yeh: normalised
  });

  it("«در شبکهٔ» takes a list of networks, marks one that names none, and matches the addresses in them", async () => {
    // switching to «در شبکهٔ» makes the value a list (valueFor), which the box shows and edits
    expect(valueFor("inCidr", "10.20.0.0/16")).toEqual(["10.20.0.0/16"]);
    const ip: FieldDef[] = [{ key: "ip", label: "نشانی" }];
    const { div, last } = await mount({ field: "ip", op: "inCidr", value: [] }, ip);
    const box = div.querySelector<HTMLInputElement>("input.ant-input")!;
    expect(box.className).not.toContain("status-error");
    await typeKeys(box, "10.20.0.0/16، ۱۰.۳۰.۱.۷، branch");
    expect(leafOf(last()).value).toEqual(["10.20.0.0/16", "۱۰.۳۰.۱.۷", "branch"]);
    expect(box.className).toContain("status-error");
    expect(evaluate(last(), () => "10.20.4.1")).toBe(true);
    expect(evaluate(last(), () => "10.30.1.7")).toBe(true);
    expect(evaluate(last(), () => "10.31.1.7")).toBe(false);
    await fill(box, "10.20.0.0/16");
    expect(box.className).not.toContain("status-error");
  });

  it("«بین» on a text field (a date written in Jalali) takes two values", async () => {
    const { div, last } = await mount({ field: "city", op: "between", value: [null, null] }, city);
    const boxes = [...div.querySelectorAll<HTMLInputElement>("input.ant-input")];
    expect(boxes).toHaveLength(2);
    await typeKeys(boxes[0], "1404/07/01");
    await typeKeys(boxes[1], "1404/07/30");
    expect(leafOf(last()).value).toEqual(["1404/07/01", "1404/07/30"]);
    expect(evaluate(last(), () => "2025-10-22")).toBe(true); // 1404/07/30
    expect(evaluate(last(), () => "2025-10-23")).toBe(false);
  });
});
