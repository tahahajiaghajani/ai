// The kartable as banks work it: initial and signature over the seal of the case data, forward with its recall, return to
// any earlier step, information requests, bulk actions with a result per task, the printable case file and the SLA-breach
// risk where the work is done.
// Run: npx vitest run src/modules/process/kartable.test.tsx
import { act, type ReactNode } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ConfigProvider, message } from "antd";
import type { CaseFile, TaskDetail, TaskListItem, TaskRiskTag, TimelineEntry } from "./api";
import { CasePrintPage } from "./CasePrintPage";
import { KartablePage, sharedOutcomes } from "./KartablePage";
import { TaskPage } from "./TaskPage";
import { CaseTimeline } from "./shared";
import { button, click, fakeApi, problem, renderRoutes, typeInto, waitFor, type ApiCall } from "./testing";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1", displayName: "مریم کاظمی" }, org: { name: "بانک نمونه" } }, can: () => true }) }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

// without motion: jsdom never ends AntD's closing animation, and a dialog destroys its content only after it
const still = (el: ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;
const taskRoutes = [
  { path: "/tasks/:id", element: still(<TaskPage />) },
  { path: "/kartable", element: <p>کارتابل</p> },
  { path: "/instances/:id/print", element: <p>نسخهٔ چاپی</p> },
];

const SEAL = "3f9a1c0be47d52a8c6e1f0d93b7a2e5c4d8f61a09b3c7e2d5f4a1b0c9e8d7f6a";
const outcomes = [
  { key: "approve", label: "موافقت", type: "positive" as const },
  { key: "reject", label: "مخالفت", type: "negative" as const, requireComment: true },
];

const detail = (actions: Partial<TaskDetail["actions"]> = {}, extra: Partial<TaskDetail> = {}): TaskDetail => ({
  task: {
    id: "t1", name: "تأیید مدیر شعبه", kind: "approval", status: "open", priority: 0, slaStatus: "on_track", createdAt: "2026-12-01T08:00:00Z",
    nodeId: "manager", escalationLevel: 0, approval: true, outcomes,
    names: { assignee: "مریم کاظمی", initiator: "علی رضایی" }, candidates: [],
  },
  instance: {
    id: "i1", number: "1405-00007", status: "active", startedAt: "2026-12-01T07:00:00Z", slaStatus: "on_track", initiatorId: "u2",
    process: { id: "p1", key: "loan", name: "درخواست تسهیلات" },
  },
  form: null,
  actions: {
    complete: true, claim: false, unclaim: false, forward: true, cc: false, delegate: false, returnPrevious: true, returnInitiator: true, returnStep: true,
    requestInfo: true, cancelInfo: false, saveDraft: false, comment: true, attach: false, reassign: false, paraf: true, sign: true, recall: false, ...actions,
  },
  canAct: true,
  seal: SEAL,
  signWith: "password",
  returnSteps: [
    { nodeId: "review", name: "بررسی کارشناس", byName: "سارا محمدی", completedAt: "2026-12-01T07:30:00Z" },
    { nodeId: "intake", name: "ثبت درخواست", byName: "علی رضایی", completedAt: "2026-12-01T07:10:00Z" },
  ],
  infoRequests: [],
  history: [],
  attachments: [],
  ...extra,
});

/** The open dialog with this title (a closed one stays in the page, hidden). */
const dialog = (title: string) =>
  [...document.querySelectorAll<HTMLElement>(".ant-modal")].find((m) =>
    m.querySelector(".ant-modal-title")?.textContent === title && (m.closest(".ant-modal-wrap") as HTMLElement | null)?.style.display !== "none");

async function openDialog(title: string) {
  await waitFor(() => !!dialog(title), `the dialog «${title}»`);
  return dialog(title)!;
}

/** Picks an item of the task's «کنش‌ها» menu. */
async function action(root: HTMLElement, label: string) {
  await click(button(root, "کنش‌ها"));
  const item = () => [...document.querySelectorAll<HTMLElement>(".ant-dropdown-menu-item")].find((x) => x.textContent?.trim() === label);
  await waitFor(() => !!item(), `the action «${label}»`);
  await click(item()!);
}

/** Opens an AntD select (mousedown, as a pointer does) and clicks the option that reads so. */
async function pick(select: Element, text: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.textContent!.includes(text));
  await waitFor(() => !!option(), `the option «${text}»`);
  await click(option()!);
}

const posted = (calls: ApiCall[], path: string) => calls.filter((c) => c.method === "POST" && c.path === path);
const radio = (root: ParentNode, value: string) => root.querySelector<HTMLInputElement>(`input[type=radio][value="${value}"]`)!;
const okButton = (m: HTMLElement) => m.querySelector<HTMLButtonElement>(".ant-modal-footer .ant-btn-primary")!;

