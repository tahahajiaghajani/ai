// «کارهای من» (docs/spec/WORK.md §E): the page and the home widget over GET /api/me/work, and «به من بسپار».
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { useLocation } from "react-router";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import { formatJalali } from "@/lib/jalali";
import { MyWorkPage } from "./MyWorkPage";
import { MyWorkWidget } from "./MyWorkWidget";
import type { WorkAnswer, WorkItem, WorkTab } from "./myWork";

let page: Awaited<ReturnType<typeof renderRoutes>> | null = null;

afterEach(async () => {
  await page?.unmount();
  page = null;
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  document.body.innerHTML = "";
});

function Where() {
  const loc = useLocation();
  return <div data-testid="where">{loc.pathname + loc.search}</div>;
}

const where = () => document.querySelector("[data-testid=where]")!.textContent;
const rows = () => [...document.querySelectorAll(".ant-table-tbody tr.ant-table-row")];
const tabTexts = () => [...document.querySelectorAll("[role=tab]")].map((t) => t.textContent ?? "");
const tab = (label: string) => [...document.querySelectorAll<HTMLElement>("[role=tab]")].find((t) => t.textContent?.startsWith(label))!;
const assignButtons = () => [...document.querySelectorAll("button")].filter((b) => b.textContent?.trim() === "به من بسپار");

const item = (id: string, over: Partial<WorkItem> = {}): WorkItem => ({
  id, formId: "f1", formTitle: "درخواست وام", workspaceName: "اعتبارات", number: `MW-1405-000${id.slice(-1)}`, title: `پروندهٔ ${id}`,
  status: "submitted", statusLabel: "ثبت‌شده", updatedAt: "2026-11-20T08:30:00Z", version: 3, reasons: ["assigned", "watching"],
  link: `/forms/f1/records/${id}`, assign: null, ...over,
});

const counts = { all: 3, owned: 1, assigned: 1, watching: 2, mentioned: 1 };

const lists: Record<WorkTab, WorkItem[]> = {
  all: [
    item("r1"),
    item("r2", { reasons: ["mentioned"], assign: { field: "reviewer", label: "بررسی‌کننده" } }),
    item("r3", { reasons: ["owned", "watching"], title: null, statusLabel: "پیش‌نویس", status: "draft" }),
  ],
  assigned: [item("r1")],
  owned: [item("r3", { reasons: ["owned", "watching"] })],
  watching: [item("r1"), item("r3")],
  mentioned: [item("r2", { reasons: ["mentioned"] })],
};

const answer = (q: URLSearchParams, total?: number): WorkAnswer => {
  const t = (q.get("tab") ?? "all") as WorkTab;
  const size = Number(q.get("pageSize"));
  return { tab: t, page: Number(q.get("page")), pageSize: size, total: total ?? lists[t].length, counts, items: lists[t].slice(0, size) };
};

