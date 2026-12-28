// The composer's pages (docs/spec/COMPOSER.md §7) with a fake API: the description, each state of a composition, the
// preview and creating. Run: npx vitest run src/modules/process/composer
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { message } from "antd";
import { button, click, fakeApi, problem, renderRoutes, typeInto, waitFor } from "../testing";
import { ComposePage } from "./ComposePage";
import { COMMITTED_MESSAGE, CompositionPage } from "./CompositionPage";
import type { Composition, CompositionDetail } from "./api";
import { ProcessList } from "../ProcessesPage";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("../bpmn/bpmn", () => ({ BpmnViewerView: ({ xml }: { xml: string }) => <div data-testid="bpmn">{xml}</div> }));

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  document.body.innerHTML = "";
});

const workspace = (id: string, name: string, permissions: string[]) => ({ id, key: id, name, permissions, archivedAt: null });

const preview = (extra: Partial<Composition> = {}): Composition => ({
  name: "درخواست وام", summary: "وام قرض‌الحسنه با تأیید رئیس شعبه", processKey: "loan-request", xml: "<bpmn/>",
  forms: [
    {
      ref: "case", title: "فرم درخواست وام", role: "case", status: "new", key: "loan-request-form",
      fields: [
        { key: "nationalCode", label: "کد ملی", type: "nationalCode", typeLabel: "کد ملی", required: true, sensitive: true, options: [], step: "start", reusedFromForm: "اطلاعات مشتری", reusedFromKey: "nationalCode" },
        { key: "amount", label: "مبلغ وام", type: "currency", typeLabel: "مبلغ", required: true, sensitive: false, options: [], settings: ["حداکثر ۲٬۰۰۰٬۰۰۰٬۰۰۰ ریال"], step: "start" },
        { key: "kind", label: "نوع وام", type: "select", typeLabel: "فهرست", required: true, sensitive: false, options: ["قرض‌الحسنه", "ضروری"], settings: ["در آغاز: ضروری"], step: "start" },
      ],
    },
    { ref: "f2", title: "درخواست مرخصی", role: "case", status: "existing", key: "leave-request", fields: [] },
  ],
  steps: [
    { id: "start", nodeId: "StartEvent_1", name: "ثبت درخواست", kind: "start", kindLabel: "شروع", actorResolved: true, editable: ["کد ملی", "مبلغ وام"], required: ["کد ملی", "مبلغ وام"], readOnly: [], hidden: [] },
    {
      id: "s1", nodeId: "Activity_s1", name: "تأیید رئیس شعبه", kind: "approval", kindLabel: "تأیید", actor: "سمت رئیس شعبه (نزدیک‌ترین واحد بالای آغازکننده)",
      actorResolved: true, formRef: "case", formMode: "case", editable: [], required: [], readOnly: ["کد ملی", "مبلغ وام"], hidden: [], due: "۲ روز کاری",
      late: ["۱ روز کاری پیش از پایان مهلت به انجام‌دهنده یادآوری می‌شود", "اگر در مهلت انجام نشد، به «معاون شعبه» سپرده می‌شود"],
      condition: "مبلغ وام بیش از ۵۰۰ میلیون ریال",
      said: "برای مبالغ بالا رئیس شعبه هم تأیید کند",
    },
    { id: "s2", nodeId: "Activity_s2", name: "پرداخت", kind: "task", kindLabel: "کار", actor: "آقای محمدی", actorResolved: false, editable: [], required: [], readOnly: [], hidden: [] },
  ],
  issues: [{ severity: "warning", message: "کسی این سمت را ندارد: «بازرس»", ref: "s1" }, { severity: "info", message: "مبلغ به ریال خوانده شد." }],
  questions: [],
  similarProcesses: [{ id: "p9", key: "qarz-loan", name: "درخواست وام قرض‌الحسنه", score: 0.82, canReplaceDraft: true }],
  reuse: { existingForms: 1, newForms: 1, reusedFields: 1, newFields: 1 },
  ...extra,
});