describe("the task page's kartable dialogs", () => {
  it("forward sends the receiver and the margin note, then goes back to the kartable", async () => {
    const calls = fakeApi({
      "GET /tasks/t1": () => detail(),
      "GET /tasks/t1/suggest-assignee": () => ({ items: [] }),
      "GET /directory/search": () => [{ type: "user", id: "u5", name: "رضا احمدی" }],
      "POST /tasks/t1/forward": () => ({ ok: true }),
    });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    await action(page.div, "ارجاع با هامش");
    const m = await openDialog("ارجاع با هامش");
    expect(okButton(m).disabled).toBe(true);
    await pick(m.querySelector(".ant-select")!, "رضا احمدی");
    typeInto(m.querySelector("textarea")!, "لطفاً سوابق مشتری بررسی شود");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/forward").length === 1, "the forward");
    expect(posted(calls, "/tasks/t1/forward")[0].body).toEqual({ targetId: "u5", targetType: "user", note: "لطفاً سوابق مشتری بررسی شود" });
    await waitFor(() => page.router.state.location.pathname === "/kartable", "the kartable");
    await page.unmount();
  }, 30_000);

  it("return goes to the step the person picks among the case's earlier steps, with the reason", async () => {
    const calls = fakeApi({
      "GET /tasks/t1": () => detail(),
      "POST /tasks/t1/return": () => ({ ok: true }),
    });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    await action(page.div, "برگشت");
    const m = await openDialog("برگشت پرونده");
    expect(radio(m, "previous").checked).toBe(true);
    await click(radio(m, "step"));
    await waitFor(() => !!m.querySelector(".ant-select"), "the step picker");
    typeInto(m.querySelector("textarea")!, "گواهی درآمد ناقص است");
    await waitFor(() => !!m.querySelector("textarea")?.value, "the reason");
    expect(okButton(m).disabled).toBe(true); // no step picked yet
    await pick(m.querySelector(".ant-select")!, "بررسی کارشناس");
    await waitFor(() => !okButton(m).disabled, "the return allowed");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/return").length === 1, "the return");
    expect(posted(calls, "/tasks/t1/return")[0].body).toEqual({ to: "step", reason: "گواهی درآمد ناقص است", nodeId: "review" });
    await waitFor(() => page.router.state.location.pathname === "/kartable", "the kartable");
    await page.unmount();
  }, 30_000);

  it("return offers only what the step allows: to the initiator when there is no earlier step to go back to", async () => {
    const calls = fakeApi({
      "GET /tasks/t1": () => detail({ returnPrevious: false, returnStep: false }, { returnSteps: [] }),
      "POST /tasks/t1/return": () => ({ ok: true }),
    });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    await action(page.div, "برگشت");
    const m = await openDialog("برگشت پرونده");
    expect(radio(m, "initiator").checked).toBe(true);
    expect(radio(m, "previous").disabled).toBe(true);
    expect(radio(m, "step").disabled).toBe(true);
    typeInto(m.querySelector("textarea")!, "مدارک ناقص");
    await waitFor(() => !okButton(m).disabled, "the return allowed");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/return").length === 1, "the return");
    expect(posted(calls, "/tasks/t1/return")[0].body).toEqual({ to: "initiator", reason: "مدارک ناقص" });
    await page.unmount();
  }, 30_000);

  it("an information request goes to the initiator or to a colleague, with the question", async () => {
    const calls = fakeApi({
      "GET /tasks/t1": () => detail(),
      "GET /directory/search": () => [{ type: "user", id: "u7", name: "نرگس صالحی" }],
      "POST /tasks/t1/request-info": () => ({ ok: true }),
    });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    await action(page.div, "درخواست اطلاعات (توقف مهلت)");
    let m = await openDialog("درخواست اطلاعات");
    typeInto(m.querySelector("textarea")!, "آخرین فیش حقوقی را بفرستید.");
    await waitFor(() => !okButton(m).disabled, "the question");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/request-info").length === 1, "the request to the initiator");
    expect(posted(calls, "/tasks/t1/request-info")[0].body).toEqual({ from: "initiator", question: "آخرین فیش حقوقی را بفرستید." });
    await waitFor(() => !dialog("درخواست اطلاعات"), "the dialog closed");

    await action(page.div, "درخواست اطلاعات (توقف مهلت)");
    m = await openDialog("درخواست اطلاعات");
    await click(radio(m, "user"));
    await waitFor(() => !!m.querySelector(".ant-select"), "the colleague picker");
    await pick(m.querySelector(".ant-select")!, "نرگس صالحی");
    typeInto(m.querySelector("textarea")!, "استعلام چک برگشتی؟");
    await waitFor(() => !okButton(m).disabled, "the question");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/request-info").length === 2, "the request to the colleague");
    expect(posted(calls, "/tasks/t1/request-info")[1].body).toEqual({ from: "u7", question: "استعلام چک برگشتی؟" });
    await page.unmount();
  }, 30_000);

  it("an initial carries the seal of what the page shows; when the case changed meanwhile the page reads it again", async () => {
    const errors = vi.spyOn(message, "error").mockImplementation((() => Promise.resolve(true)) as any);
    let refuse = false;
    const calls = fakeApi({
      "GET /tasks/t1": () => detail(),
      "POST /tasks/t1/paraf": () => refuse
        ? problem(409, "seal_changed", "دادهٔ پرونده پس از باز کردن این صفحه تغییر کرده است؛ صفحه را دوباره بخوانید و سپس امضا یا پاراف کنید.")
        : { seal: SEAL, at: "2026-12-01T09:00:00Z" },
    });
    const reads = () => calls.filter((c) => c.method === "GET" && c.path === "/tasks/t1").length;
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    await action(page.div, "پاراف");
    let m = await openDialog("پاراف");
    expect(m.querySelector(".raval-seal")?.textContent).toBe(SEAL.slice(0, 16) + "…");
    typeInto(m.querySelector("textarea")!, "بررسی شد");
    await waitFor(() => m.querySelector("textarea")!.value === "بررسی شد", "the note");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/paraf").length === 1, "the initial");
    expect(posted(calls, "/tasks/t1/paraf")[0].body).toEqual({ seal: SEAL, note: "بررسی شد" });
    await waitFor(() => !dialog("پاراف"), "the dialog closed");

    refuse = true;
    const before = reads();
    await action(page.div, "پاراف");
    m = await openDialog("پاراف");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/paraf").length === 2, "the second initial");
    expect(posted(calls, "/tasks/t1/paraf")[1].body).toEqual({ seal: SEAL });
    await waitFor(() => reads() > before, "the task read again");
    await waitFor(() => !dialog("پاراف"), "the dialog closed");
    expect(errors).toHaveBeenCalledWith("دادهٔ پرونده پس از باز کردن این صفحه تغییر کرده است؛ صفحه را دوباره بخوانید و سپس امضا یا پاراف کنید.");
    errors.mockRestore();
    await page.unmount();
  }, 30_000);

  it("a signature is confirmed with the person's password; a wrong one is typed again", async () => {
    let answer: unknown = problem(400, "bad_password", "گذرواژه درست نیست.");
    const calls = fakeApi({
      "GET /tasks/t1": () => detail(),
      "POST /tasks/t1/sign": () => answer,
    });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    await action(page.div, "امضا");
    const m = await openDialog("امضا");
    expect(m.querySelector("input[inputmode=numeric]")).toBeNull();
    const password = () => m.querySelector<HTMLInputElement>("input[type=password]")!;
    expect(okButton(m).disabled).toBe(true);
    typeInto(password(), "wrong-one");
    await waitFor(() => !okButton(m).disabled, "the password typed");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/sign").length === 1, "the first signature");
    await waitFor(() => password().value === "", "the wrong password cleared");
    expect(dialog("امضا")).toBeTruthy();

    answer = { seal: SEAL, at: "2026-12-01T09:00:00Z" };
    typeInto(password(), "Correct#Horse1");
    typeInto(m.querySelector("textarea")!, "موافقت با سقف یک میلیارد ریال");
    await waitFor(() => !okButton(m).disabled, "the password typed");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/sign").length === 2, "the signature");
    expect(posted(calls, "/tasks/t1/sign")[1].body).toEqual({ seal: SEAL, password: "Correct#Horse1", note: "موافقت با سقف یک میلیارد ریال" });
    await waitFor(() => !dialog("امضا"), "the dialog closed");
    await page.unmount();
  }, 30_000);

  it("a person with two-step sign-in signs with its one-time code", async () => {
    const calls = fakeApi({
      "GET /tasks/t1": () => detail({}, { signWith: "code" }),
      "POST /tasks/t1/sign": () => ({ seal: SEAL, at: "2026-12-01T09:00:00Z" }),
    });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    await action(page.div, "امضا");
    const m = await openDialog("امضا");
    expect(m.querySelector("input[type=password]")).toBeNull();
    typeInto(m.querySelector<HTMLInputElement>("input[inputmode=numeric]")!, " 123456 ");
    await waitFor(() => !okButton(m).disabled, "the code typed");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/sign").length === 1, "the signature");
    expect(posted(calls, "/tasks/t1/sign")[0].body).toEqual({ seal: SEAL, code: "123456" });
    await page.unmount();
  }, 30_000);

  it("a person whose authenticator is out of reach signs with one of their recovery codes", async () => {
    const calls = fakeApi({
      "GET /tasks/t1": () => detail({}, { signWith: "code" }),
      "POST /tasks/t1/sign": () => ({ seal: SEAL, at: "2026-12-01T09:00:00Z" }),
    });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    await action(page.div, "امضا");
    const m = await openDialog("امضا");
    typeInto(m.querySelector<HTMLInputElement>("input[inputmode=numeric]")!, "123");
    await click(button(m, "برنامهٔ احراز هویت در دسترس نیست (کد بازیابی)"));
    const recovery = () => m.querySelector<HTMLInputElement>("input[placeholder='XXXXX-XXXXX-XXXXX']");
    await waitFor(() => recovery() !== null, "the recovery code field");
    // what was typed for the app is not sent as a recovery code
    expect(recovery()!.value).toBe("");
    expect(m.querySelector("input[inputmode=numeric]")).toBeNull();
    expect(okButton(m).disabled).toBe(true);
    typeInto(recovery()!, " abcde-fghij-klmno ");
    await waitFor(() => !okButton(m).disabled, "the code typed");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/t1/sign").length === 1, "the signature");
    expect(posted(calls, "/tasks/t1/sign")[0].body).toEqual({ seal: SEAL, code: "abcde-fghij-klmno" });
    await page.unmount();
  }, 30_000);

  it("the actions follow the server: no initial or signature for a viewer, a recall for the one who forwarded", async () => {
    const calls = fakeApi({
      "GET /tasks/t1": () => detail({ complete: false, forward: false, returnPrevious: false, returnInitiator: false, returnStep: false, requestInfo: false, paraf: false, sign: false, recall: true }, { canAct: false, seal: null, signWith: null }),
      "POST /tasks/t1/recall": () => ({ ok: true }),
    });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    await click(button(page.div, "کنش‌ها"));
    await waitFor(() => document.querySelectorAll(".ant-dropdown-menu-item").length > 0, "the menu");
    const labels = [...document.querySelectorAll(".ant-dropdown-menu-item")].map((x) => x.textContent!.trim());
    expect(labels).toEqual(["بازپس‌گیری ارجاع", "نسخهٔ چاپی پرونده"]);
    await click([...document.querySelectorAll<HTMLElement>(".ant-dropdown-menu-item")].find((x) => x.textContent!.trim() === "بازپس‌گیری ارجاع")!);
    await waitFor(() => [...document.querySelectorAll("button")].some((b) => b.textContent?.trim() === "بازپس‌گیری"), "the confirmation");
    await click(button(document.body, "بازپس‌گیری"));
    await waitFor(() => posted(calls, "/tasks/t1/recall").length === 1, "the recall");

    await action(page.div, "نسخهٔ چاپی پرونده");
    await waitFor(() => page.router.state.location.pathname === "/instances/i1/print", "the printout");
    expect(page.router.state.location.search).toBe("?taskId=t1");
    await page.unmount();
  }, 30_000);
});

