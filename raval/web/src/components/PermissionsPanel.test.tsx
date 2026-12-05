// The permissions panel: a business role can be granted in one unit («رئیس شعبه» of the Fars region and its branches)
// — the form offers a unit and «and sub-units» for a role and sends them, and the list shows the scope of each grant.
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { PermissionsPanel, principalOf } from "./PermissionsPanel";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";

const role = { type: "role" as const, id: "r1", name: "رئیس شعبه" };
const fars = { type: "org_unit" as const, id: "u1", name: "منطقهٔ فارس" };

/** Opens an AntD select (mousedown, as a pointer does) and clicks the visible option whose text holds the label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-dropdown:not(.ant-select-dropdown-hidden) .ant-select-item-option")]
    .find((o) => o.textContent?.includes(label));
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

const drawer = () => [...document.querySelectorAll<HTMLElement>(".ant-drawer")].find((d) => d.querySelector(".ant-drawer-title")?.textContent === "افزودن دسترسی");
const field = (root: ParentNode, label: string) =>
  [...root.querySelectorAll<HTMLElement>(".ant-form-item")].find((f) => f.querySelector("label")?.textContent?.includes(label));

describe("what the add form sends", () => {
  it("scopes only a role to a unit, and keeps «and sub-units» only where it means something", () => {
    expect(principalOf({ principal: role, scope: fars, includeDescendants: true }))
      .toEqual({ principalType: "role", principalId: "r1", scopeUnitId: "u1", includeDescendants: true });
    expect(principalOf({ principal: role, includeDescendants: true }))
      .toEqual({ principalType: "role", principalId: "r1", scopeUnitId: null, includeDescendants: false });
    expect(principalOf({ principal: fars, scope: fars, includeDescendants: true }))
      .toEqual({ principalType: "org_unit", principalId: "u1", scopeUnitId: null, includeDescendants: true });
    expect(principalOf({ principal: { type: "user", id: "p1", name: "علی" }, scope: fars, includeDescendants: true }))
      .toEqual({ principalType: "user", principalId: "p1", scopeUnitId: null, includeDescendants: false });
    expect(principalOf({})).toEqual({ principalType: "everyone", principalId: null, scopeUnitId: null, includeDescendants: false });
  });
});

describe("permissions panel", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("grants a business role in a unit and its sub-units, and lists the grant with its scope", async () => {
    const calls = fakeApi({
      "GET /securables/s1/permissions": () => ({
        securable: { id: "s1", type: "workspace", inherits: false, title: "فضای آزمون" },
        canManage: true,
        mine: ["view_items", "manage_permissions"],
        assignments: [{
          id: "a1", principal: role, levelId: "l1", levelCode: "read", levelName: "خواندن", effect: "allow",
          scopeUnitId: "u1", scopeUnitName: "منطقهٔ فارس", includeDescendants: true, grantedAt: "2026-11-01T10:00:00Z", grantedByName: "مدیر",
        }],
      }),
      "GET /permission-levels": () => [{ id: "l1", code: "read", name: "خواندن", scope: "object", isBuiltin: true, permissions: [] }],
      "GET /permission-levels/catalog": () => [],
      "GET /directory/search": (_, q) => (q.get("types") === "org_unit" ? [fars] : [role, { type: "user", id: "p1", name: "علی" }]),
      "POST /securables/s1/permissions": () => ({ id: "a2" }),
    });
    const page = await renderRoutes([{ path: "/", element: <PermissionsPanel securableId="s1" open onClose={() => {}} /> }], "/");
    await waitFor(() => !!document.querySelector('tr[data-row-key="a1"]'), "the grants");
    const row = document.querySelector('tr[data-row-key="a1"]')!.textContent!;
    expect(row).toContain("در منطقهٔ فارس");
    expect(row).toContain("با زیرمجموعه");

    await click(button(document.body, "افزودن دسترسی"));
    await waitFor(() => !!drawer()?.querySelector("form"), "the add form");
    expect(field(drawer()!, "فقط دارندگان سمت در واحد")).toBeUndefined();
    await pick(field(drawer()!, "گیرنده")!.querySelector(".ant-select")!, "رئیس شعبه");
    await waitFor(() => !!field(drawer()!, "فقط دارندگان سمت در واحد"), "the unit of the role");
    // «and sub-units» is offered once a unit is chosen
    expect(drawer()!.textContent).not.toContain("زیرمجموعه‌های واحد هم شامل شوند");
    await pick(field(drawer()!, "فقط دارندگان سمت در واحد")!.querySelector(".ant-select")!, "منطقهٔ فارس");
    await waitFor(() => !!drawer()!.textContent?.includes("زیرمجموعه‌های واحد هم شامل شوند"), "the sub-units box");
    await click(drawer()!.querySelector<HTMLInputElement>(".ant-checkbox-input")!);
    await pick(field(drawer()!, "سطح دسترسی")!.querySelector(".ant-select")!, "خواندن");
    await click(button(drawer()!, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the grant");
    expect(calls.find((c) => c.method === "POST")!.body).toMatchObject({
      principalType: "role", principalId: "r1", scopeUnitId: "u1", includeDescendants: true, permissionLevelId: "l1", effect: "allow",
    });
    await page.unmount();
  });
});
