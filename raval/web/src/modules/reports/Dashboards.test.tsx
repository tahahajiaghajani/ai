// The dashboard page: its period «همهٔ زمان‌ها», a widget that does not run, the file of a scheduled delivery, and the
// «افزودن بخش» dialog.
// Run: npx vitest run src/modules/reports
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import { DashboardPage, runTimeRange } from "./Dashboards";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const dashboard = () => ({
  id: "d1", workspaceId: "w1", securableId: "s1", title: "داشبورد تسهیلات", kind: "dashboard", layout: [],
  filters: [{ type: "time", value: { preset: "this_year" } }, { field: "@unit", op: "eq", label: "واحد" }],
  settings: {}, updatedAt: "2026-11-20T08:00:00Z", reports: [], permissions: ["view_reports", "manage_reports"],
});

// without motion: jsdom never ends AntD's closing animation, and a dialog destroys its content only after it
const routes = [{
  path: "/dashboards/:id",
  element: <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}><DashboardPage /></ConfigProvider>,
}];

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

const selectWith = (root: ParentNode, text: string) => [...root.querySelectorAll(".ant-select")].find((s) => s.textContent!.includes(text))!;

describe("a dashboard's period", () => {
  it("«همهٔ زمان‌ها» is sent as such, so the stored «امسال» no longer applies", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => ({ id: "d1", widgets: [] }),
    });
    const runs = () => calls.filter((c) => c.method === "POST" && c.path === "/dashboards/d1/run");
    const page = await renderRoutes(routes, "/dashboards/d1");
    await waitFor(() => runs().length > 0, "the first run");
    expect(runs()[0].body.timeRange).toEqual({ preset: "this_year" });

    await pick(selectWith(page.div, "امسال"), "همهٔ زمان‌ها");
    await waitFor(() => runs().length > 1, "the run for «همهٔ زمان‌ها»");
    expect(runs().at(-1)!.body.timeRange).toEqual({ preset: "all" });
    expect(selectWith(page.div, "همهٔ زمان‌ها")).toBeTruthy();
    await page.unmount();
  });

  it("is «all» for a dashboard without a stored range", () => {
    expect(runTimeRange(null)).toEqual({ preset: "all" });
    expect(runTimeRange({ preset: "last_month" })).toEqual({ preset: "last_month" });
  });

  it("and its unit make the Excel file too: «اکسل» exports what the viewer sees", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => ({ id: "d1", widgets: [], canExport: true }),
    });
    // the file answer (a blob with its name), behind the fake JSON api
    const json = globalThis.fetch;
    const exports: { method: string; body: any }[] = [];
    vi.stubGlobal("fetch", async (input: string, init?: RequestInit) => {
      if (!new URL(input, "http://raval.test").pathname.endsWith("/dashboards/d1/export")) return json(input, init);
      exports.push({ method: init?.method ?? "GET", body: typeof init?.body === "string" ? JSON.parse(init.body) : undefined });
      return {
        ok: true, status: 200, blob: async () => new Blob(["xlsx"]),
        headers: new Headers({ "Content-Disposition": "attachment; filename*=UTF-8''%D8%AF%D8%A7%D8%B4%D8%A8%D9%88%D8%B1%D8%AF.xlsx" }),
      };
    });
    // jsdom has no object URLs: stand-ins, left in place (the saved file's URL is revoked later, on a timer)
    Object.assign(URL, { createObjectURL: () => "blob:dashboard", revokeObjectURL: () => {} });
    const saved: string[] = [];
    const anchorClick = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) { saved.push(this.download); });
    const runs = () => calls.filter((c) => c.method === "POST" && c.path === "/dashboards/d1/run");
    const page = await renderRoutes(routes, "/dashboards/d1");
    // «اکسل» is offered once the run says the dashboard may be exported
    await waitFor(() => runs().length > 0 && [...page.div.querySelectorAll("button")].some((b) => b.textContent?.trim() === "اکسل"), "the first run");

    // nothing chosen: the stored «امسال», as the dashboard shows it
    await click(button(page.div, "اکسل"));
    await waitFor(() => exports.length === 1, "the first export");
    expect(exports[0]).toEqual({ method: "POST", body: runs().at(-1)!.body });
    expect(exports[0].body.timeRange).toEqual({ preset: "this_year" });

    // «همهٔ زمان‌ها» chosen: the file is made for it, not for the stored range
    await pick(selectWith(page.div, "امسال"), "همهٔ زمان‌ها");
    await waitFor(() => runs().length > 1, "the run for «همهٔ زمان‌ها»");
    await click(button(page.div, "اکسل"));
    await waitFor(() => exports.length === 2, "the second export");
    expect(exports[1]).toEqual({ method: "POST", body: runs().at(-1)!.body });
    expect(exports[1].body.timeRange).toEqual({ preset: "all" });
    expect(saved).toEqual(["داشبورد.xlsx", "داشبورد.xlsx"]);
    anchorClick.mockRestore();
    await page.unmount();
  });
});