describe("the case history", () => {
  it("shows initials and signatures with the seal they were given over, and the step a case was returned to", async () => {
    const at = "2026-12-01T09:00:00Z";
    const items: TimelineEntry[] = [
      { type: "action", key: "1", at, action: "paraf", actorName: "مریم کاظمی", taskName: "تأیید مدیر شعبه", data: { seal: SEAL, step: "تأیید مدیر شعبه", bulk: true } },
      { type: "action", key: "2", at, action: "sign", actorName: "مریم کاظمی", taskName: "تأیید مدیر شعبه", data: { seal: SEAL, method: "code" }, note: "موافقت" },
      { type: "action", key: "3", at, action: "return", actorName: "مریم کاظمی", taskName: "تأیید مدیر شعبه", data: { to: "step", step: "بررسی کارشناس", targetName: "سارا محمدی" }, note: "گواهی درآمد ناقص است" },
      { type: "action", key: "4", at, action: "recall", actorName: "سارا محمدی", targetName: "رضا احمدی", taskName: "بررسی کارشناس" },
    ];
    const page = await renderRoutes([{ path: "/", element: <CaseTimeline items={items} /> }], "/");
    const entries = [...page.div.querySelectorAll(".ant-timeline-item")].map((x) => x.textContent!);
    expect(entries[0]).toContain("پاراف");
    expect(entries[0]).toContain(SEAL.slice(0, 16));
    expect(entries[0]).toContain("گروهی");
    expect(entries[1]).toContain("امضا");
    expect(entries[1]).toContain("با کد یک‌بارمصرف");
    expect(entries[2]).toContain("برگشت به «بررسی کارشناس» (سارا محمدی)");
    expect(entries[3]).toContain("بازپس‌گیری ارجاع به رضا احمدی");
    expect(page.div.querySelector(".raval-seal")?.getAttribute("title")).toBe(SEAL);
    await page.unmount();
  });
});