const detail = (extra: Partial<CompositionDetail> = {}): CompositionDetail => ({
  id: "c1", status: "ready", stage: "done", stageLabel: "پایان", workspaceId: "w1", name: "درخواست وام", description: "متقاضی فرم را پر می‌کند و رئیس شعبه تأیید می‌کند.",
  aiUsed: true, notes: [], error: null, preview: preview(), processId: null, formIds: [], createdAt: "2026-12-20T08:00:00Z", updatedAt: "2026-12-20T08:01:00Z",
  stages: [
    { key: "gather", label: "آماده‌سازی", state: "done" },
    { key: "structure", label: "طراحی مراحل و مسئولان", state: "done" },
    { key: "forms", label: "طراحی فرم‌ها و فیلدها", state: "done" },
    { key: "compile", label: "ساخت و بررسی فرایند", state: "done" },
    { key: "repair", label: "اصلاح خودکار", state: "skipped" },
    { key: "review", label: "بازبینی نهایی", state: "done" },
  ],
  ...extra,
});

const routes = [
  { path: "/processes/compose", element: <ComposePage /> },
  { path: "/processes/compose/:id", element: <CompositionPage /> },
  { path: "/processes/:id/design", element: <p>طراح</p> },
  { path: "/processes", element: <ProcessList /> },
];

const tab = (div: HTMLElement, label: string) => [...div.querySelectorAll<HTMLElement>(".ant-tabs-tab")].find((t) => t.textContent?.startsWith(label))!;

