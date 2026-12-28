// «خطاها»: the incidents of the cases a person monitors — filters, bulk retry and cancel with a result each — and the
// case list's incident filter. Run: npx vitest run src/modules/process/incidents.test.tsx
import { act, type ReactNode } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ConfigProvider } from "antd";
import type { IncidentItem, IncidentList } from "./api";
import { CasesPage } from "./CasesPage";
import { IncidentsPage } from "./IncidentsPage";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor, type ApiCall } from "./testing";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

// without motion: jsdom never ends AntD's closing animation
const still = (el: ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;
const routes = [
  { path: "/cases/incidents", element: still(<IncidentsPage />) },
  { path: "/cases", element: still(<CasesPage />) },
  { path: "/instances/:id", element: <p>صفحهٔ پرونده</p> },
];

const incident = (extra: Partial<IncidentItem>): IncidentItem => ({
  id: "x1", instanceId: "i1", nodeId: "inquiry", nodeName: "استعلام ثبت احوال", kind: "connector", error: "سامانهٔ استعلام پاسخ نداد",
  attempts: 1, createdAt: "2026-12-05T06:00:00Z", number: "1405-00012", instanceStatus: "active", processId: "p1", processName: "افتتاح حساب",
  canManage: true, ...extra,
});
const facets: IncidentList["facets"] = {
  processes: [{ id: "p1", name: "افتتاح حساب", count: 2 }, { id: "p2", name: "تسهیلات", count: 1 }],
  nodes: [{ nodeId: "inquiry", nodeName: "استعلام ثبت احوال", count: 2 }],
  kinds: [{ kind: "connector", count: 2 }, { kind: "expression", count: 1 }],
};
const listOf = (items: IncidentItem[]): IncidentList => ({ items, total: items.length, page: 1, pageSize: 30, facets });

/** Opens an AntD select (mousedown, as a pointer does) and clicks the option that reads so. */
async function pick(select: Element, text: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.textContent!.includes(text));
  await waitFor(() => !!option(), `the option «${text}»`);
  await click(option()!);
}
const selectNamed = (root: ParentNode, label: string) =>
  [...root.querySelectorAll(".ant-select")].find((s) => s.querySelector(`[aria-label='${label}']`) || s.getAttribute("aria-label") === label)!;
const lists = (calls: ApiCall[]) => calls.filter((c) => c.method === "GET" && c.path === "/incidents");
const dialog = (title: string) =>
  [...document.querySelectorAll<HTMLElement>(".ant-modal")].find((m) =>
    m.querySelector(".ant-modal-title")?.textContent === title && (m.closest(".ant-modal-wrap") as HTMLElement | null)?.style.display !== "none");