const row = (extra: Partial<TaskListItem>): TaskListItem => ({
  id: "t1", name: "تأیید مدیر شعبه", kind: "approval", status: "open", priority: 0, slaStatus: "on_track", createdAt: "2026-12-01T08:00:00Z",
  instanceId: "i1", processId: "p1", processName: "درخواست تسهیلات", number: "1405-00001", claimable: false, returned: false, hasDraft: false,
  escalationLevel: 0, outcomes, ...extra,
});
const counts = { counts: { current: 3, overdue: 0, unseen: 0, group: 0, followup: 1, cc: 0, drafts: 0 }, queues: [], delegations: 0 };
const kartableRoutes = [{ path: "/kartable", element: still(<KartablePage />) }, { path: "/tasks/:id", element: <p>کار</p> }];

describe("bulk kartable actions", () => {
  it("offer the outcomes the selected tasks share", () => {
    const review = row({ id: "t3", outcomes: [{ key: "done", label: "انجام شد" }] });
    expect(sharedOutcomes([row({ id: "t1" }), row({ id: "t2" })]).map((o) => o.key)).toEqual(["approve", "reject"]);
    expect(sharedOutcomes([row({ id: "t1" }), review])).toEqual([]);
    expect(sharedOutcomes([row({ id: "t1" }), row({ id: "t2", outcomes: [outcomes[1]] })]).map((o) => o.key)).toEqual(["reject"]);
    expect(sharedOutcomes([])).toEqual([]);
  });

  it("send the selected tasks to the server and show what happened to each; what was refused stays selected", async () => {
    const tasks = [
      row({ id: "t1", number: "1405-00001" }),
      row({ id: "t2", number: "1405-00002" }),
      row({ id: "t3", number: "1405-00003", name: "بررسی کارشناس", outcomes: [{ key: "done", label: "انجام شد" }] }),
    ];
    const calls = fakeApi({
      "GET /kartable/counts": () => counts,
      "GET /kartable": () => ({ items: tasks, total: 3, page: 1, pageSize: 20 }),
      "GET /processes/startable": () => [],
      "POST /tasks/bulk": (body) => body.action === "complete"
        ? { results: [{ taskId: "t1", ok: true }, { taskId: "t2", ok: false, error: "این کار در کارتابل شما نیست.", code: "forbidden" }], done: 1, failed: 1 }
        : { results: body.taskIds.map((taskId: string) => ({ taskId, ok: true })), done: body.taskIds.length, failed: 0 },
    });
    const page = await renderRoutes(kartableRoutes, "/kartable");
    await waitFor(() => page.div.textContent!.includes("1405-00003"), "the rows");
    const check = (number: string) => [...page.div.querySelectorAll("tbody tr")].find((r) => r.textContent!.includes(number))!.querySelector<HTMLInputElement>("input[type=checkbox]")!;
    await click(check("1405-00001"));
    await click(check("1405-00002"));
    await waitFor(() => page.div.textContent!.includes("۲ کار انتخاب شده"), "the bulk bar");

    await click(button(page.div, "انجام گروهی"));
    let m = await openDialog("انجام گروهی · ۲ کار");
    await click(radio(m, "reject"));
    await waitFor(() => m.textContent!.includes("توضیح (برای این نتیجه لازم است)"), "the comment required");
    expect(okButton(m).disabled).toBe(true);
    typeInto(m.querySelector("textarea")!, "سقف اعتبار شعبه پر شده است");
    await waitFor(() => !okButton(m).disabled, "the bulk completion allowed");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/bulk").length === 1, "the bulk completion");
    expect(posted(calls, "/tasks/bulk")[0].body).toEqual({ action: "complete", taskIds: ["t1", "t2"], outcome: "reject", comment: "سقف اعتبار شعبه پر شده است" });

    const results = await openDialog("نتیجهٔ انجام گروهی");
    const lines = [...results.querySelectorAll("tbody tr")].map((r) => r.textContent!);
    expect(lines[0]).toContain("1405-00001");
    expect(lines[0]).toContain("انجام شد");
    expect(lines[1]).toContain("1405-00002");
    expect(lines[1]).toContain("انجام نشد");
    expect(lines[1]).toContain("این کار در کارتابل شما نیست.");
    await click(button(results, "بستن"));
    await waitFor(() => page.div.textContent!.includes("۱ کار انتخاب شده"), "the refused task still selected");

    // tasks of different steps share no outcome: they are initialled or forwarded together, not completed
    await click(check("1405-00003"));
    await waitFor(() => page.div.textContent!.includes("۲ کار انتخاب شده"), "two selected");
    await click(button(page.div, "انجام گروهی"));
    m = await openDialog("انجام گروهی · ۲ کار");
    expect(m.textContent).toContain("نتیجهٔ مشترکی ندارند");
    expect(okButton(m).disabled).toBe(true);
    await click(button(m, "انصراف"));

    await click(button(page.div, "پاراف گروهی"));
    m = await openDialog("پاراف گروهی · ۲ کار");
    typeInto(m.querySelector("textarea")!, "رؤیت شد");
    await waitFor(() => m.querySelector("textarea")!.value === "رؤیت شد", "the note");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/bulk").length === 2, "the bulk initial");
    expect(posted(calls, "/tasks/bulk")[1].body).toEqual({ action: "paraf", taskIds: ["t2", "t3"], note: "رؤیت شد" });
    await openDialog("نتیجهٔ پاراف گروهی");
    await page.unmount();
  }, 30_000);

  it("forward the selected tasks to one receiver with one margin note", async () => {
    const calls = fakeApi({
      "GET /kartable/counts": () => counts,
      "GET /kartable": () => ({ items: [row({ id: "t1", number: "1405-00001" }), row({ id: "t2", number: "1405-00002" })], total: 2, page: 1, pageSize: 20 }),
      "GET /processes/startable": () => [],
      "GET /directory/search": () => [{ type: "group", id: "g1", name: "کارشناسان اعتبارات" }],
      "POST /tasks/bulk": (body) => ({ results: body.taskIds.map((taskId: string) => ({ taskId, ok: true })), done: body.taskIds.length, failed: 0 }),
    });
    const page = await renderRoutes(kartableRoutes, "/kartable");
    await waitFor(() => page.div.textContent!.includes("1405-00002"), "the rows");
    // the header's box selects every row of the page
    await click(page.div.querySelector<HTMLInputElement>("thead input[type=checkbox]")!);
    await waitFor(() => page.div.textContent!.includes("۲ کار انتخاب شده"), "the bulk bar");
    await click(button(page.div, "ارجاع گروهی"));
    const m = await openDialog("ارجاع گروهی · ۲ کار");
    expect(okButton(m).disabled).toBe(true);
    await pick(m.querySelector(".ant-select")!, "کارشناسان اعتبارات");
    typeInto(m.querySelector("textarea")!, "برای بررسی");
    await waitFor(() => !okButton(m).disabled, "the forward allowed");
    await click(okButton(m));
    await waitFor(() => posted(calls, "/tasks/bulk").length === 1, "the bulk forward");
    expect(posted(calls, "/tasks/bulk")[0].body).toEqual({ action: "forward", taskIds: ["t1", "t2"], targetId: "g1", targetType: "group", note: "برای بررسی" });
    await openDialog("نتیجهٔ ارجاع گروهی");
    await waitFor(() => !page.div.textContent!.includes("کار انتخاب شده"), "the selection cleared");
    await page.unmount();
  }, 30_000);
});

