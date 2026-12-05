// The queue console: pausing a lane on the lanes tab and then saving the queue settings must not send the settings tab's
// older copy of the paused lanes (the server keeps the stored list anyway; the form shows what is stored).
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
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
  afterEach(() => {
    // the toast of a save would otherwise outlive the test's document
    message.destroy();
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
});
