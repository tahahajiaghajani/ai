// The principal picker shows a person in its list as people are shown everywhere: their avatar (PersonAvatar) beside the
// name; groups, units and roles keep their tag alone, and a chosen person stays a tag and a name.
// Run: npx vitest run src/components/PrincipalPicker.test.tsx
import { act } from "react";
import { describe, expect, it } from "vitest";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { PrincipalPicker, type Principal } from "./PrincipalPicker";

const found: Principal[] = [
  { type: "user", id: "u-ceo", name: "دکتر کامران رستگار", detail: "مدیرعامل" },
  { type: "group", id: "g-hr", name: "کارکنان منابع انسانی" },
];

describe("the principal picker", () => {
  it("puts a person's avatar beside the name in the list", async () => {
    fakeApi({ "GET /directory/search": () => found });
    const page = await renderRoutes([{ path: "*", element: <PrincipalPicker value={found[0]} /> }], "/");
    const select = page.div.querySelector<HTMLElement>(".ant-select")!;
    await act(async () => {
      select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true }));
    });
    const option = (text: string) => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.textContent?.includes(text));
    await waitFor(() => !!option("کارکنان منابع انسانی"), "the list");
    expect(option("کامران رستگار")!.querySelector(".raval-person-avatar")?.textContent).toBe("کر");
    expect(option("کارکنان منابع انسانی")!.querySelector(".raval-person-avatar")).toBeNull();
    // the chosen person in the box: the tag and the name
    expect(page.div.querySelector(".ant-select-content .raval-person-avatar, .ant-select-selection-item .raval-person-avatar")).toBeNull();
    expect(select.textContent).toContain("دکتر کامران رستگار");
    await page.unmount();
  });
});