describe("the kartable's look", () => {
  it("puts each folder's count at the middle of its line and the initiator beside their avatar", async () => {
    fakeApi({
      "GET /kartable/counts": () => counts,
      "GET /kartable": () => ({ items: [row({ initiatorName: "دکتر کامران رستگار" })], total: 1, page: 1, pageSize: 20 }),
      "GET /processes/startable": () => [],
    });
    const page = await renderRoutes(kartableRoutes, "/kartable");
    await waitFor(() => page.div.textContent!.includes("1405-00001"), "the rows");
    // a flex row stretches what it holds to its height: the badge would sit at the top of the item
    const folder = [...page.div.querySelectorAll<HTMLElement>(".kartable-folder")].find((f) => f.textContent!.includes("کارتابل جاری"))!;
    expect(folder.querySelector(".ant-badge")?.textContent).toBe("۳");
    expect(folder.style.alignItems).toBe("center");
    const person = page.div.querySelector<HTMLElement>("tbody tr .raval-person")!;
    expect(person.querySelector(".raval-person-avatar")!.textContent).toBe("کر");
    expect(person.textContent).toBe("کردکتر کامران رستگار");
    await page.unmount();
  });
});

describe("the follow-up folder", () => {
  it("takes back a forward its receiver has not opened yet", async () => {
    const calls = fakeApi({
      "GET /kartable/counts": () => counts,
      "GET /kartable": () => ({
        items: [
          { instanceId: "i1", number: "1405-00003", processName: "درخواست تسهیلات", status: "active", slaStatus: "on_track", startedAt: "2026-12-01T07:00:00Z", currentSteps: "تأیید مدیر شعبه", currentAssignees: "رضا احمدی", recallTaskId: "t9" },
          { instanceId: "i2", number: "1405-00004", processName: "درخواست تسهیلات", status: "active", slaStatus: "on_track", startedAt: "2026-12-01T07:00:00Z", currentSteps: "بررسی کارشناس", currentAssignees: "سارا محمدی", recallTaskId: null },
        ],
        total: 2, page: 1, pageSize: 20,
      }),
      "GET /processes/startable": () => [],
      "POST /tasks/t9/recall": () => ({ ok: true }),
    });
    const page = await renderRoutes(kartableRoutes, "/kartable?folder=followup");
    await waitFor(() => page.div.textContent!.includes("1405-00004"), "the cases");
    const recalls = [...page.div.querySelectorAll("tbody button")].filter((b) => b.textContent!.includes("بازپس‌گیری ارجاع"));
    expect(recalls).toHaveLength(1);
    expect(recalls[0].closest("tr")!.textContent).toContain("1405-00003");
    await click(recalls[0] as HTMLElement);
    await waitFor(() => [...document.querySelectorAll("button")].some((b) => b.textContent?.trim() === "بازپس‌گیری"), "the confirmation");
    await click(button(document.body, "بازپس‌گیری"));
    await waitFor(() => posted(calls, "/tasks/t9/recall").length === 1, "the recall");
    await page.unmount();
  }, 30_000);
});