describe("a widget that does not run", () => {
  it("is a warning when it is broken for everyone: its report deleted or its form gone", async () => {
    fakeApi({
      "GET /dashboards/d1": () => ({
        ...dashboard(),
        layout: [
          { id: "w1", type: "report", reportId: "r1", title: "ریسک‌های باز", span: 12 },
          { id: "w2", type: "kpi", reportId: "r2", title: "صورتحساب‌های تأییدشده", span: 12 },
        ],
      }),
      "POST /dashboards/d1/run": () => ({
        id: "d1", widgets: [
          { id: "w1", ok: false, error: "گزارش این ابزارک حذف شده است؛ گزارش دیگری برایش برگزینید یا آن را از داشبورد بردارید.", status: 410, code: "widget_broken" },
          { id: "w2", ok: false, error: "دادهٔ گزارش این ابزارک دیگر نیست: فرم آن حذف یا از انتشار خارج شده یا ساخته نشده است.", status: 410, code: "widget_broken" },
        ],
      }),
    });
    const page = await renderRoutes(routes, "/dashboards/d1");
    const card = (title: string) =>
      [...page.div.querySelectorAll<HTMLElement>(".rpt-widget")].find((c) => c.querySelector(".ant-card-head")?.textContent === title);
    await waitFor(() => !!card("ریسک‌های باز")?.querySelector(".ant-alert") && !!card("صورتحساب‌های تأییدشده")?.querySelector(".ant-alert"), "the warnings");
    expect(card("ریسک‌های باز")!.querySelector(".ant-alert-warning")!.textContent).toContain("گزارش این ابزارک حذف شده است");
    expect(card("صورتحساب‌های تأییدشده")!.querySelector(".ant-alert-warning")!.textContent).toContain("فرم آن حذف یا از انتشار خارج شده");
    expect(page.div.textContent).not.toContain("دادهٔ این ابزارک برای شما در دسترس نیست");
    await page.unmount();
  });

  it("is a quiet note when the viewer may not read its report or its data; any other error still shows as one", async () => {
    fakeApi({
      "GET /dashboards/d1": () => ({
        ...dashboard(),
        layout: [
          { id: "w1", type: "report", reportId: "r1", title: "ریسک‌های باز", span: 12 },
          { id: "w2", type: "kpi", reportId: "r2", title: "صورتحساب‌های تأییدشده", span: 12 },
          { id: "w3", type: "report", reportId: "r3", title: "پرونده‌ها", span: 24 },
        ],
      }),
      // the server's answers: data the viewer may not read (404), a report they may not read (403), a report that is wrong
      "POST /dashboards/d1/run": () => ({
        id: "d1", widgets: [
          { id: "w1", ok: false, error: "منبع دادهٔ گزارش پیدا نشد.", status: 404 },
          { id: "w2", ok: false, error: "به این گزارش دسترسی ندارید.", status: 403 },
          { id: "w3", ok: false, error: "فیلد «مبلغ» در این منبع داده نیست.", status: 400 },
        ],
      }),
    });
    const page = await renderRoutes(routes, "/dashboards/d1");
    const card = (title: string) =>
      [...page.div.querySelectorAll<HTMLElement>(".rpt-widget")].find((c) => c.querySelector(".ant-card-head")?.textContent === title);
    await waitFor(() => !!card("پرونده‌ها")?.querySelector(".ant-alert"), "the widgets' answers");

    for (const title of ["ریسک‌های باز", "صورتحساب‌های تأییدشده"]) {
      const quiet = card(title)!;
      expect(quiet.querySelector(".ant-card-body")!.textContent).toBe("دادهٔ این ابزارک برای شما در دسترس نیست");
      // neutral: secondary text, no alert and none of the error's colours
      expect(quiet.querySelector(".ant-typography-secondary")).not.toBeNull();
      expect(quiet.querySelector(".ant-alert, .ant-typography-danger, .ant-typography-warning")).toBeNull();
    }
    const broken = card("پرونده‌ها")!;
    expect(broken.querySelector(".ant-alert-warning")!.textContent).toBe("فیلد «مبلغ» در این منبع داده نیست.");
    expect(broken.textContent).not.toContain("دادهٔ این ابزارک");
    await page.unmount();
  });
});