describe("MyWorkPage", () => {
  const routes = [{ path: "/my-work", element: <><MyWorkPage /><Where /></> }, { path: "*", element: <Where /> }];

  it("lists the person's records with a tab and a count for each reason, and opens a record", async () => {
    const calls = fakeApi({ "GET /me/work": (_b, q) => answer(q) });
    page = await renderRoutes(routes, "/my-work");
    await waitFor(() => rows().length === 3, "the list");
    expect(tabTexts()).toEqual(["همه (۳)", "به من سپرده (۱)", "مالک هستم (۱)", "دنبال می‌کنم (۲)", "از من نام برده‌اند (۱)"]);
    const first = calls.find((c) => c.path === "/me/work")!;
    expect([first.query.get("tab"), first.query.get("page"), first.query.get("pageSize")]).toEqual(["all", "1", "20"]);
    const [r1, r2, r3] = rows();
    expect(r1.textContent).toContain("پروندهٔ r1");
    expect(r1.querySelector(".ltr")?.textContent).toBe("MW-1405-0001");
    expect(r1.textContent).toContain("درخواست وام");
    expect(r1.textContent).toContain("اعتبارات");
    expect(r1.textContent).toContain("ثبت‌شده");
    expect([...r1.querySelectorAll(".ant-tag")].map((t) => t.textContent)).toEqual(["ثبت‌شده", "مسئول", "دنبال می‌کنم"]);
    expect(r1.textContent).toContain(formatJalali("2026-11-20T08:30:00Z", true));
    // nothing to take on r1, «به من بسپار» on r2; a record without a title is named by its number
    expect(r1.querySelector("button")).toBeNull();
    expect(r2.textContent).toContain("به من بسپار");
    expect(r3.querySelector("a")?.textContent).toBe("MW-1405-0003");

    await click(tab("به من سپرده"));
    await waitFor(() => rows().length === 1, "the assigned tab");
    expect(calls.filter((c) => c.path === "/me/work").at(-1)!.query.get("tab")).toBe("assigned");
    expect(where()).toBe("/my-work?tab=assigned");

    await click(rows()[0].querySelector("a")!);
    expect(where()).toBe("/forms/f1/records/r1");
  });

  it("opens on the tab in the address", async () => {
    const calls = fakeApi({ "GET /me/work": (_b, q) => answer(q) });
    page = await renderRoutes(routes, "/my-work?tab=mentioned");
    await waitFor(() => rows().length === 1, "the mentioned tab");
    expect(calls[0].query.get("tab")).toBe("mentioned");
    expect(document.querySelector(".ant-tabs-tab-active")?.textContent).toBe("از من نام برده‌اند (۱)");
  });

  it("takes a record with «به من بسپار» at the version shown, then reads the list again", async () => {
    let taken = false;
    const calls = fakeApi({
      "GET /me/work": (_b, q) => ({
        ...answer(q),
        items: [item("r2", { reasons: taken ? ["assigned", "watching", "mentioned"] : ["mentioned"], assign: taken ? null : { field: "reviewer", label: "بررسی‌کننده" } })],
      }),
      "POST /me/work/assign": (body) => {
        taken = true;
        return { id: body.recordId, readable: true, version: 4, field: "reviewer", label: "بررسی‌کننده", changed: true };
      },
    });
    // antd's messages live in one holder for the whole run: what the page says is read where it is said
    const success = vi.spyOn(message, "success");
    page = await renderRoutes(routes, "/my-work");
    await waitFor(() => assignButtons().length === 1, "the button");
    await click(button(document, "به من بسپار"));
    await waitFor(() => assignButtons().length === 0, "the list read again");
    expect(calls.filter((c) => c.method === "POST").map((c) => [c.path, c.body])).toEqual([
      ["/me/work/assign", { formId: "f1", recordId: "r2", expectedVersion: 3 }],
    ]);
    expect(calls.filter((c) => c.path === "/me/work" && c.method === "GET").length).toBeGreaterThanOrEqual(2);
    expect(success).toHaveBeenCalledWith("در «بررسی‌کننده» گذاشته شدید.");
    expect([...rows()[0].querySelectorAll(".ant-tag")].map((t) => t.textContent)).toContain("مسئول");
  });

  // the record changed after the list was read: the server puts the person where its rules allow now
  it.each([
    ["a field, not the owner", { field: "$owner", label: "مالک" }, { field: "reviewer", label: "بررسی‌کننده" }, "در «بررسی‌کننده» گذاشته شدید."],
    ["another field", { field: "approver", label: "تأییدکننده" }, { field: "reviewer", label: "بررسی‌کننده" }, "در «بررسی‌کننده» گذاشته شدید."],
    ["the owner, not a field", { field: "reviewer", label: "بررسی‌کننده" }, { field: "$owner", label: "مالک" }, "مالک این رکورد شدید."],
  ])("tells what the server did — %s — not what the list offered", async (_case, offered, done, said) => {
    fakeApi({
      "GET /me/work": (_b, q) => ({ ...answer(q), items: [item("r2", { reasons: ["mentioned"], assign: offered })] }),
      "POST /me/work/assign": (body) => ({ id: body.recordId, readable: true, version: 4, ...done, changed: true }),
    });
    const success = vi.spyOn(message, "success");
    page = await renderRoutes(routes, "/my-work");
    await waitFor(() => assignButtons().length === 1, "the button");
    await click(button(document, "به من بسپار"));
    await waitFor(() => success.mock.calls.length > 0, "the toast");
    expect(success.mock.calls).toEqual([[said]]);
  });

  it("says why a record could not be taken, in the server's words, and reads the list again", async () => {
    const conflict = "این رکورد را شخص دیگری در این فاصله تغییر داده است؛ صفحه را دوباره بارگذاری کنید.";
    const seen: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
      const url = new URL(input, "http://raval.test");
      const method = init?.method ?? "GET";
      seen.push(`${method} ${url.pathname}`);
      const reply = (status: number, data: unknown) => ({ ok: status < 400, status, text: async () => JSON.stringify(data) });
      if (method === "POST") return reply(409, { status: 409, code: "version_conflict", title: conflict, extra: { version: 5 } });
      return reply(200, { ...answer(url.searchParams), items: [item("r2", { reasons: ["mentioned"], assign: { field: "reviewer", label: "بررسی‌کننده" } })] });
    }));
    const error = vi.spyOn(message, "error");
    page = await renderRoutes(routes, "/my-work");
    await waitFor(() => assignButtons().length === 1, "the button");
    await click(button(document, "به من بسپار"));
    await waitFor(() => error.mock.calls.length > 0, "the server's message");
    expect(error).toHaveBeenCalledWith(conflict);
    await waitFor(() => seen.filter((s) => s === "GET /api/me/work").length >= 2, "the list read again");
    expect(seen.filter((s) => s.startsWith("POST"))).toEqual(["POST /api/me/work/assign"]);
  });
});

