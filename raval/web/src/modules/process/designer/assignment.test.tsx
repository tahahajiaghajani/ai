// The designer's assignment editor: every routing rule the engine knows, in Persian. Run: npx vitest run src/modules/process/designer
import { afterEach, describe, expect, it, vi } from "vitest";
import { fakeApi, renderRoutes } from "../testing";
import { AssignmentEditor, RULES, normalizeAssignment } from "./editors";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const roles = [{ id: "r1", name: "رئیس شعبه" }];
const skills = [{ id: "s1", name: "تحلیل اعتبار", category: "اعتبارات" }];
const show = (value: Record<string, any>, onChange = vi.fn()) => {
  fakeApi({ "GET /directory/search": () => [] });
  return renderRoutes([{
    path: "/",
    element: <AssignmentEditor value={value} onChange={onChange} roles={roles} unitKinds={["branch", "department"]} userTasks={[]} skills={skills} />,
  }], "/");
};

describe("assignment editor", () => {
  it("offers every rule the engine knows (server: Linter.AssignmentRules), in Persian", () => {
    const engine = ["user", "candidates", "initiator", "roleInUnit", "initiatorManager", "previousAssigneeManager", "managerChain",
      "unitManager", "expression", "variable", "lane", "roundRobin", "leastLoaded", "skill", "sameAs"];
    expect(RULES.map((r) => r.value).sort()).toEqual([...engine].sort());
    for (const r of RULES) expect(r.label).toMatch(/[؀-ۿ]/);
  });

  it("reads older models: a role in the initiator's unit and a unit manager of a fixed unit", () => {
    expect(normalizeAssignment({ rule: "initiatorRole", roleId: "r1", unitKind: "branch" })).toEqual({ rule: "roleInUnit", roleId: "r1", unitKind: "branch", unitFrom: "initiator" });
    expect(normalizeAssignment({ rule: "unitManager", unitId: "u1" })).toEqual({ rule: "unitManager", unitId: "u1", unitFrom: "fixed" });
    expect(normalizeAssignment({ rule: "unitManager" })).toEqual({ rule: "unitManager", unitFrom: "initiator" });
    expect(normalizeAssignment(undefined)).toEqual({});
  });

  it("a role in the unit a form field names: the variable, the nearest unit of a kind, sub-units and how several holders share it", async () => {
    const page = await show({ rule: "roleInUnit", roleId: "r1", unitFrom: "variable", unitVariable: "branch.code", unitKind: "branch", includeSubUnits: true });
    const text = page.div.textContent!;
    expect(text).toContain("رئیس شعبه");
    expect(text).toContain("واحدی که در فرم یا یک متغیر آمده");
    expect(page.div.querySelector<HTMLInputElement>("input[value='branch.code']")).not.toBeNull();
    expect(text).toContain("شعبه");
    expect(text).toContain("چند دارنده: صف مشترک آن‌ها");
    expect(page.div.querySelector<HTMLInputElement>("input[type=checkbox]")!.checked).toBe(true);
    await page.unmount();
  });

  it("the skill rule lists the skills with their minimum level and how the qualified people are picked", async () => {
    const page = await show({ rule: "skill", skills: [{ skillId: "s1", minLevel: 3 }] });
    const text = page.div.textContent!;
    expect(text).toContain("تحلیل اعتبار (اعتبارات)");
    expect(text).toContain("کاربلد یا بالاتر");
    expect(text).toContain("کم‌بارترینِ در دسترس واجد شرایط");
    expect(text).toContain("افزودن مهارت");
    await page.unmount();
  });

  it("an older unit manager rule shows its fixed unit", async () => {
    const page = await show({ rule: "unitManager", unitId: "u1", unitName: "شعبهٔ ونک" });
    expect(page.div.textContent).toContain("یک واحد مشخص");
    expect(page.div.textContent).toContain("شعبهٔ ونک");
    await page.unmount();
  });
});
