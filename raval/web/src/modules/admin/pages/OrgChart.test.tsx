// «استان» of an org unit: the editor offers Iran's 31 provinces (lib/provinces), saves the code among the unit's attributes
// and keeps its other attributes; the unit's panel names it. The reports group a form's records by it, on the map of Iran.
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import OrgChartPage from "./OrgChart";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

vi.mock("@/app/auth", () => ({ useAuth: () => ({ can: () => true, canAny: () => true }) }));

const unit = (id: string, parentId: string | null, name: string, kind: string, attributes: Record<string, unknown>) => ({
  id, parentId, name, code: null, kind, managerId: null, managerName: null, sort: 0, description: null, attributes, externalId: null,
  depth: parentId ? 2 : 1, users: 0, roleHolders: 0, grants: 0,
});

/** Opens an AntD select (mousedown, as a pointer does), types the label (its list is virtual: only the first options are in
 * the page) and clicks the visible option whose text is the label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  await act(async () => { typeInto(select.querySelector("input")!, label); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-dropdown:not(.ant-select-dropdown-hidden) .ant-select-item-option")]
    .find((o) => o.textContent === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

const field = (label: string) =>
  [...document.querySelectorAll<HTMLElement>(".ant-drawer .ant-form-item")].find((f) => f.querySelector("label")?.textContent === label);

describe("a unit's province", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("is chosen from Iran's provinces and saved with the unit's other attributes", async () => {
    const units = [unit("root", null, "بانک", "organization", {}), unit("u1", "root", "شعبه ونک", "branch", { branch_code: "900", province: "تهران" })];
    const calls = fakeApi({
      "GET /admin/org/units": () => units,
      "PUT /admin/org/units/u1": () => ({}),
    });
    const page = await renderRoutes([{ path: "/admin/org", element: <OrgChartPage /> }], "/admin/org");
    const node = () => [...page.div.querySelectorAll<HTMLElement>(".ant-tree-node-content-wrapper")].find((n) => n.textContent?.includes("شعبه ونک"));
    await waitFor(() => !!node(), "the unit in the tree");
    await click(node()!);
    // a name typed before the option set (a directory's, an import's) reads as the province it names
    const panel = () => [...page.div.querySelectorAll<HTMLElement>(".ant-descriptions-item")].find((d) => d.textContent?.startsWith("استان"));
    await waitFor(() => !!panel(), "the unit's province");
    expect(panel()!.textContent).toBe("استانتهران");

    await click(button(page.div, "ویرایش"));
    await waitFor(() => !!field("استان"), "the editor");
    expect(field("استان")!.querySelector(".ant-select")!.textContent).toBe("تهران");
    await pick(field("استان")!.querySelector(".ant-select")!, "اصفهان");
    await click(button(document.body, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.path).toBe("/admin/org/units/u1");
    expect(put.body).toMatchObject({ name: "شعبه ونک", kind: "branch", attributes: { branch_code: "900", province: "IR-10" } });
    await page.unmount();
  });

  it("is left out of the attributes when cleared, and a new unit gets one", async () => {
    const units = [unit("root", null, "بانک", "organization", {}), unit("u1", "root", "شعبه ونک", "branch", { branch_code: "900", province: "IR-23" })];
    const calls = fakeApi({
      "GET /admin/org/units": () => units,
      "PUT /admin/org/units/u1": () => ({}),
      "POST /admin/org/units": () => ({ id: "u2" }),
    });
    const page = await renderRoutes([{ path: "/admin/org", element: <OrgChartPage /> }], "/admin/org");
    const node = () => [...page.div.querySelectorAll<HTMLElement>(".ant-tree-node-content-wrapper")].find((n) => n.textContent?.includes("شعبه ونک"));
    await waitFor(() => !!node(), "the unit in the tree");
    await click(node()!);
    await click(button(page.div, "ویرایش"));
    await waitFor(() => !!field("استان")?.querySelector(".ant-select-clear"), "the editor");
    await act(async () => { field("استان")!.querySelector<HTMLElement>(".ant-select-clear")!.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
    await act(async () => { field("استان")!.querySelector<HTMLElement>(".ant-select-clear")?.click(); });
    await click(button(document.body, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    expect(calls.find((c) => c.method === "PUT")!.body.attributes).toEqual({ branch_code: "900" });

    // a sub-unit of it in Fars
    await click(button(page.div, "زیرواحد"));
    await waitFor(() => !!field("نام واحد"), "the new unit's editor");
    const name = field("نام واحد")!.querySelector("input")!;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(name, "شعبه شیراز");
      name.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await pick(field("استان")!.querySelector(".ant-select")!, "فارس");
    await click(button(document.body, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the new unit");
    expect(calls.find((c) => c.method === "POST")!.body).toMatchObject({ parentId: "u1", name: "شعبه شیراز", attributes: { province: "IR-07" } });
    await page.unmount();
  });
});