describe("MyWorkWidget", () => {
  const routes = [{ path: "/", element: <><MyWorkWidget /><Where /></> }, { path: "*", element: <Where /> }];
  const titles = () => [...document.querySelectorAll(".ant-list-item-meta-title")].map((t) => t.textContent);

  it("shows the first records of each tab with their counts and leads to the page", async () => {
    const calls = fakeApi({ "GET /me/work": (_b, q) => answer(q, q.get("tab") === "all" ? 8 : undefined) });
    page = await renderRoutes(routes, "/");
    await waitFor(() => titles().length === 3, "the records");
    expect(document.body.textContent).toContain("کارهای من در فرم‌ها");
    expect(tabTexts()).toEqual(["همه ۳", "به من سپرده ۱", "مالک هستم ۱", "دنبال می‌کنم ۲", "از من نام برده‌اند ۱"]);
    expect(calls[0].query.get("pageSize")).toBe("5");
    expect(titles()).toEqual(["پروندهٔ r1", "پروندهٔ r2", "MW-1405-0003"]);
    // more than shown: how many more, as a way to the page
    expect(document.querySelector(".ant-list-footer")?.textContent).toBe("۵ مورد دیگر");
    expect(assignButtons()).toHaveLength(1);

    await click(tab("از من نام برده‌اند"));
    await waitFor(() => titles().length === 1, "the mentioned tab");
    expect(calls.at(-1)!.query.get("tab")).toBe("mentioned");
    expect(document.querySelector(".ant-list-footer")).toBeNull();
    await click(button(document, "همه"));
    expect(where()).toBe("/my-work?tab=mentioned");
  });

  it("opens a record from the list", async () => {
    fakeApi({ "GET /me/work": (_b, q) => answer(q) });
    page = await renderRoutes(routes, "/");
    await waitFor(() => titles().length === 3, "the records");
    await act(async () => { (document.querySelectorAll<HTMLElement>(".ant-list-item")[0]).click(); });
    expect(where()).toBe("/forms/f1/records/r1");
  });
});
