// The workflow on screen: the record page's transition buttons (one PATCH with the status and the fields a transition
// requires, the server's Persian refusal shown once) and the designer's «گردش کار» tab (adding a workflow, the diagram,
// editing a transition). Run: npx vitest run src/modules/forms/workflow
import { act, useState } from "react";
import { createRoot } from "react-dom/client";
import { App } from "antd";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { FieldComponent, FormSchema } from "@/components/forms/schema";
import type { RecordItem } from "../api";
import type { RecordWorkflowInfo } from "./model";

const calls: { method: string; path: string; body?: any }[] = [];
const answers: { patch?: () => unknown } = {};

vi.mock("@/app/api", async (importOriginal) => {
  const real: any = await importOriginal();
  const respond = async (method: string, path: string, body?: any) => {
    calls.push({ method, path, body });
    if (method === "PATCH" && answers.patch) return answers.patch();
    if (path === "/automation/meta") return { enabled: true, allowedHosts: [] };
    if (path === "/forms" || path === "/processes/startable" || path === "/directory/search") return [];
    return null;
  };
  return {
    ...real,
    api: {
      get: (p: string, q?: any) => respond("GET", p, q),
      post: (p: string, b?: any) => respond("POST", p, b),
      put: (p: string, b?: any) => respond("PUT", p, b),
      patch: (p: string, b?: any) => respond("PATCH", p, b),
      del: (p: string) => respond("DELETE", p),
    },
  };
});
// the condition editors and the action editor have tests of their own
vi.mock("@/components/RqlInput", () => ({ RqlInput: () => null }));
vi.mock("@/components/ConditionBuilder", () => ({ ConditionBuilder: () => null }));
vi.mock("@/modules/automation/ActionEditor", () => ({ ActionEditor: () => null }));

afterEach(() => {
  document.body.innerHTML = "";
  calls.length = 0;
  delete answers.patch;
});

const settle = async (n = 6) => {
  for (let i = 0; i < n; i++) await act(async () => { await new Promise((r) => setTimeout(r, 5)); });
};
async function waitFor(check: () => boolean, what: string, ms = 5000) {
  const until = Date.now() + ms;
  while (!check()) {
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await act(async () => { await new Promise((r) => setTimeout(r, 10)); });
  }
}
const click = async (el: Element | null | undefined) => {
  if (!el) throw new Error("nothing to click");
  await act(async () => { (el as HTMLElement).click(); });
};
const button = (root: ParentNode, text: string) =>
  [...root.querySelectorAll("button")].find((b) => b.textContent?.replace(/\s/g, "") === text.replace(/\s/g, "")) as HTMLButtonElement | undefined;
const type = async (el: HTMLInputElement | HTMLTextAreaElement, value: string) => {
  const proto = el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
  await act(async () => {
    Object.getOwnPropertyDescriptor(proto, "value")!.set!.call(el, value);
    el.dispatchEvent(new Event("input", { bubbles: true }));
  });
};
const occurrences = (text: string) => (document.body.textContent ?? "").split(text).length - 1;

