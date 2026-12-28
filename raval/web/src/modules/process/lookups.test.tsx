// A lookup on a process's forms (the demo's «پروژه» of a risk, an invoice's «پیمانکار»): the start page and the task page
// give the form renderer the form's id and version, so the lookup offers the records of the list it points to and the
// choice fills what it fills. Run: npx vitest run src/modules/process/lookups.test.tsx
import { act, type ReactNode } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ConfigProvider } from "antd";
import type { FormSchema } from "@/components/forms/schema";
import type { TaskDetail } from "./api";
import { StartPage } from "./StartPage";
import { TaskPage } from "./TaskPage";
import { click, fakeApi, renderRoutes, waitFor, type ApiCall } from "./testing";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1", displayName: "لیلا محمدی" }, org: { name: "بانک نمونه" } }, can: () => true }) }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const still = (el: ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;

const schema: FormSchema = {
  components: [
    {
      type: "lookup", key: "project", label: "پروژه", required: true,
      optionsSource: { formKey: "projects", valueField: "code", labelField: "name" }, fill: { projectManager: "projectManager" },
    },
    { type: "user", key: "projectManager", label: "مدیر پروژه" },
  ],
} as FormSchema;

const projects = [
  { value: "PRJ-101", label: "پیاده‌سازی بانکداری باز", recordId: "r101" },
  { value: "PRJ-102", label: "نوسازی سامانهٔ کارت", recordId: "r102" },
];

const routes = [
  { path: "/processes/:id/start", element: still(<StartPage />) },
  { path: "/tasks/:id", element: still(<TaskPage />) },
  { path: "/kartable", element: <p>کارتابل</p> },
];

const optionCalls = (calls: ApiCall[]) => calls.filter((c) => c.method === "GET" && c.path === "/forms/f-risk/options/project");

/** Opens the lookup (mousedown, as a pointer does) and clicks the option that reads so. */
async function pick(select: Element, text: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.textContent!.includes(text));
  await waitFor(() => !!option(), `the option «${text}»`);
  await click(option()!);
}

describe("lookups on a process's forms", () => {
  it("the start form's lookup offers the list's records (the form's id and version go along) and its choice fills the manager", async () => {
    const calls = fakeApi({
      "GET /processes/p-risk/start": () => ({
        id: "p-risk", key: "risk", name: "ثبت و پایش ریسک", version: 2, canStart: true,
        form: { formId: "f-risk", formKey: "risk", version: 3, schema, fieldStates: null, available: true },
      }),
      "GET /forms/f-risk/options/project": () => projects,
      "GET /forms/f-risk/pick/project": (_, q) => ({
        value: q.get("value"), label: projects.find((p) => p.value === q.get("value"))!.label, recordId: "r101",
        fill: { projectManager: { type: "user", id: "u7", name: "امیر حسینی" } },
      }),
    });
    const page = await renderRoutes(routes, "/processes/p-risk/start");
    await waitFor(() => page.div.textContent!.includes("شروع «ثبت و پایش ریسک»"), "the start page");
    await waitFor(() => optionCalls(calls).length > 0, "the lookup's options");
    expect(optionCalls(calls)[0].query.get("version")).toBe("3");

    await pick(page.div.querySelector(".ant-select")!, "پیاده‌سازی بانکداری باز");
    await waitFor(() => calls.some((c) => c.path === "/forms/f-risk/pick/project"), "the chosen record's answer");
    const pickCall = calls.find((c) => c.path === "/forms/f-risk/pick/project")!;
    expect(pickCall.query.get("value")).toBe("PRJ-101");
    expect(pickCall.query.get("version")).toBe("3");
    await waitFor(() => page.div.textContent!.includes("امیر حسینی"), "the manager the project fills");
    expect(page.div.textContent).toContain("پیاده‌سازی بانکداری باز");
    await page.unmount();
  }, 30_000);

  it("a step's lookup offers the list's records as well", async () => {
    const detail: TaskDetail = {
      task: {
        id: "t1", name: "ارزیابی ریسک", kind: "user", status: "open", priority: 0, slaStatus: "on_track", createdAt: "2026-12-01T08:00:00Z",
        nodeId: "assess", escalationLevel: 0, approval: false, outcomes: [], names: { assignee: "لیلا محمدی", initiator: "محمد قاسمی" }, candidates: [],
      },
      instance: {
        id: "i1", number: "RK-1405-0009", status: "active", startedAt: "2026-12-01T07:00:00Z", slaStatus: "on_track", initiatorId: "u2",
        process: { id: "p-risk", key: "risk", name: "ثبت و پایش ریسک" },
      },
      form: { formId: "f-risk", formKey: "risk", version: 3, mode: "edit", schema, fieldStates: null, data: {}, readOnly: false, available: true },
      actions: {
        complete: true, claim: false, unclaim: false, forward: false, cc: false, delegate: false, returnPrevious: false, returnInitiator: false, returnStep: false,
        requestInfo: false, cancelInfo: false, saveDraft: false, comment: true, attach: false, reassign: false, paraf: false, sign: false, recall: false,
      },
      canAct: true, seal: null, signWith: null, returnSteps: [], infoRequests: [], history: [], attachments: [],
    } as unknown as TaskDetail;
    const calls = fakeApi({
      "GET /tasks/t1": () => detail,
      "GET /forms/f-risk/options/project": () => projects,
    });
    const page = await renderRoutes(routes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("ارزیابی ریسک"), "the task");
    await waitFor(() => optionCalls(calls).length > 0, "the lookup's options");
    expect(optionCalls(calls)[0].query.get("version")).toBe("3");
    await page.unmount();
  }, 30_000);
});