describe("the printable case file", () => {
  const file: CaseFile = {
    instance: {
      id: "i1", number: "1405-00007", title: "تسهیلات شرکت گاما", status: "active", startedAt: "2026-12-01T07:00:00Z", slaStatus: "on_track",
      initiatorName: "علی رضایی", process: { id: "p1", key: "loan", name: "درخواست تسهیلات" },
    },
    form: {
      taskId: "t1", taskName: "تأیید مدیر شعبه",
      schema: {
        components: [
          { type: "text", key: "customer", label: "مشتری" },
          { type: "currency", key: "amount", label: "مبلغ" },
          { type: "text", key: "internal", label: "یادداشت داخلی" },
          { type: "nationalCode", key: "nid", label: "کد ملی" },
          { type: "section", key: "review", label: "بررسی کارشناس", components: [{ type: "text", key: "opinion", label: "نظر کارشناس" }] },
          { type: "section", key: "pay", label: "پرداخت", components: [{ type: "text", key: "receipt", label: "شمارهٔ رسید" }] },   // a later step's
        ],
      },
      fieldStates: { internal: "hidden", receipt: "hidden" },
      data: { customer: "شرکت گاما", amount: 1500000000, nid: "••••5678", opinion: "مناسب است" },
    },
    tasks: [
      { id: "t0", name: "بررسی کارشناس", kind: "user", status: "completed", nodeId: "review", createdAt: "2026-12-01T07:00:00Z", completedAt: "2026-12-01T07:30:00Z", slaStatus: "on_track", outcome: "done", completedByName: "سارا محمدی" },
      { id: "t1", name: "تأیید مدیر شعبه", kind: "approval", status: "open", nodeId: "manager", createdAt: "2026-12-01T07:30:00Z", slaStatus: "on_track", assigneeName: "مریم کاظمی" },
    ],
    history: [
      { type: "activity", key: "a1", at: "2026-12-01T07:00:00Z", endedAt: "2026-12-01T07:30:00Z", nodeType: "userTask", nodeName: "بررسی کارشناس", outcome: "done", actorName: "سارا محمدی" },
      { type: "action", key: "x1", at: "2026-12-01T08:00:00Z", action: "paraf", actorName: "مریم کاظمی", taskName: "تأیید مدیر شعبه", data: { seal: SEAL } },
    ],
    signatures: [
      { id: "s1", action: "paraf", at: "2026-12-01T08:00:00Z", seal: SEAL, bulk: false, step: "تأیید مدیر شعبه", actorName: "مریم کاظمی" },
      { id: "s2", action: "sign", at: "2026-12-01T08:10:00Z", seal: SEAL, method: "password", bulk: false, step: "تأیید مدیر شعبه", actorName: "رضا احمدی", onBehalfOfName: "مریم کاظمی", note: "موافقت" },
    ],
    attachments: [{ id: "f1", blobId: "b1", name: "فیش-حقوقی.pdf", createdAt: "2026-12-01T07:20:00Z", uploadedByName: "علی رضایی", size: 1000, contentType: "application/pdf" }],
    printedBy: "مریم کاظمی",
    printedAt: "2026-12-01T09:00:00Z",
  };

  it("has the letterhead, Jalali dates, the step's form, the steps, the seals of initials and signatures and the history", async () => {
    const calls = fakeApi({ "GET /instances/i1/print": () => file });
    const page = await renderRoutes([{ path: "/instances/:id/print", element: <CasePrintPage /> }], "/instances/i1/print?taskId=t1");
    await waitFor(() => page.div.textContent!.includes("بانک نمونه"), "the printout");
    expect(calls.find((c) => c.path === "/instances/i1/print")!.query.get("taskId")).toBe("t1");
    const text = page.div.textContent!;
    expect(text).toContain("درخواست تسهیلات");
    expect(text).toContain("۱۴۰۵/۰۹/۱۰ ۱۰:۳۰"); // started 07:00 UTC, Tehran +03:30
    expect([...page.div.querySelectorAll("bdi")].find((b) => b.textContent === "1405-00007")?.getAttribute("dir")).toBe("ltr");

    const fields = [...page.div.querySelectorAll("section")[0].querySelectorAll("tr")].map((r) => r.textContent!);
    expect(fields).toEqual(["مشتریشرکت گاما", "مبلغ۱٬۵۰۰٬۰۰۰٬۰۰۰ ریال", "کد ملی••••5678", "نظر کارشناسمناسب است"]);
    expect([...page.div.querySelectorAll("section h5")].map((h) => h.textContent)).toEqual(["بررسی کارشناس"]);   // no title over nothing

    const signatures = [...page.div.querySelectorAll(".raval-signatures tbody tr")];
    expect(signatures).toHaveLength(2);
    expect(signatures[0].textContent).toContain("پاراف");
    expect(signatures[0].textContent).toContain(SEAL); // the whole seal on paper
    expect(signatures[1].textContent).toContain("امضا");
    expect(signatures[1].textContent).toContain("رضا احمدی (به جانشینی از مریم کاظمی)");
    expect(signatures[1].textContent).toContain("با گذرواژه");
    expect(signatures[1].textContent).toContain("۱۴۰۵/۰۹/۱۰ ۱۱:۴۰");

    expect(text).toContain("بررسی کارشناس (کار کاربر) — انجام شد");
    expect(text).toContain("فیش-حقوقی.pdf");
    expect(text).toContain("چاپ: مریم کاظمی · ۱۴۰۵/۰۹/۱۰ ۱۲:۳۰");
    expect(page.div.querySelector(".no-print")?.textContent).toContain("چاپ");
    await page.unmount();
  }, 30_000);
});