describe("the description page", () => {
  it("offers only workspaces where both processes and forms may be designed, and posts the description", async () => {
    const calls = fakeApi({
      "GET /workspaces": () => [workspace("w1", "اعتبارات", ["design_process", "manage_lists"]), workspace("w2", "فقط فرایند", ["design_process"])],
      "GET /processes/composer": () => [{ id: "old", name: "مرخصی", status: "committed", createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z" }],
      "POST /processes/composer": () => ({ id: "c7" }),
      "GET /processes/composer/c7": () => detail({ id: "c7", status: "queued", preview: null }),
    });
    const page = await renderRoutes(routes, "/processes/compose?workspaceId=w1&name=درخواست وام");
    await waitFor(() => page.div.textContent!.includes("مرخصی"), "the recent list");
    expect(page.div.textContent).toContain("ساخته شد");
    expect(page.div.querySelector<HTMLInputElement>("#name")!.value).toBe("درخواست وام");
    // too short: refused in the page, nothing posted
    await act(async () => typeInto(page.div.querySelector("textarea")!, "کوتاه"));
    await click(button(page.div, "ساختن"));
    await waitFor(() => page.div.textContent!.includes("دست‌کم ۲۰ نویسه"), "the length message");
    expect(calls.some((c) => c.method === "POST")).toBe(false);

    const text = "متقاضی فرم درخواست وام را با مبلغ و کد ملی پر می‌کند و رئیس شعبه تأیید می‌کند.";
    await act(async () => typeInto(page.div.querySelector("textarea")!, text));
    await click(button(page.div, "ساختن"));
    await waitFor(() => page.router.state.location.pathname === "/processes/compose/c7", "the composition page");
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({ workspaceId: "w1", description: text, name: "درخواست وام" });
    await page.unmount();
  });
});

describe("a composition", () => {
  it("while it works shows its stages and can be cancelled", async () => {
    let status: "running" | "cancelled" = "running";
    const calls = fakeApi({
      "GET /processes/composer/c1": () => detail({
        status, stage: "forms", stageLabel: "طراحی فرم‌ها و فیلدها", preview: null,
        stages: detail().stages.map((s) => (s.key === "forms" ? { ...s, state: "running" } : ["compile", "repair", "review"].includes(s.key) ? { ...s, state: "pending" } : s)),
      }),
      "POST /processes/composer/c1/cancel": () => { status = "cancelled"; return { ok: true }; },
    });
    const page = await renderRoutes(routes, "/processes/compose/c1");
    await waitFor(() => page.div.textContent!.includes("در حال طراحی فرم‌ها و فیلدها"), "the stage");
    expect(page.div.querySelectorAll(".ant-steps-item").length).toBe(6);
    await click(button(page.div, "لغو"));
    await waitFor(() => page.div.textContent!.includes("ساخت این فرایند لغو شد."), "cancelled");
    expect(calls.filter((c) => c.method === "POST").map((c) => c.path)).toEqual(["/processes/composer/c1/cancel"]);
    await page.unmount();
  });

  it("asks its questions and sends the chosen options and the person's own words", async () => {
    const questions = [
      { id: "actor:s2", kind: "actor", text: "منظور از «آقای محمدی» کدام شخص است؟", allowText: true, required: true, options: [
        { value: "user:u1", label: "علی محمدی", detail: "رئیس شعبه" }, { value: "user:u2", label: "رضا محمدی", detail: "کارشناس مالی" }] },
      { id: "form:case", kind: "form", text: "فرم «درخواست مرخصی» این فیلدها را ندارد؛ چه کنیم؟", allowText: false, required: true, options: [
        { value: "reuse:leave-request", label: "همان فرم بی این فیلدها" }, { value: "new", label: "فرم تازه" }] },
    ];
    const calls = fakeApi({
      "GET /processes/composer/c1": () => detail({ status: "questions", preview: preview({ questions }) }),
      "POST /processes/composer/c1/answers": () => ({ ok: true }),
    });
    const page = await renderRoutes(routes, "/processes/compose/c1");
    await waitFor(() => page.div.textContent!.includes("کدام شخص است"), "the questions");
    expect(page.div.textContent).toContain("رضا محمدی — کارشناس مالی");
    expect(button(page.div, "ادامه").disabled).toBe(true);
    const radio = (q: string, label: string) =>
      [...page.div.querySelectorAll<HTMLElement>(`[data-question="${q}"] label.ant-radio-wrapper`)].find((l) => l.textContent?.startsWith(label))!;
    await click(radio("actor:s2", "پاسخ دیگر"));
    await act(async () => typeInto(page.div.querySelector<HTMLInputElement>('[data-question="actor:s2"] input[placeholder]')!, "علی محمدی از شعبه ونک"));
    await click(radio("form:case", "فرم تازه"));
    expect(button(page.div, "ادامه").disabled).toBe(false);
    await click(button(page.div, "ادامه"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the answers");
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({
      answers: [{ questionId: "actor:s2", value: "علی محمدی از شعبه ونک" }, { questionId: "form:case", value: "new" }],
    });
    await page.unmount();
  });

  it("previews steps, forms and the review, and creates the process", async () => {
    vi.spyOn(message, "success");
    const calls = fakeApi({
      "GET /processes/composer/c1": () => detail(),
      "POST /processes/composer/c1/commit": () => ({ processId: "p1", formIds: ["f1"], warnings: [] }),
    });
    const page = await renderRoutes(routes, "/processes/compose/c1");
    await waitFor(() => page.div.textContent!.includes("تأیید رئیس شعبه"), "the steps");
    // steps: who, its form and its fields' states, deadline, condition; an unresolved actor is tagged
    expect(page.div.textContent).toContain("سمت رئیس شعبه (نزدیک‌ترین واحد بالای آغازکننده)");
    expect(page.div.textContent).toContain("۲ روز کاری");
    // what happens while it waits and when it is late, beside its deadline
    expect(page.div.textContent).toContain("۱ روز کاری پیش از پایان مهلت به انجام‌دهنده یادآوری می‌شود");
    expect(page.div.textContent).toContain("اگر در مهلت انجام نشد، به «معاون شعبه» سپرده می‌شود");
    expect(page.div.textContent).toContain("مبلغ وام بیش از ۵۰۰ میلیون ریال");
    expect(page.div.textContent).toContain("نامشخص");
    // the person's own words beside the step they became, and nothing where there are none
    expect(page.div.textContent).toContain("از شرح: «برای مبالغ بالا رئیس شعبه هم تأیید کند»");
    expect(page.div.textContent!.split("از شرح:")).toHaveLength(2);
    expect(page.div.textContent).toContain("فقط‌خواندنی");
    // forms: new and existing, a field from an existing form, sensitive
    await click(tab(page.div, "فرم‌ها"));
    await waitFor(() => !!page.div.querySelector('[data-form="case"]'), "the forms");
    expect(page.div.querySelector('[data-form="case"]')!.textContent).toContain("تازه");
    expect(page.div.querySelector('[data-form="f2"]')!.textContent).toContain("موجود");
    expect(page.div.textContent).toContain("از فرم اطلاعات مشتری");
    // what is set on a field stands under its name: its limits, its choices, what is there at first
    const row = (label: string) => [...page.div.querySelectorAll("tr")].find((r) => r.textContent?.startsWith(label))!.textContent;
    expect(row("مبلغ وام")).toContain("حداکثر ۲٬۰۰۰٬۰۰۰٬۰۰۰ ریال");
    expect(row("نوع وام")).toContain("گزینه‌ها: قرض‌الحسنه، ضروری · در آغاز: ضروری");
    expect(page.div.textContent).toContain("حساس");
    // review: the warnings, the similar process
    await click(tab(page.div, "بررسی"));
    await waitFor(() => page.div.textContent!.includes("کسی این سمت را ندارد"), "the review");
    expect(page.div.textContent).toContain("پیش‌نویس تازهٔ «درخواست وام قرض‌الحسنه»");
    await click(tab(page.div, "نمودار"));
    await waitFor(() => !!page.div.querySelector('[data-testid="bpmn"]'), "the diagram");

    await click(button(page.div, "ساخت فرایند و فرم‌ها"));
    await waitFor(() => page.router.state.location.pathname === "/processes/p1/design", "the designer");
    expect(calls.find((c) => c.path.endsWith("/commit"))!.body).toEqual({ target: { mode: "new" } });
    expect(vi.mocked(message.success).mock.calls[0][0]).toBe(COMMITTED_MESSAGE);
    await page.unmount();
  });

  it("writes over a similar process's draft when chosen, and shows a refusal", async () => {
    vi.spyOn(message, "error");
    const calls = fakeApi({
      "GET /processes/composer/c1": () => detail(),
      "POST /processes/composer/c1/commit": () => problem(409, "draft_changed", "پیش‌نویس این فرایند تغییرهای منتشرنشده دارد؛ ابتدا آن‌ها را منتشر کنید یا فرایند تازه‌ای بسازید."),
    });
    const page = await renderRoutes(routes, "/processes/compose/c1");
    await waitFor(() => page.div.textContent!.includes("تأیید رئیس شعبه"), "the preview");
    await click(tab(page.div, "بررسی"));
    await waitFor(() => page.div.textContent!.includes("پیش‌نویس تازهٔ"), "the similar process");
    const option = [...page.div.querySelectorAll<HTMLElement>("label.ant-radio-wrapper")].find((l) => l.textContent?.includes("پیش‌نویس تازهٔ"))!;
    await click(option);
    await click(button(page.div, "ساخت فرایند و فرم‌ها"));
    await waitFor(() => vi.mocked(message.error).mock.calls.length > 0, "the refusal");
    expect(calls.find((c) => c.path.endsWith("/commit"))!.body).toEqual({ target: { mode: "existing", processId: "p9" } });
    expect(vi.mocked(message.error).mock.calls[0][0]).toContain("تغییرهای منتشرنشده");
    expect(page.router.state.location.pathname).toBe("/processes/compose/c1");
    await page.unmount();
  });

  it("cannot be created while it has errors, and takes an instruction", async () => {
    const calls = fakeApi({
      "GET /processes/composer/c1": () => detail({ preview: preview({ issues: [{ severity: "error", message: "شرط «مبلغ» به فیلدی اشاره می‌کند که نیست.", ref: "s1", code: "unknown_field" }] }) }),
      "POST /processes/composer/c1/answers": () => ({ ok: true }),
    });
    const page = await renderRoutes(routes, "/processes/compose/c1");
    await waitFor(() => page.div.textContent!.includes("۱ خطا باید پیش از ساخت برطرف شود"), "the blocked footer");
    expect(button(page.div, "ساخت فرایند و فرم‌ها").disabled).toBe(true);
    await click(button(page.div, "اصلاح با توضیح بیشتر"));
    await waitFor(() => !!document.querySelector(".ant-modal textarea"), "the instruction box");
    await act(async () => typeInto(document.querySelector<HTMLTextAreaElement>(".ant-modal textarea")!, "مرحلهٔ بررسی حقوقی را اضافه کن"));
    await click(button(document.querySelector(".ant-modal")!, "اصلاح"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the instruction");
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({ answers: [], instruction: "مرحلهٔ بررسی حقوقی را اضافه کن" });
    await page.unmount();
  });

  it("failed: says why and tries again; committed: links the designer and the new forms", async () => {
    let status: "failed" | "running" = "failed";
    const calls = fakeApi({
      "GET /processes/composer/c1": () => detail({ status, error: "مدل پاسخ درستی نداد.", preview: null }),
      "POST /processes/composer/c1/retry": () => { status = "running"; return { ok: true }; },
      "GET /processes/composer/c2": () => detail({ id: "c2", status: "committed", processId: "p1", formIds: ["f1"] }),
    });
    const page = await renderRoutes(routes, "/processes/compose/c1");
    await waitFor(() => page.div.textContent!.includes("مدل پاسخ درستی نداد."), "the error");
    await click(button(page.div, "تلاش دوباره"));
    await waitFor(() => calls.some((c) => c.path.endsWith("/retry")), "the retry");
    await page.unmount();

    const done = await renderRoutes(routes, "/processes/compose/c2");
    await waitFor(() => done.div.textContent!.includes(COMMITTED_MESSAGE), "committed");
    const links = [...done.div.querySelectorAll("a")].map((a) => a.getAttribute("href"));
    expect(links).toContain("/processes/p1/design");
    expect(links).toContain("/forms/f1/design");
    expect(done.div.textContent).toContain("فرم «فرم درخواست وام»");
    await done.unmount();
  });

  it("someone else's composition is not found", async () => {
    fakeApi({ "GET /processes/composer/c1": () => problem(404, "not_found", "پیدا نشد.") });
    const page = await renderRoutes(routes, "/processes/compose/c1");
    await waitFor(() => page.div.textContent!.includes("پیدا نشد"), "not found");
    await page.unmount();
  });
});

describe("the create-process dialog", () => {
  it("opens the composer with the workspace and the name, creating nothing", async () => {
    const calls = fakeApi({
      "GET /processes": () => [],
      "GET /workspaces": () => [workspace("w1", "اعتبارات", ["design_process", "manage_lists"])],
      "GET /processes/composer": () => [],
    });
    const page = await renderRoutes(routes, "/processes");
    await waitFor(() => !![...page.div.querySelectorAll("button")].find((b) => b.textContent?.includes("فرایند تازه")), "the create button");
    await click([...page.div.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent?.includes("فرایند تازه"))!);
    await waitFor(() => !!document.querySelector(".ant-modal"), "the dialog");
    const modal = document.querySelector<HTMLElement>(".ant-modal")!;
    const compose = [...modal.querySelectorAll<HTMLElement>("label.ant-radio-wrapper")].find((l) => l.textContent?.startsWith("ساخت کامل با هوش مصنوعی"))!;
    await click(compose);
    await waitFor(() => !modal.querySelector("#key"), "the key field gone");
    await act(async () => typeInto(modal.querySelector<HTMLInputElement>("#name")!, "درخواست وام"));
    await click(button(modal, "ساخت"));
    await waitFor(() => page.router.state.location.pathname === "/processes/compose", "the composer");
    expect(page.router.state.location.search).toBe("?workspaceId=w1&name=%D8%AF%D8%B1%D8%AE%D9%88%D8%A7%D8%B3%D8%AA+%D9%88%D8%A7%D9%85");
    expect(calls.some((c) => c.method === "POST")).toBe(false);
    await page.unmount();
  });
});
