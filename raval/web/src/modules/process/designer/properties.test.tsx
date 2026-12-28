// The designer's properties panel, given a small stand-in for the bpmn-js modeler. Run: npx vitest run src/modules/process/designer
import { afterEach, describe, expect, it, vi } from "vitest";
import { fakeApi, renderRoutes, waitFor } from "../testing";
import { PropertiesPanel } from "./PropertiesPanel";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

function modelerWith(elements: any[]) {
  const services: Record<string, any> = {
    canvas: { getRootElement: () => ({ id: "Process_1", type: "bpmn:Process", businessObject: { $type: "bpmn:Process", id: "Process_1" } }) },
    modeling: { updateProperties: vi.fn() },
    elementRegistry: { filter: (f: (e: any) => boolean) => elements.filter(f), get: (id: string) => elements.find((e) => e.id === id) },
  };
  return { get: (name: string) => services[name], on: () => {}, off: () => {} };
}

describe("properties panel", () => {
  it("a selected external label shows the element it labels (a flow with its condition)", async () => {
    fakeApi({ "GET /processes/reference": () => ({ roles: [], decisions: [], processes: [], unitKinds: [] }), "GET /forms": () => [] });
    const gateway = { $type: "bpmn:ExclusiveGateway", id: "Gateway_Amount", name: "مبلغ؟" };
    const flowBo = { $type: "bpmn:SequenceFlow", id: "Flow_Big", name: "بیش از ۵ میلیارد", sourceRef: gateway, conditionExpression: { body: "amount > 5000000000" } };
    const flow = { id: "Flow_Big", type: "bpmn:SequenceFlow", businessObject: flowBo };
    const label = { id: "Flow_Big_label", type: "label", businessObject: flowBo, labelTarget: flow };
    const modeler = modelerWith([flow, label]);

    const page = await renderRoutes([{ path: "/", element: <PropertiesPanel modeler={modeler} element={label} onOpenMatrix={() => {}} /> }], "/");
    await waitFor(() => !!page.div.querySelector("h5"), "the panel");
    expect(page.div.querySelector("h5")!.textContent).toBe("جریان — بیش از ۵ میلیارد");
    expect(page.div.textContent).toContain("Flow_Big");
    expect(page.div.textContent).not.toContain("Flow_Big_label");
    expect(page.div.textContent).toContain("شرط");
    expect(page.div.querySelector("textarea")!.value).toBe("amount > 5000000000");
    await page.unmount();
  }, 30_000);

  it("a business rule task offers the decision tables of the model's workspace", async () => {
    const calls = fakeApi({
      "GET /processes/reference": (_body, query) => ({
        roles: [], processes: [], unitKinds: [],
        decisions: query.get("workspaceId") === "w-credit" ? [{ id: "d1", key: "loan-authority", name: "ماتریس اختیارات تسهیلات" }] : [],
      }),
      "GET /forms": () => [],
    });
    const cfg = { decisionKey: "loan-authority" };
    const bo = { $type: "bpmn:BusinessRuleTask", id: "Activity_Level", name: "تعیین سطح اختیار", extensionElements: { values: [{ $type: "raval:Config", value: JSON.stringify(cfg) }] } };
    const task = { id: "Activity_Level", type: "bpmn:BusinessRuleTask", businessObject: bo };
    const page = await renderRoutes([{ path: "/", element: <PropertiesPanel modeler={modelerWith([task])} element={task} workspaceId="w-credit" onOpenMatrix={() => {}} /> }], "/");
    await waitFor(() => page.div.textContent!.includes("ماتریس اختیارات تسهیلات"), "the chosen table by its name");
    const asked = calls.filter((c) => c.path === "/processes/reference");
    expect(asked.length).toBeGreaterThan(0);
    expect(asked.every((c) => c.query.get("workspaceId") === "w-credit")).toBe(true);
    await page.unmount();
  }, 30_000);

  it("a step's field states read in Persian, with the fields' labels", async () => {
    fakeApi({
      "GET /processes/reference": () => ({ roles: [], decisions: [], processes: [], unitKinds: [] }),
      "GET /forms": () => [],
      "GET /processes/forms/loan/fields": () => ({
        available: true, fields: [
          { key: "amount", label: "مبلغ", type: "currency", sensitive: false, options: [] },
          { key: "reviewNote", label: "یادداشت بررسی", type: "textarea", sensitive: false, options: [] },
        ],
      }),
    });
    const cfg = { form: { key: "loan" }, fieldStates: { amount: "readonly", reviewNote: "required", customerName: "hidden" } };
    const bo = { $type: "bpmn:UserTask", id: "Activity_Review", name: "بررسی کارشناس", extensionElements: { values: [{ $type: "raval:Config", value: JSON.stringify(cfg) }] } };
    const task = { id: "Activity_Review", type: "bpmn:UserTask", businessObject: bo };
    const page = await renderRoutes([{ path: "/", element: <PropertiesPanel modeler={modelerWith([task])} element={task} onOpenMatrix={() => {}} /> }], "/");
    await waitFor(() => page.div.textContent!.includes("یادداشت بررسی"), "the form's field labels");
    const tags = [...page.div.querySelectorAll(".ant-tag")].map((t) => t.textContent);
    expect(tags).toEqual(expect.arrayContaining(["مبلغ: فقط خواندنی", "یادداشت بررسی: الزامی", "customerName: پنهان"]));
    expect(page.div.textContent).not.toContain("readonly");
    await page.unmount();
  }, 30_000);

  it("a manager rule's person the step is about is picked among the person fields of the process's forms", async () => {
    fakeApi({
      "GET /processes/reference": () => ({ roles: [], decisions: [], processes: [], unitKinds: [] }),
      "GET /forms": () => [],
      "GET /directory/search": () => [],
      "GET /processes/forms/clearance/fields": () => ({
        available: true, fields: [
          { key: "employee", label: "کارمند", type: "user", sensitive: false, options: [] },
          { key: "unit", label: "واحد محل خدمت", type: "orgUnit", sensitive: false, options: [] },
        ],
      }),
      "GET /processes/forms/handover-note/fields": () => ({
        available: true, fields: [{ key: "successor", label: "جانشین", type: "user", sensitive: false, options: [] }],
      }),
    });
    const config = (cfg: object) => ({ values: [{ $type: "raval:Config", value: JSON.stringify(cfg) }] });
    const start = { id: "Start", type: "bpmn:StartEvent", businessObject: { $type: "bpmn:StartEvent", id: "Start", extensionElements: config({ form: { key: "clearance" } }) } };
    const assignment = { rule: "unitManager", unitFrom: "variable", unitVariable: "unit", skipSubject: true, subjectVariable: "employee" };
    const bo = { $type: "bpmn:UserTask", id: "Activity_Handover", name: "تحویل کار و اموال", extensionElements: config({ assignment, form: { key: "handover-note" } }) };
    const task = { id: "Activity_Handover", type: "bpmn:UserTask", businessObject: bo };
    const page = await renderRoutes([{ path: "/", element: <PropertiesPanel modeler={modelerWith([start, task])} element={task} onOpenMatrix={() => {}} /> }], "/");
    await waitFor(() => page.div.textContent!.includes("کارمند (employee)"), "the start form's person field as the person the step is about");
    expect(page.div.textContent).toContain("اگر مدیر، خودِ همین شخص بود، به مدیر بالاتر برسد");
    const box = [...page.div.querySelectorAll<HTMLInputElement>("input[type=checkbox]")].find((b) => b.closest("label")?.textContent?.includes("مدیر بالاتر"));
    expect(box?.checked).toBe(true);
    await page.unmount();
  }, 30_000);
});
