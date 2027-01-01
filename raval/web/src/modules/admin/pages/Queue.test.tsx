// The queue console: pausing a lane on the lanes tab and then saving the queue settings must not send the settings tab's
// older copy of the paused lanes (the server keeps the stored list anyway; the form shows what is stored).
import { act } from "react";
import { message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import QueuePage from "./Queue";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

const LANES = ["engine", "ai", "ingest", "notify", "reports", "system"];
const LANE_DEFAULTS: Record<string, number> = { engine: 10, ai: 60, ingest: 60, notify: 10, reports: 60, system: 120 };

function tab(label: string): HTMLElement {
  const t = [...document.querySelectorAll<HTMLElement>(".ant-tabs-tab-btn")].find((x) => x.textContent?.trim() === label);
  if (!t) throw new Error(`no tab «${label}»`);
  return t;
}

describe("queue console", () => {
  afterEach(async () => {
    // AntD's static toasts have a React root of their own, outside the test's act: closed inside act, React renders that
    // now, while the document exists (left for after the file's last test it ran without a window, an unhandled error)
    await act(async () => { message.destroy(); });
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("saves the queue settings with the lane paused since the settings tab was first opened", async () => {
    const state = { paused: [] as string[], idle: 35 };
    const settings = () => ({ laneConcurrency: {}, pausedLanes: [...state.paused], offPeakStart: "19:00", offPeakEnd: "07:00", idleCpuPercent: state.idle });
    const calls = fakeApi({
      "GET /admin/queue/stats": () => ({
        counts: [], lastHour: [],
        lanes: LANES.map((lane) => ({ lane, concurrency: 1, running: 0, paused: state.paused.includes(lane), throttled: false })),
      }),
      "POST /admin/queue/lanes/ingest/pause": () => {
        state.paused = [...state.paused, "ingest"];
        return { ok: true };
      },
      "GET /admin/settings/queue": () => settings(),
      "PUT /admin/settings/queue": (body) => {
        state.idle = body.idleCpuPercent;
        return settings();
      },
      "GET /admin/queue/limits": () => ({ lanes: LANES.map((lane) => ({ lane, defaultMinutes: LANE_DEFAULTS[lane], minutes: null })), kinds: [] }),
    });
    const reads = () => calls.filter((c) => c.method === "GET" && c.path === "/admin/settings/queue").length;
    const page = await renderRoutes([{ path: "/admin/queue", element: <QueuePage /> }], "/admin/queue?tab=settings");
    await waitFor(() => !!page.div.querySelector<HTMLInputElement>("input#idleCpuPercent"), "the settings form");
    expect(reads()).toBe(1);

    // pause ingest on the lanes tab
    await click(tab("خطوط و آمار"));
    await waitFor(() => !!page.div.querySelector('tr[data-row-key="ingest"]'), "the lanes");
    await click(button(page.div.querySelector('tr[data-row-key="ingest"]')!, "توقف"));
    await waitFor(() => !!document.querySelector(".ant-popconfirm-buttons .ant-btn-primary"), "the confirmation");
    await click(document.querySelector<HTMLElement>(".ant-popconfirm-buttons .ant-btn-primary")!);
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/admin/queue/lanes/ingest/pause"), "the pause");

    // back on the settings tab the form reads the section again, and a save sends the lane as paused
    await click(tab("تنظیمات صف"));
    await waitFor(() => reads() === 2, "the settings read again");
    await waitFor(() => page.client.getQueryData<any>(["settings", "queue"])?.pausedLanes?.length === 1, "the new copy");
    // the cache tells its readers on the next tick: let the form render with the new copy
    await act(async () => { await new Promise((r) => setTimeout(r, 30)); });
    await waitFor(() => !!page.div.querySelector<HTMLInputElement>("input#idleCpuPercent"), "the settings form");
    typeInto(page.div.querySelector<HTMLInputElement>("input#idleCpuPercent")!, "50");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.body.idleCpuPercent).toBe(50);
    expect(put.body.pausedLanes).toEqual(["ingest"]);
    await page.unmount();
  });

  it("sets the time limits of a kind and of a lane and keeps those of kinds it does not list", async () => {
    const stored = {
      laneConcurrency: {}, pausedLanes: [], offPeakStart: "19:00", offPeakEnd: "07:00", idleCpuPercent: 35,
      // a module no longer installed left a limit for its kind
      timeLimitMinutes: { reports: 45, "old.kind": 30 } as Record<string, number>,
    };
    let limitReads = 0;
    const calls = fakeApi({
      "GET /admin/queue/stats": () => ({ counts: [], lastHour: [], lanes: [] }),
      "GET /admin/settings/queue": () => ({ ...stored }),
      "PUT /admin/settings/queue": (body) => {
        stored.timeLimitMinutes = body.timeLimitMinutes;
        return { ...stored };
      },
      "GET /admin/queue/limits": () => {
        limitReads++;
        const own = stored.timeLimitMinutes;
        return {
          lanes: LANES.map((lane) => ({ lane, defaultMinutes: LANE_DEFAULTS[lane], minutes: own[lane] ?? null })),
          kinds: [
            { kind: "admin.backup", lane: "system", handlerMinutes: 720, minutes: own["admin.backup"] ?? 720, source: own["admin.backup"] ? "kind" : "handler" },
            { kind: "report.render", lane: "reports", handlerMinutes: null, minutes: own.reports ?? 60, source: own.reports ? "lane" : "default" },
          ],
        };
      },
    });
    const page = await renderRoutes([{ path: "/admin/queue", element: <QueuePage /> }], "/admin/queue?tab=settings");
    const backup = () => page.div.querySelector<HTMLInputElement>('input[aria-label="مهلت admin.backup"]');
    const row = (kind: string) => page.div.querySelector(`tr[data-row-key="${kind}"]`)?.textContent ?? "";
    await waitFor(() => !!backup() && !!page.div.querySelector("input#timeLimitMinutes_reports"), "the limits");
    const reports = page.div.querySelector<HTMLInputElement>("input#timeLimitMinutes_reports")!;
    expect(reports.value).toBe("45");
    // an empty box says what applies without it
    expect(page.div.querySelector<HTMLInputElement>("input#timeLimitMinutes_system")!.placeholder).toBe("۱۲۰");
    expect(backup()!.value).toBe("");
    expect(backup()!.placeholder).toBe("۷۲۰");
    expect(row("admin.backup")).toContain("پیش‌فرض همین نوع");
    expect(row("report.render")).toContain("تنظیم خط");

    typeInto(backup()!, "1440");
    typeInto(reports, "");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    expect(calls.find((c) => c.method === "PUT")!.body.timeLimitMinutes).toEqual({ "old.kind": 30, "admin.backup": 1440 });
    // the table shows the limits as they apply now
    await waitFor(() => limitReads === 2, "the limits read again");
    await waitFor(() => row("admin.backup").includes("تنظیم همین نوع"), "the kind's own limit");
    expect(row("report.render")).toContain("پیش‌فرض خط");
    await page.unmount();
  });

  it("says what the web edition's own limit decides", async () => {
    const answer = (longestMinutes: number | null) => ({
      longestMinutes,
      lanes: LANES.map((lane) => ({ lane, defaultMinutes: LANE_DEFAULTS[lane], minutes: null })),
      kinds: [{ kind: "docs.ingest", lane: "ingest", handlerMinutes: null, minutes: longestMinutes ?? 60, source: longestMinutes ? "edition" : "default" }],
    });
    for (const longest of [3, null]) {
      fakeApi({
        "GET /admin/queue/stats": () => ({ counts: [], lastHour: [], lanes: [] }),
        "GET /admin/settings/queue": () => ({ laneConcurrency: {}, pausedLanes: [], offPeakStart: "19:00", offPeakEnd: "07:00", idleCpuPercent: 35, timeLimitMinutes: {} }),
        "GET /admin/queue/limits": () => answer(longest),
      });
      const page = await renderRoutes([{ path: "/admin/queue", element: <QueuePage /> }], "/admin/queue?tab=settings");
      const row = () => page.div.querySelector('tr[data-row-key="docs.ingest"]')?.textContent ?? "";
      await waitFor(() => row() !== "", "the limits");
      expect(row()).toContain(longest ? "۳ دقیقه سقف نسخهٔ وب" : "۶۰ دقیقه پیش‌فرض خط");
      expect(page.div.textContent!.includes("در نسخهٔ وب هیچ اجرایی بیش از ۳ دقیقه نیست")).toBe(!!longest);
      await page.unmount();
    }
  });

  it("shows the hardware's backlog caps in empty boxes and saves an emptied box as the hardware's", async () => {
    const stored = {
      laneConcurrency: {}, pausedLanes: [], offPeakStart: "19:00", offPeakEnd: "07:00", idleCpuPercent: 35, timeLimitMinutes: {},
      maxQueuedPerOwner: 0, maxQueuedPerLane: 5000,
    };
    const calls = fakeApi({
      "GET /admin/queue/stats": () => ({ counts: [], lastHour: [], lanes: [] }),
      "GET /admin/settings/queue": () => ({ ...stored }),
      "PUT /admin/settings/queue": (body) => ({ ...stored, ...body }),
      "GET /admin/queue/limits": () => ({
        backlog: { perOwner: 2000, perLane: 5000, defaultPerOwner: 2000, defaultPerLane: 20000 },
        lanes: LANES.map((lane) => ({ lane, defaultMinutes: LANE_DEFAULTS[lane], minutes: null })), kinds: [],
      }),
    });
    const page = await renderRoutes([{ path: "/admin/queue", element: <QueuePage /> }], "/admin/queue?tab=settings");
    const owner = () => page.div.querySelector<HTMLInputElement>("input#maxQueuedPerOwner");
    const lane = () => page.div.querySelector<HTMLInputElement>("input#maxQueuedPerLane");
    await waitFor(() => !!owner() && owner()!.placeholder === "۲٬۰۰۰", "the caps");
    // 0 is the hardware's: an empty box that shows it; a cap of its own shows in its box
    expect(owner()!.value).toBe("");
    expect(lane()!.value).toBe("5000");
    expect(lane()!.placeholder).toBe("۲۰٬۰۰۰");

    typeInto(owner()!, "300");
    typeInto(lane()!, "");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!.body;
    expect([put.maxQueuedPerOwner, put.maxQueuedPerLane]).toEqual([300, 0]);
    await page.unmount();
  });
});

// The dead-letter tab: failed and dead jobs grouped by kind and error, run again or discarded by group or by the filter,
// and a job's data (the server hides its secrets) in a dialog.
describe("dead letters", () => {
  beforeEach(() => {
    for (const kind of ["success", "error"] as const) vi.spyOn(message, kind).mockImplementation((() => Promise.resolve(true)) as any);
  });
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });
  const said = () => vi.mocked(message.success).mock.calls.map((c) => String(c[0]));

  const SMTP = "SMTP # for message …: try again in # s";
  const groups = () => ({
    failed: 1, dead: 3,
    groups: [
      { lane: "notify", kind: "notify.deliver", status: "dead", error: SMTP, count: 3, firstAt: "2026-12-01T08:00:00Z", lastAt: "2026-12-01T09:00:00Z", sampleError: "SMTP 451 for message 0198: try again in 15 s" },
      { lane: "ingest", kind: "docs.ingest", status: "failed", error: "فایل # خراب است.", count: 1, firstAt: "2026-12-01T07:00:00Z", lastAt: "2026-12-01T07:00:00Z", sampleError: "فایل ۱۲ خراب است." },
    ],
  });
  const row = (root: ParentNode, text: string) => {
    const r = [...root.querySelectorAll<HTMLElement>("tr.ant-table-row")].find((x) => x.textContent?.includes(text));
    if (!r) throw new Error(`no row with «${text}»`);
    return r;
  };
  const confirm = async () => {
    await waitFor(() => !!document.querySelector(".ant-popconfirm-buttons .ant-btn-primary"), "the confirmation");
    await click(document.querySelector<HTMLElement>(".ant-popconfirm-buttons .ant-btn-primary")!);
  };

  it("lists the groups with their counts and runs one group again", async () => {
    const calls = fakeApi({
      "GET /admin/queue/dead-letters": () => groups(),
      "POST /admin/queue/dead-letters/retry": () => ({ matched: 3, retried: 2, skipped: 1 }),
    });
    const page = await renderRoutes([{ path: "/admin/queue", element: <QueuePage /> }], "/admin/queue?tab=dead");
    await waitFor(() => !!page.div.textContent?.includes("notify.deliver"), "the groups");
    expect(page.div.textContent).toContain("۱ کار ناموفق و ۳ کار متوقف پس از تلاش‌ها");
    const smtp = row(page.div, "notify.deliver");
    expect(smtp.textContent).toContain("try again in 15 s");
    expect(smtp.textContent).toContain("۳");
    expect(row(page.div, "docs.ingest").textContent).toContain("فایل ۱۲ خراب است.");

    await click(button(smtp, "اجرای دوباره"));
    await confirm();
    await waitFor(() => calls.some((c) => c.method === "POST"), "the retry");
    const post = calls.find((c) => c.method === "POST")!;
    expect(post.path).toBe("/admin/queue/dead-letters/retry");
    expect(post.body).toEqual({ lane: "notify", kind: "notify.deliver", status: "dead", error: SMTP });
    await waitFor(() => said().length > 0, "the result");
    expect(said()).toEqual(["۲ کار دوباره در صف قرار گرفت. ۱ کار اجرا نشد چون همان کار هم‌اکنون در صف است."]);
    expect(message.error).not.toHaveBeenCalled();
    // the view is read again
    await waitFor(() => calls.filter((c) => c.method === "GET" && c.path === "/admin/queue/dead-letters").length >= 2, "the view read again");
    await page.unmount();
  });

  it("discards what the filter shows", async () => {
    let answer!: () => void;
    const filtered = new Promise<void>((r) => { answer = r; });
    const calls = fakeApi({
      "GET /admin/queue/dead-letters": async (_, query) => {
        const all = groups();
        const kind = query.get("kind");
        if (!kind) return all;
        await filtered;
        return { failed: 1, dead: 0, groups: all.groups.filter((g) => g.kind === kind) };
      },
      "POST /admin/queue/dead-letters/discard": () => ({ discarded: 1 }),
    });
    const page = await renderRoutes([{ path: "/admin/queue", element: <QueuePage /> }], "/admin/queue?tab=dead");
    await waitFor(() => !!page.div.textContent?.includes("notify.deliver"), "the groups");
    expect(page.div.textContent).toContain("کنار گذاشتن همه");
    typeInto(page.div.querySelector<HTMLInputElement>(".ant-input-search input")!, "docs.ingest");
    // the search button (the clear icon is a button too)
    await click(page.div.querySelector<HTMLElement>(".ant-input-search-btn")!);
    await waitFor(() => calls.some((c) => c.path === "/admin/queue/dead-letters" && c.query.get("kind") === "docs.ingest"), "the filtered view");
    // while the filter's own view loads, the page neither says there is nothing to see nor acts on the whole of a list
    // whose count belongs to the filter before
    expect(page.div.textContent).toContain("notify.deliver");
    expect(page.div.textContent).not.toContain("کار ناموفقی نیست");
    expect(page.div.textContent).not.toContain("کنار گذاشتن همه");
    expect(page.div.textContent).not.toContain("اجرای دوبارهٔ همه");
    await act(async () => answer());
    await waitFor(() => !page.div.textContent?.includes("notify.deliver"), "the filtered groups");
    expect(page.div.textContent).toContain("۱ کار ناموفق و ۰ کار متوقف پس از تلاش‌ها");

    await click(button(page.div, "کنار گذاشتن همه"));
    await waitFor(() => !!document.body.textContent?.includes("دورهٔ نگهداری"), "what discarding means");
    await confirm();
    await waitFor(() => calls.some((c) => c.method === "POST"), "the discard");
    const post = calls.find((c) => c.method === "POST")!;
    expect(post.path).toBe("/admin/queue/dead-letters/discard");
    expect(post.body).toEqual({ kind: "docs.ingest" });
    await waitFor(() => said().length > 0, "the result");
    expect(said()).toEqual(["۱ کار کنار گذاشته شد."]);
    await page.unmount();
  });

  it("shows the jobs of a group and a job's data as the server sends it", async () => {
    const calls = fakeApi({
      "GET /admin/queue/dead-letters": () => groups(),
      "GET /admin/queue/dead-letters/jobs": () => ({
        items: [{ id: "0198a0b1-0000-7000-8000-000000000001", lane: "notify", kind: "notify.deliver", status: "dead", attempts: 4, maxAttempts: 4,
          lastError: "SMTP 451 for message 0198: try again in 15 s", createdAt: "2026-12-01T08:55:00Z", finishedAt: "2026-12-01T09:00:00Z" }],
        total: 1, page: 1, pageSize: 10,
      }),
      "GET /admin/queue/jobs/0198a0b1-0000-7000-8000-000000000001": () => ({
        id: "0198a0b1-0000-7000-8000-000000000001", lane: "notify", kind: "notify.deliver", status: "dead", attempts: 4, maxAttempts: 4,
        lastError: "SMTP 451 for message 0198: try again in 15 s", createdAt: "2026-12-01T08:55:00Z", finishedAt: "2026-12-01T09:00:00Z",
        payload: { notificationId: "0198a0b1-0000-7000-8000-0000000000aa", recipient: "••••••" }, result: null, progress: null,
      }),
    });
    const page = await renderRoutes([{ path: "/admin/queue", element: <QueuePage /> }], "/admin/queue?tab=dead");
    await waitFor(() => !!page.div.textContent?.includes("notify.deliver"), "the groups");
    await click(row(page.div, "notify.deliver").querySelector<HTMLElement>(".ant-table-row-expand-icon")!);
    await waitFor(() => calls.some((c) => c.path === "/admin/queue/dead-letters/jobs"), "the group's jobs");
    const jobs = calls.find((c) => c.path === "/admin/queue/dead-letters/jobs")!;
    expect([jobs.query.get("lane"), jobs.query.get("kind"), jobs.query.get("status"), jobs.query.get("error")]).toEqual(["notify", "notify.deliver", "dead", SMTP]);
    await waitFor(() => [...page.div.querySelectorAll("button")].some((b) => b.textContent?.trim() === "داده‌ها"), "the jobs");

    await click(button(page.div, "داده‌ها"));
    await waitFor(() => !!document.querySelector(".ant-modal")?.textContent?.includes("notificationId"), "the job's data");
    const dialog = document.querySelector(".ant-modal")!.textContent!;
    expect(dialog).toContain("••••••");
    expect(dialog).toContain("مقدار داده‌های کسب‌وکار، گذرواژه‌ها و کلیدها پوشانده شده‌اند");
    expect(dialog).toContain("۴/۴");
    await page.unmount();
  });
});