describe("«خطاها»", () => {
  it("lists the incidents with their case, step, kind and error, and asks the server for the chosen filters", async () => {
    const calls = fakeApi({
      "GET /incidents": () => listOf([incident({}), incident({ id: "x2", instanceId: "i2", number: "1405-00013", kind: "expression", error: "متغیر amount تعریف نشده است" })]),
    });
    const page = await renderRoutes(routes, "/cases/incidents?process=p1");
    await waitFor(() => page.div.textContent!.includes("1405-00013"), "the rows");
    expect(lists(calls)[0].query.get("processId")).toBe("p1");
    expect(lists(calls)[0].query.get("status")).toBe("open");
    const rows = [...page.div.querySelectorAll("tbody tr.ant-table-row")];
    expect(rows[0].textContent).toContain("استعلام ثبت احوال");
    expect(rows[0].textContent).toContain("اتصال به سامانه");
    expect(rows[0].textContent).toContain("سامانهٔ استعلام پاسخ نداد");
    expect(rows[1].textContent).toContain("عبارت");

    await pick(selectNamed(page.div, "مرحله"), "استعلام ثبت احوال");
    await waitFor(() => lists(calls).some((c) => c.query.get("nodeId") === "inquiry"), "the step filter");
    await pick(selectNamed(page.div, "نوع خطا"), "اتصال به سامانه");
    await waitFor(() => lists(calls).some((c) => c.query.get("kind") === "connector" && c.query.get("nodeId") === "inquiry"), "the kind filter");
    await pick(selectNamed(page.div, "زمان خطا"), "بیش از یک روز پیش");
    await waitFor(() => lists(calls).some((c) => c.query.get("olderThanHours") === "24"), "the age filter");
    await click([...page.div.querySelectorAll<HTMLElement>(".ant-segmented-item")].find((x) => x.textContent === "رفع‌شده")!);
    await waitFor(() => lists(calls).some((c) => c.query.get("status") === "resolved"), "the resolved incidents");

    // a case opens from its number
    await click(page.div.querySelector<HTMLElement>("tbody tr.ant-table-row a")!);
    await waitFor(() => page.router.state.location.pathname === "/instances/i1", "the case page");
    await page.unmount();
  }, 30_000);

  it("retries the selected incidents and shows what happened to each; what was refused stays selected", async () => {
    const calls = fakeApi({
      "GET /incidents": () => listOf([incident({}), incident({ id: "x2", instanceId: "i2", number: "1405-00013" }), incident({ id: "x3", instanceId: "i3", number: "1405-00014", canManage: false })]),
      "POST /incidents/retry": () => ({
        results: [{ incidentId: "x1", ok: true }, { incidentId: "x2", ok: false, error: "این پرونده بسته شده است.", code: "conflict" }], done: 1, failed: 1,
      }),
    });
    const page = await renderRoutes(routes, "/cases/incidents");
    await waitFor(() => page.div.textContent!.includes("1405-00014"), "the rows");
    const check = (n: string) => [...page.div.querySelectorAll("tbody tr")].find((r) => r.textContent!.includes(n))!.querySelector<HTMLInputElement>("input[type=checkbox]")!;
    // an incident of a case the person may not manage cannot be chosen
    expect(check("1405-00014").disabled).toBe(true);
    await click(check("1405-00012"));
    await click(check("1405-00013"));
    await waitFor(() => page.div.textContent!.includes("۲ خطا انتخاب شده"), "the bulk bar");
    await click(button(page.div, "تلاش دوباره"));
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/incidents/retry"), "the retry");
    expect(calls.find((c) => c.path === "/incidents/retry")!.body).toEqual({ ids: ["x1", "x2"] });
    await waitFor(() => !!dialog("نتیجهٔ تلاش دوباره"), "the results");
    const lines = [...dialog("نتیجهٔ تلاش دوباره")!.querySelectorAll("tbody tr")].map((r) => r.textContent!);
    expect(lines[0]).toContain("1405-00012");
    expect(lines[0]).toContain("انجام شد");
    expect(lines[1]).toContain("این پرونده بسته شده است.");
    await click(button(dialog("نتیجهٔ تلاش دوباره")!, "بستن"));
    await waitFor(() => page.div.textContent!.includes("۱ خطا انتخاب شده"), "the refused one still selected");
    await page.unmount();
  }, 30_000);

  // a person an open step of the case is about manages it no more than its steps: its incidents are others' to retry or cancel
  it("does not offer an incident of a case an open step of which is about the person, and says why", async () => {
    const why = "مرحلهٔ بازی از این پرونده دربارهٔ خودِ شماست؛ تا آن مرحله باز است، پرونده را دیگران مدیریت می‌کنند.";
    fakeApi({
      "GET /incidents": () => ({ ...listOf([incident({}), incident({ id: "x2", instanceId: "i2", number: "1405-00013", canManage: false, subject: true })]), managedByOthers: why }),
    });
    const page = await renderRoutes(routes, "/cases/incidents");
    await waitFor(() => page.div.textContent!.includes("1405-00013"), "the rows");
    const cell = (n: string) => [...page.div.querySelectorAll("tbody tr")].find((r) => r.textContent!.includes(n))!.querySelector<HTMLElement>(".ant-table-selection-column")!;
    expect(cell("1405-00013").querySelector<HTMLInputElement>("input[type=checkbox]")!.disabled).toBe(true);
    expect(cell("1405-00012").querySelector<HTMLInputElement>("input[type=checkbox]")!.disabled).toBe(false);
    const before = new Set(document.querySelectorAll(".ant-tooltip"));
    await act(async () => { cell("1405-00013").querySelector("span")!.dispatchEvent(new MouseEvent("mouseover", { bubbles: true })); });
    await waitFor(() => [...document.querySelectorAll(".ant-tooltip")].some((t) => !before.has(t) && t.textContent!.includes(why)), "why");
    await page.unmount();
  }, 30_000);

  it("cancels the cases of the selected incidents with a reason", async () => {
    const calls = fakeApi({
      "GET /incidents": () => listOf([incident({})]),
      "POST /incidents/cancel": (body) => ({ results: body.ids.map((incidentId: string) => ({ incidentId, ok: true })), done: body.ids.length, failed: 0 }),
    });
    const page = await renderRoutes(routes, "/cases/incidents");
    await waitFor(() => page.div.textContent!.includes("1405-00012"), "the rows");
    await click(page.div.querySelector<HTMLInputElement>("tbody input[type=checkbox]")!);
    await click(button(page.div, "لغو پرونده‌ها"));
    await waitFor(() => !!dialog("لغو پرونده‌ها · ۱ خطا"), "the reason dialog");
    const m = dialog("لغو پرونده‌ها · ۱ خطا")!;
    const ok = m.querySelector<HTMLButtonElement>(".ant-modal-footer .ant-btn-primary")!;
    expect(ok.disabled).toBe(true); // a reason is required
    typeInto(m.querySelector("textarea")!, "سامانهٔ استعلام از کار افتاده است");
    await waitFor(() => !ok.disabled, "the cancel allowed");
    await click(ok);
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/incidents/cancel"), "the cancel");
    expect(calls.find((c) => c.path === "/incidents/cancel")!.body).toEqual({ ids: ["x1"], reason: "سامانهٔ استعلام از کار افتاده است" });
    await waitFor(() => !!dialog("نتیجهٔ لغو پرونده‌ها"), "the results");
    await page.unmount();
  }, 30_000);
});

describe("«پرونده‌ها» and incidents", () => {
  it("filters the cases with an unresolved incident and leads to «خطاها»", async () => {
    const calls = fakeApi({
      "GET /instances": () => ({ items: [], total: 0, page: 1, pageSize: 30 }),
      "GET /processes": () => [],
      "GET /processes/startable": () => [],
      "GET /incidents": () => listOf([]),
    });
    const page = await renderRoutes(routes, "/cases?scope=all");
    await waitFor(() => calls.some((c) => c.path === "/instances"), "the list request");
    expect(calls.filter((c) => c.path === "/instances").at(-1)!.query.get("incidents")).toBeNull();
    const box = [...page.div.querySelectorAll<HTMLElement>("label")].find((l) => l.textContent === "فقط دارای خطا")!.querySelector<HTMLInputElement>("input")!;
    await click(box);
    await waitFor(() => calls.filter((c) => c.path === "/instances").at(-1)!.query.get("incidents") === "true", "the incident filter");
    expect(page.router.state.location.search).toContain("incidents=1");
    await click(button(page.div, "خطاها"));
    await waitFor(() => page.router.state.location.pathname === "/cases/incidents", "the incidents page");
    await page.unmount();
  }, 30_000);
});
