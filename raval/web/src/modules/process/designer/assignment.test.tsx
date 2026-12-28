// The designer's assignment editor: every routing rule the engine knows, in Persian. Run: npx vitest run src/modules/process/designer
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, renderRoutes, waitFor } from "../testing";
import { AssignmentEditor, MANAGER_RULES, RULES, normalizeAssignment, personVariablesOf, type PersonVariable } from "./editors";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const roles = [{ id: "r1", name: "رئیس شعبه" }];
const skills = [{ id: "s1", name: "تحلیل اعتبار", category: "اعتبارات" }];
// without motion: jsdom never ends AntD's animations
const show = (value: Record<string, any>, onChange = vi.fn(), personVariables?: PersonVariable[]) => {
  fakeApi({ "GET /directory/search": () => [] });
  return renderRoutes([{
    path: "/",
    element: (
      <ConfigProvider theme={{ token: { motion: false } }}>
        <AssignmentEditor value={value} onChange={onChange} roles={roles} unitKinds={["branch", "department"]} userTasks={[]} skills={skills}
          personVariables={personVariables} />
      </ConfigProvider>
    ),
  }], "/");
};

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.querySelector(".ant-select-selector, .ant-select-content")?.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

const labelled = (root: ParentNode, label: string) => root.querySelector(`[aria-label="${label}"]`)?.closest(".ant-select") ?? null;

const SKIP = "اگر مدیر، خودِ همین شخص بود، به مدیر بالاتر برسد";
const SUBJECT = "شخصی که این مرحله دربارهٔ اوست";

/** The person fields of a clearance's forms: the employee (on two forms) and a successor; a unit field is no person. */
const people = personVariablesOf([
  { fields: [{ key: "employee", label: "کارمند", type: "user" }, { key: "unit", label: "واحد محل خدمت", type: "orgUnit" }] },
  undefined,
  { fields: [{ key: "employee", label: "کارمند (فرم مرحله)", type: "user" }, { key: "successor", label: "جانشین", type: "user" }] },
]);

describe("assignment editor", () => {
  it("offers every rule the engine knows (server: Linter.AssignmentRules), in Persian", () => {
    const engine = ["user", "candidates", "initiator", "roleInUnit", "initiatorManager", "personManager", "previousAssigneeManager", "managerChain",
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

  it("the case's person variables are the person fields of its forms, each once", () => {
    expect(people).toEqual([{ value: "employee", label: "کارمند (employee)" }, { value: "successor", label: "جانشین (successor)" }]);
    expect(personVariablesOf([undefined])).toEqual([]);
  });

  it("every manager rule may pass over the person the step is about (server: Linter.ManagerRules); other rules may not", async () => {
    expect([...MANAGER_RULES].sort()).toEqual(["initiatorManager", "managerChain", "personManager", "previousAssigneeManager", "unitManager"]);
    for (const rule of MANAGER_RULES) {
      const onChange = vi.fn();
      const page = await show({ rule }, onChange, people);
      expect(page.div.textContent).toContain(SKIP);
      // off at first, and no picker of whom the step is about until it is on
      const box = page.div.querySelector<HTMLInputElement>("input[type=checkbox]")!;
      expect(box.checked).toBe(false);
      expect(labelled(page.div, SUBJECT)).toBeNull();
      await click(box);
      expect(onChange.mock.calls.at(-1)![0]).toMatchObject({ rule, skipSubject: true });
      await page.unmount();
    }
    for (const rule of ["candidates", "initiator", "roleInUnit", "sameAs", "variable"]) {
      const page = await show({ rule }, vi.fn(), people);
      expect(page.div.textContent).not.toContain(SKIP);
      await page.unmount();
    }
  });

  it("the head of the unit a form names, but not the employee the clearance is about: the option, the person and switching it off", async () => {
    const onChange = vi.fn();
    const rule = { rule: "unitManager", unitFrom: "variable", unitVariable: "unit", skipSubject: true };
    const page = await show(rule, onChange, people);
    expect(page.div.querySelector<HTMLInputElement>("input[type=checkbox]")!.checked).toBe(true);
    // the picker offers the person fields of the process's forms; empty means the initiator
    expect(page.div.textContent).toContain("آغازگر پرونده");
    await pick(labelled(page.div, SUBJECT)!, "کارمند (employee)");
    expect(onChange.mock.calls.at(-1)![0]).toEqual({ ...rule, subjectVariable: "employee" });
    await page.unmount();

    // a variable the forms do not have (set by a script) stays shown; switching the option off forgets it as well
    const off = vi.fn();
    const named = await show({ ...rule, subjectVariable: "leaver" }, off, people);
    expect(labelled(named.div, SUBJECT)!.textContent).toContain("leaver");
    await click(named.div.querySelector<HTMLInputElement>("input[type=checkbox]")!);
    const last = off.mock.calls.at(-1)![0];
    expect(last.skipSubject).toBeUndefined();
    expect(last.subjectVariable).toBeUndefined();
    expect(JSON.parse(JSON.stringify(last))).toEqual({ rule: "unitManager", unitFrom: "variable", unitVariable: "unit" });
    await named.unmount();
  }, 30_000);

  it("the manager of a person a form names: the person is one of the case's person variables", async () => {
    const onChange = vi.fn();
    const page = await show({ rule: "personManager" }, onChange, people);
    expect(page.div.textContent).toContain(SKIP);
    await pick(labelled(page.div, "شخصی که مدیرش کار را می‌گیرد")!, "جانشین (successor)");
    expect(onChange.mock.calls.at(-1)![0]).toEqual({ rule: "personManager", variable: "successor" });
    await page.unmount();
  }, 30_000);
});
