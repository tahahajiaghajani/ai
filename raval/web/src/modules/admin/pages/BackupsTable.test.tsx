// The backups' table of «عملیات و پشتیبان» → «پشتیبان‌گیری» (Operations.tsx): at 1440 px its card stands beside the schedule,
// so every column stays on one line, as wide as its values; the file's name takes what is left (cut in the middle, the
// whole name in a tooltip); the actions are icons, as wide as they are; and no expand column waits while nothing failed.
// Run: npx vitest run src/modules/admin/pages/BackupsTable.test.tsx
import { afterEach, describe, expect, it, vi } from "vitest";
import { act } from "react";
import { message } from "antd";
import OperationsPage from "./Operations";
import { bytes } from "../shared";
import { faNum } from "@/lib/persian";
import { click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";

const auth = vi.hoisted(() => ({ codes: new Set<string>(["backups"]), admin: true }));
vi.mock("@/app/auth", () => ({
  useAuth: () => ({
    me: { user: { isSystemAdmin: auth.admin } },
    can: (c: string) => auth.codes.has(c),
    canAny: (cs: string[]) => cs.some((c) => auth.codes.has(c)),
  }),
}));

afterEach(async () => {
  await act(async () => { message.destroy(); });
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const EXPORT = "raval-export-14051004-142322.ravbak";
const NIGHTLY = "raval-14051003-020000.dump";
const GB = 1024 ** 3;

const row = (over: Record<string, unknown>) => ({
  kind: "scheduled", status: "ok", startedAt: "2026-12-24T22:30:00Z", directory: "D:\\RavalData\\backups", sizeBytes: 3.4 * GB,
  blobsCopied: 0, blobsBytes: 0, durationMs: 95_000, error: null, exists: true, ...over,
});

const items = () => [
  row({ id: "e1", kind: "export", startedAt: "2026-12-25T06:45:00Z", fileName: EXPORT, sizeBytes: 9.2 * GB, blobsCopied: 12_345, blobsBytes: 4.3 * GB, durationMs: 400_123 }),
  row({ id: "n1", fileName: NIGHTLY }),
  row({ id: "n2", fileName: "raval.dump", directory: "D:\\RavalData\\backups\\raval-backup-1" }),
  row({ id: "r1", kind: "manual", status: "running", startedAt: "2026-12-25T07:00:00Z", fileName: null, sizeBytes: null, blobsCopied: null, blobsBytes: null, durationMs: null }),
];

function api(list: () => unknown[] = items) {
  return fakeApi({
    "GET /admin/backups": () => ({ folder: "D:\\RavalData\\backups", freeBytes: 1e11, pgDump: "pg_dump", keyId: "k", keyEscrowed: true, items: list() }),
    "GET /admin/settings/backup": () => ({ enabled: true, at: "02:00", keepDays: 14, path: "", maxImportGb: 50 }),
    "GET /admin/backups/restore/last": () => ({ last: null, pending: null }),
    "DELETE /admin/backups/n1": () => ({ ok: true }),
  });
}

const open = async () => {
  const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=backup");
  await waitFor(() => !!page.div.querySelector(".ant-table-row"), "the backups");
  return page;
};
const table = (root: ParentNode) => root.querySelector<HTMLElement>(".ant-table")!;
const heads = (root: ParentNode) => [...table(root).querySelectorAll<HTMLElement>("thead th")];
const column = (root: ParentNode, title: string) => heads(root).findIndex((th) => th.textContent?.trim() === title);
const rowOf = (root: ParentNode, id: string) => table(root).querySelector<HTMLElement>(`tr[data-row-key="${id}"]`)!;
const cell = (root: ParentNode, id: string, title: string) => rowOf(root, id).querySelectorAll<HTMLElement>("td")[column(root, title)];
/** Hovers as a pointer does (AntD's tooltips open on mouseover) and gives the text of the tooltip it opens. */
async function tooltipOf(el: Element) {
  const before = new Set(document.querySelectorAll(".ant-tooltip"));
  await act(async () => { el.dispatchEvent(new MouseEvent("mouseover", { bubbles: true })); });
  let tip: Element | undefined;
  await waitFor(() => !!(tip = [...document.querySelectorAll(".ant-tooltip")].find((t) => !before.has(t))), "the tooltip");
  await act(async () => { el.dispatchEvent(new MouseEvent("mouseout", { bubbles: true })); });
  return tip!.querySelector(".ant-tooltip-container")?.textContent ?? tip!.textContent;
}

describe("the backups' table", () => {
  it("keeps every column on one line and gives the file's name what is left, cut in the middle, whole in a tooltip", async () => {
    api();
    const page = await open();
    const file = column(page.div, "فایل");
    expect(file).toBeGreaterThan(0);
    // one line each, titles and values: «۱۲٬۳۴۵ (۴٫۳ گیگابایت)» and «خروجی کامل» broke into lines in a 700 px card
    for (const th of heads(page.div)) if (th !== heads(page.div)[file]) expect(th.style.whiteSpace, th.textContent!).toBe("nowrap");
    for (const tr of table(page.div).querySelectorAll<HTMLElement>("tbody tr.ant-table-row")) {
      [...tr.querySelectorAll<HTMLElement>("td")].forEach((td, i) => {
        if (i !== file) expect(td.style.whiteSpace, `${tr.dataset.rowKey} ${heads(page.div)[i].textContent}`).toBe("nowrap");
      });
    }

    // the file's cell takes what is left (no wider than nothing on its own) but keeps room for the name's end
    const td = cell(page.div, "e1", "فایل");
    expect(td.style.width).toBe("100%");
    expect(["0", "0px"]).toContain(td.style.maxWidth);
    expect(td.style.minWidth).toBe("120px");
    // the name: its start gives way with «…», its end (the time and the kind) stays; the whole name on hover
    const name = td.querySelector<HTMLElement>(".backup-file-name")!;
    expect(name.className).toContain("ltr");
    const [start, end] = [...name.children] as HTMLElement[];
    expect([start.textContent, end.textContent]).toEqual(["raval-export-14051004-", "142322.ravbak"]);
    expect(start.style.textOverflow).toBe("ellipsis");
    expect(start.style.overflow).toBe("hidden");
    expect(end.style.flexShrink).toBe("0");
    expect(end.style.textOverflow).toBe("");
    expect(name.style.overflow).toBe("hidden");
    expect(await tooltipOf(name)).toBe(EXPORT);
    // a name without «-» keeps its extension in sight; a running backup has no file yet
    const plain = cell(page.div, "n2", "فایل").querySelector<HTMLElement>(".backup-file-name")!;
    expect([...plain.children].map((c) => c.textContent)).toEqual(["raval", ".dump"]);
    expect(cell(page.div, "r1", "فایل").textContent).toBe("");

    // the new files: their number, their size in a tooltip
    const fresh = cell(page.div, "e1", "فایل‌های تازه");
    expect(fresh.textContent).toBe(faNum(12_345));
    expect(await tooltipOf(fresh.querySelector("span")!)).toBe(bytes(4.3 * GB));
    expect(cell(page.div, "n1", "فایل‌های تازه").textContent).toBe(faNum(0));
    expect(cell(page.div, "r1", "فایل‌های تازه").textContent).toBe("—");
    await page.unmount();
  });

  it("has its actions as icons as wide as they are, at the line's end, named in tooltips and for screen readers", async () => {
    const calls = api();
    const page = await open();
    // no column of 140 px kept for two words
    expect([...table(page.div).querySelectorAll<HTMLElement>("col")].map((c) => c.style.width)).not.toContain("140px");
    const actions = heads(page.div).length - 1;
    expect(heads(page.div)[actions].style.width).toBe("");
    const exportActions = rowOf(page.div, "e1").querySelectorAll<HTMLElement>("td")[actions];
    const nightlyActions = rowOf(page.div, "n1").querySelectorAll<HTMLElement>("td")[actions];
    // at the end (the left of a right-to-left line): every row's «حذف» in one place
    expect(exportActions.style.textAlign).toBe("left");

    const download = exportActions.querySelector<HTMLAnchorElement>("a[href]")!;
    expect(download.getAttribute("href")).toBe("/api/admin/backups/e1/download");
    expect(download.querySelector(".anticon-download")).not.toBeNull();
    expect(download.querySelector(".sr-only")!.textContent).toBe("دریافت");
    expect(await tooltipOf(download)).toBe("دریافت");
    expect(nightlyActions.querySelector("a[href]")).toBeNull();

    const remove = nightlyActions.querySelector<HTMLButtonElement>("button")!;
    expect(remove.querySelector(".anticon-delete")).not.toBeNull();
    expect(remove.className).toContain("ant-btn-dangerous");
    expect(remove.querySelector(".sr-only")!.textContent).toBe("حذف");
    expect(await tooltipOf(remove)).toBe("حذف");
    await click(remove);
    await waitFor(() => !!document.querySelector(".ant-popconfirm"), "the confirmation");
    expect(document.querySelector(".ant-popconfirm")!.textContent).toContain("فایل این پشتیبان حذف شود؟");
    await click(document.querySelector<HTMLButtonElement>(".ant-popconfirm .ant-btn-primary")!);
    await waitFor(() => calls.some((c) => c.method === "DELETE" && c.path === "/admin/backups/n1"), "the delete");
    await page.unmount();
  });

  it("opens a failed backup's error under its row, and keeps no expand column while nothing failed", async () => {
    api();
    let page = await open();
    expect(table(page.div).querySelector(".ant-table-row-expand-icon-cell")).toBeNull();
    expect(table(page.div).querySelector(".ant-table-row-expand-icon")).toBeNull();
    await page.unmount();

    const error = "pg_dump: error: connection to server failed";
    api(() => [...items(), row({ id: "f1", status: "failed", fileName: null, sizeBytes: null, blobsCopied: null, blobsBytes: null, durationMs: 3021, error })]);
    page = await open();
    const failed = rowOf(page.div, "f1");
    const opener = failed.querySelector<HTMLButtonElement>(".ant-table-row-expand-icon")!;
    expect(opener).not.toBeNull();
    // only the failed backup opens
    expect(rowOf(page.div, "n1").querySelector(".ant-table-row-expand-icon-spaced, .ant-table-row-expand-icon")?.className ?? "").not.toContain("collapsed");
    await click(opener);
    await waitFor(() => !!table(page.div).querySelector(".ant-table-expanded-row"), "the error");
    expect(table(page.div).querySelector(".ant-table-expanded-row")!.textContent).toContain(error);
    await page.unmount();
  });
});