function setup() {
  (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
  if (!(globalThis as any).ResizeObserver) (globalThis as any).ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
  if (!window.matchMedia)
    (window as any).matchMedia = (media: string) => ({
      matches: false, media, onchange: null, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false,
    });
}

async function render(node: React.ReactNode) {
  setup();
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  await act(async () => root.render(<QueryClientProvider client={client}><App message={{ duration: 0 }}>{node}</App></QueryClientProvider>));
  await settle();
  return { div, unmount: async () => { await act(async () => root.unmount()); div.remove(); } };
}

const state: FieldComponent = {
  type: "select", key: "state", label: "وضعیت درخواست",
  options: [{ value: "registered", label: "ثبت‌شده" }, { value: "review", label: "در بررسی" }, { value: "approved", label: "تأییدشده" }, { value: "rejected", label: "ردشده" }],
};
const note: FieldComponent = { type: "textarea", key: "note", label: "یادداشت" };
const recordSchema: FormSchema = { components: [{ type: "text", key: "title", label: "عنوان" }, state, note] };
const record: RecordItem = {
  id: "r1", formId: "f1", formVersion: 2, status: "submitted", version: 7, data: { title: "وام", state: "review" }, createdAt: "", updatedAt: "",
  uniquePermissions: false,
};
const info = (transitions: RecordWorkflowInfo["transitions"]): RecordWorkflowInfo => ({
  field: "state", status: "review",
  statuses: [
    { value: "registered", label: "ثبت‌شده", category: "todo" }, { value: "review", label: "در بررسی", category: "doing", color: "orange" },
    { value: "approved", label: "تأییدشده", category: "done", color: "green" }, { value: "rejected", label: "ردشده", category: "done", color: "red" },
  ],
  transitions,
});

describe("record page: transition buttons", () => {
  async function mount(transitions: RecordWorkflowInfo["transitions"], onDone = vi.fn()) {
    const { TransitionButtons } = await import("./TransitionButtons");
    const r = await render(<TransitionButtons formId="f1" record={record} schema={recordSchema} workflow={info(transitions)} onDone={onDone} />);
    return { ...r, onDone };
  }

  it("takes a transition with one PATCH of the status at the version the page shows", async () => {
    answers.patch = () => ({ id: "r1", readable: true, version: 8 });
    const { div, onDone, unmount } = await mount([
      { id: "approve", label: "تأیید", to: "approved", require: [] },
      { id: "reject", label: "رد", to: "rejected", require: ["note"] },
      { id: "back", label: "بازگشت", to: "registered", require: [] },
      { id: "close", label: "بستن", to: "rejected", require: [] },
    ]);
    // three buttons; the rest in a menu
    expect(["تأیید", "رد", "بازگشت"].every((t) => button(div, t))).toBe(true);
    expect(button(div, "بستن")).toBeUndefined();
    expect(button(div, "گذارهای دیگر")).toBeDefined();

    await click(button(div, "تأیید"));
    await waitFor(() => onDone.mock.calls.length === 1, "the page to reload");
    expect(calls.filter((c) => c.method === "PATCH")).toEqual([
      { method: "PATCH", path: "/forms/f1/records/r1", body: { set: { state: "approved" }, expectedVersion: 7 } },
    ]);
    expect(document.body.textContent).toContain("«تأیید» انجام شد.");
    await unmount();
  }, 20_000);

  it("asks for the fields a transition requires and sends them with the status", async () => {
    answers.patch = () => ({ id: "r1", readable: true, version: 8 });
    const { div, onDone, unmount } = await mount([{ id: "reject", label: "رد", to: "rejected", require: ["note"] }]);
    await click(button(div, "رد"));
    await waitFor(() => !!document.querySelector(".ant-modal textarea"), "the dialog");
    expect(calls.filter((c) => c.method === "PATCH")).toHaveLength(0);
    const ok = () => [...document.querySelectorAll(".ant-modal-footer button")].find((b) => b.textContent?.includes("رد")) as HTMLElement;
    // empty: not sent
    await click(ok());
    await waitFor(() => (document.body.textContent ?? "").includes("برای «رد»، «یادداشت» را پر کنید."), "the missing field");
    expect(calls.filter((c) => c.method === "PATCH")).toHaveLength(0);

    await type(document.querySelector(".ant-modal textarea") as HTMLTextAreaElement, "مدارک ناقص است");
    await click(ok());
    await waitFor(() => onDone.mock.calls.length === 1, "the transition");
    expect(calls.filter((c) => c.method === "PATCH").map((c) => c.body)).toEqual([{ set: { note: "مدارک ناقص است", state: "rejected" }, expectedVersion: 7 }]);
    await unmount();
  }, 20_000);

  it("shows a transition's screen though nothing is required, and sends what was filled or changed there", async () => {
    answers.patch = () => ({ id: "r1", readable: true, version: 8 });
    const { onDone, unmount, div } = await mount([{ id: "approve", label: "تأیید", to: "approved", require: [], screen: ["title", "note"] }]);
    await click(button(div, "تأیید"));
    await waitFor(() => !!document.querySelector(".ant-modal textarea"), "the transition's screen");
    expect(calls.filter((c) => c.method === "PATCH")).toHaveLength(0);
    // the record's values as they are; nothing on it is required
    expect(document.querySelector<HTMLInputElement>(".ant-modal input")!.value).toBe("وام");
    await type(document.querySelector(".ant-modal textarea") as HTMLTextAreaElement, "با سقف کمتر");
    await click([...document.querySelectorAll(".ant-modal-footer button")].find((b) => b.textContent?.includes("تأیید")));
    await waitFor(() => onDone.mock.calls.length === 1, "the transition");
    expect(calls.filter((c) => c.method === "PATCH").map((c) => c.body)).toEqual([{ set: { note: "با سقف کمتر", state: "approved" }, expectedVersion: 7 }]);
    await unmount();
  }, 20_000);

  it("shows the server's Persian refusal once, and reloads a record changed meanwhile", async () => {
    const { ApiError } = await import("@/app/api");
    const refusal = "انجام «تأیید» برای شما مجاز نیست.";
    answers.patch = () => { throw new ApiError(422, "validation", refusal, { state: [refusal] }); };
    const { div, onDone, unmount } = await mount([{ id: "approve", label: "تأیید", to: "approved", require: [] }]);
    await click(button(div, "تأیید"));
    await waitFor(() => occurrences(refusal) > 0, "the refusal");
    expect(occurrences(refusal)).toBe(1);
    expect(onDone).not.toHaveBeenCalled();

    answers.patch = () => { throw new ApiError(409, "version_conflict", "این رکورد را شخص دیگری در این فاصله تغییر داده است.", undefined, { version: 9 }); };
    await click(button(div, "تأیید"));
    await waitFor(() => onDone.mock.calls.length === 1, "the reload");
    expect(document.body.textContent).toContain("نسخهٔ تازه بارگذاری شد.");
    await unmount();
  }, 20_000);

  it("shows nothing when the person may take no transition", async () => {
    const { div, unmount } = await mount([]);
    expect(div.querySelectorAll("button")).toHaveLength(0);
    await unmount();
  });
});

describe("designer: the workflow tab", () => {
  async function mount(initial: FormSchema) {
    const { WorkflowEditor } = await import("./WorkflowEditor");
    const seen: FormSchema[] = [];
    function Harness() {
      const [s, setS] = useState(initial);
      return <WorkflowEditor schema={s} onChange={(n) => { seen.push(n); setS(n); }} formId="f1" workspaceId="w1" serverIssues={[]} />;
    }
    const r = await render(<Harness />);
    return { ...r, seen, last: () => seen[seen.length - 1] };
  }

  it("adds a workflow on a select field, chains its statuses and draws them", async () => {
    const { div, last, unmount } = await mount(recordSchema);
    expect(div.textContent).toContain("این فرم گردش کار ندارد.");
    await click(button(div, "افزودن گردش کار"));
    expect(last().workflow).toMatchObject({ field: "state", initial: "registered", transitions: [] });
    // a workflow without transitions is warned of
    expect(div.textContent).toContain("گردش کار هیچ گذاری ندارد");

    await click(button(div, "گذارهای پیاپی"));
    expect(last().workflow!.transitions!.map((t) => `${t.from.join(",")}→${t.to}`)).toEqual(["registered→review", "review→approved", "approved→rejected"]);
    const svg = div.querySelector("svg[role=img]")!;
    expect(svg).not.toBeNull();
    expect([...svg.querySelectorAll("rect")].length).toBe(4);
    expect(svg.textContent).toContain("در بررسی");
    expect(svg.textContent).toContain("انجام‌شده");
    await unmount();
  }, 20_000);

  it("opens a transition from the diagram and applies what the drawer changes", async () => {
    const withWorkflow: FormSchema = {
      ...recordSchema,
      workflow: { field: "state", initial: "registered", transitions: [{ id: "submit", label: "ارسال", from: ["registered"], to: "review" }] },
    };
    const { div, last, unmount } = await mount(withWorkflow);
    const label = [...div.querySelectorAll("svg text")].find((t) => t.textContent === "ارسال")!;
    await act(async () => { label.dispatchEvent(new MouseEvent("click", { bubbles: true })); });
    await waitFor(() => !!document.querySelector(".ant-drawer-open"), "the drawer");
    expect(document.querySelector(".ant-drawer-title")?.textContent).toBe("گذار «ارسال»");

    const title = document.querySelector<HTMLInputElement>(".ant-drawer input[maxlength='60']")!;
    await type(title, "ارسال برای بررسی");
    await click(button(document.querySelector(".ant-drawer")!, "اعمال"));
    expect(last().workflow!.transitions).toEqual([
      { id: "submit", label: "ارسال برای بررسی", from: ["registered"], to: "review", conditionText: null, who: [] },
    ]);
    await unmount();
  }, 20_000);
});