describe("a scheduled delivery's link", () => {
  it("offers the delivered file (Excel or PDF) on the dashboard, as on a report", async () => {
    fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => ({ id: "d1", widgets: [] }),
    });
    const page = await renderRoutes(routes, "/dashboards/d1?file=b1");
    await waitFor(() => page.div.textContent!.includes("فایل ارسال‌شده برای شما آماده است."), "the delivered file");
    const link = page.div.querySelector<HTMLAnchorElement>('a[href="/api/files/b1?download=true"]');
    expect(link?.textContent).toBe("دریافت");
    await page.unmount();
  });
});

describe("«افزودن بخش»", () => {
  it("starts empty every time: a widget without a title does not take the previous one's", async () => {
    const calls = fakeApi({
      "GET /dashboards/d1": () => dashboard(),
      "POST /dashboards/d1/run": () => ({ id: "d1", widgets: [] }),
      "GET /reports": () => [
        { id: "r1", title: "میانگین مبلغ ۳۰ روز اخیر", securableId: "x1", source: "manual", updatedAt: "2026-11-20T08:00:00Z", permissions: [] },
        { id: "r2", title: "سهم انواع وام از مبلغ", securableId: "x2", source: "manual", updatedAt: "2026-11-20T08:00:00Z", permissions: [] },
      ],
      "PUT /dashboards/d1": () => ({ ok: true }),
    });
    const page = await renderRoutes(routes, "/dashboards/d1?edit=1");
    await waitFor(() => !!page.div.querySelector("button") && page.div.textContent!.includes("افزودن بخش"), "the editor");
    // the dialog's form, while it is shown (a closed dialog keeps no content: destroyOnHidden)
    const dialog = () => document.querySelector<HTMLElement>(".ant-modal .ant-form");

    const add = async (report: string, title?: string) => {
      await click(button(page.div, "افزودن بخش"));
      await waitFor(() => !!dialog(), "the dialog");
      const titleInput = dialog()!.querySelector<HTMLInputElement>("input#title")!;
      expect(titleInput.value).toBe(""); // nothing left from the widget added before
      const reportSelect = [...dialog()!.querySelectorAll(".ant-form-item")]
        .find((item) => item.querySelector("label")?.textContent === "گزارش")!.querySelector(".ant-select")!;
      expect(reportSelect.textContent).not.toContain("میانگین");
      await pick(reportSelect, report);
      if (title) await act(async () => typeInto(titleInput, title));
      await click(button(dialog()!, "افزودن"));
      await waitFor(() => !dialog(), "the dialog closing");
    };
    await add("میانگین مبلغ ۳۰ روز اخیر", "میانگین مبلغ");
    await add("سهم انواع وام از مبلغ");

    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const layout = calls.find((c) => c.method === "PUT")!.body.layout;
    expect(layout.map((w: any) => [w.reportId, w.title])).toEqual([["r1", "میانگین مبلغ"], ["r2", null]]);
    await page.unmount();
  });
});