describe("the SLA-breach risk where the work is done", () => {
  const LABEL = { low: "ریسک کم", medium: "ریسک متوسط", high: "ریسک زیاد" } as const;
  const risk = (level: keyof typeof LABEL, r: number, extra: Partial<TaskRiskTag> = {}): TaskRiskTag => ({
    level, levelLabel: LABEL[level], risk: r, dueAt: "2026-12-05T09:00:00Z", basis: "heuristic", ...extra,
  });

  it("tags each open task of the kartable; the high-risk filter and the sort by risk are asked of the server", async () => {
    const low = row({ id: "t1", number: "1405-00001", dueAt: "2026-12-20T07:00:00Z", risk: risk("low", 0.02) });
    const high = row({ id: "t2", number: "1405-00002", dueAt: "2026-12-05T09:00:00Z", risk: risk("high", 0.73) });
    const calls = fakeApi({
      "GET /kartable/counts": () => counts,
      "GET /kartable": (_body, q) => (q.get("risk") === "high"
        ? { items: [high], total: 1, page: 1, pageSize: 20 }
        : { items: [low, high], total: 2, page: 1, pageSize: 20 }),
      "GET /processes/startable": () => [],
    });
    const page = await renderRoutes(kartableRoutes, "/kartable");
    await waitFor(() => page.div.textContent!.includes("1405-00002"), "the rows");
    const line = (n: string) => [...page.div.querySelectorAll("tbody tr")].find((r) => r.textContent!.includes(n));
    expect(line("1405-00002")!.querySelector("[data-risk=high]")?.textContent).toBe("ریسک زیاد · ۷۳٪");
    expect(line("1405-00001")!.querySelector("[data-risk=low]")?.textContent).toBe("ریسک کم · ۲٪");

    const lists = () => calls.filter((c) => c.method === "GET" && c.path === "/kartable");
    expect(lists()[0].query.get("risk")).toBeNull();
    expect(lists()[0].query.get("sort")).toBeNull();
    await click(page.div.querySelector<HTMLElement>("[aria-label='فقط پرریسک']")!);
    await waitFor(() => lists().some((c) => c.query.get("risk") === "high"), "the high-risk filter");
    await waitFor(() => !line("1405-00001"), "only the high-risk task");

    const order = [...page.div.querySelectorAll(".ant-select")].find((x) => x.textContent!.includes("ترتیب کارتابل"))!;
    await pick(order, "بیشترین ریسک مهلت");
    await waitFor(() => lists().some((c) => c.query.get("sort") === "risk" && c.query.get("risk") === "high"), "the sort by risk");
    await page.unmount();
  }, 30_000);

  it("the task page shows the probability, the probable finish and what the prediction rests on", async () => {
    fakeApi({ "GET /tasks/t1": () => detail({}, { risk: risk("medium", 0.45, { basis: "step", samples: 40, expectedFinish: "2026-12-05T09:00:00Z" }) }) });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("ریسک مهلت"), "the risk row");
    expect(page.div.querySelector("[data-risk=medium]")?.textContent).toBe("ریسک متوسط · ۴۵٪");
    expect(page.div.textContent).toContain("احتمال گذشتن از مهلت ۴۵٪ · پایان محتمل ۱۴۰۵/۰۹/۱۴ ۱۲:۳۰ · مبنا: سابقهٔ همین مرحله (۴۰ کار پیشین)");
    await page.unmount();
  }, 30_000);

  it("the task page has no risk row for a task without a prediction", async () => {
    fakeApi({ "GET /tasks/t1": () => detail({}, { risk: null }) });
    const page = await renderRoutes(taskRoutes, "/tasks/t1");
    await waitFor(() => page.div.textContent!.includes("تأیید مدیر شعبه"), "the task");
    expect(page.div.textContent).not.toContain("ریسک مهلت");
    expect(page.div.querySelector("[data-risk]")).toBeNull();
    await page.unmount();
  }, 30_000);
});
