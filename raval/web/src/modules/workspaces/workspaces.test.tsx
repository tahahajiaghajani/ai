// The workspace page's «تنظیمات» (rename, describe, archive and restore with a confirmation) and the list's «بایگانی‌شده»
// filter. Run: npx vitest run src/modules/workspaces/workspaces.test.tsx
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Workspace } from "@/app/modules";
import { can } from "@/modules/forms/api";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import { WorkspaceList, WorkspacePage } from "./index";

// one tab that shows what the tabs are given: an archived workspace's tabs know it is read-only
vi.mock("@/app/modules", () => ({
  allWorkspaceTabs: () => [{ key: "forms", label: "فرم‌ها", render: (ws: Workspace) => <p className="tab">{ws.archivedAt ? "فقط‌خواندنی" : "باز"}</p> }],
}));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ can: (code: string) => code === "create_workspaces" }) }));
vi.mock("@/components/PermissionsPanel", () => ({ PermissionsPanel: () => null }));

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const MANAGER = ["browse", "view", "manage_workspace", "manage_permissions"];

function space(over: Partial<Workspace> = {}): Workspace {
  return { id: "w1", securableId: "s1", key: "credit", name: "اعتبارات", description: "پرونده‌های اعتباری", permissions: MANAGER, archivedAt: null, ...over };
}

/** The workspace page on a fake server that keeps what it is told (name, description, archived or not). */
async function openPage(start: Workspace = space()) {
  let ws = { ...start };
  const calls = fakeApi({
    "GET /workspaces/w1": () => ws,
    "PUT /workspaces/w1": (body) => { ws = { ...ws, name: body.name.trim(), description: body.description ?? undefined }; return { ok: true }; },
    "POST /workspaces/w1/archive": (_, q) => {
      ws = { ...ws, archivedAt: q.get("restore") === "true" ? null : "2026-11-20T08:30:00Z" };
      return { ok: true, archivedAt: ws.archivedAt };
    },
  });
  const page = await renderRoutes([{ path: "/workspaces/:id", element: <WorkspacePage /> }], "/workspaces/w1");
  await waitFor(() => !!page.div.querySelector(".tab"), "the workspace page");
  return { ...page, calls, current: () => ws };
}

const modal = () => [...document.querySelectorAll<HTMLElement>(".ant-modal")].find((m) => !m.closest(".ant-modal-confirm") && m.textContent!.includes("تنظیمات"))!;
const field = (label: string) =>
  [...modal().querySelectorAll(".ant-form-item")].find((i) => i.querySelector("label")?.textContent === label)!.querySelector<HTMLInputElement | HTMLTextAreaElement>("input, textarea")!;
const confirmButton = (text: string) => [...document.querySelectorAll<HTMLElement>(".ant-modal-confirm button")].find((b) => b.textContent === text);

async function openSettings(page: { div: HTMLElement }) {
  await click(button(page.div, "تنظیمات"));
  await waitFor(() => !!modal() && !!field("نام"), "the settings dialog");
}

describe("workspace settings", () => {
  it("renames and describes the workspace, keeping its key", async () => {
    const saved = vi.spyOn(message, "success").mockImplementation(() => undefined as any);
    const page = await openPage();
    await openSettings(page);
    expect(field("نام").value).toBe("اعتبارات");
    expect(field("کلید لاتین").value).toBe("credit");
    expect(field("کلید لاتین").disabled).toBe(true);

    await act(async () => { typeInto(field("نام"), "اعتبارات شرکتی"); });
    await act(async () => { typeInto(field("توضیح"), "پرونده‌های اعتباری شرکت‌ها"); });
    await click(button(modal(), "ذخیره"));
    await waitFor(() => page.calls.some((c) => c.method === "PUT"), "the save");
    expect(page.calls.find((c) => c.method === "PUT")!.body).toEqual({
      key: "credit", name: "اعتبارات شرکتی", description: "پرونده‌های اعتباری شرکت‌ها", icon: null, color: null,
    });
    // the page reads the workspace again: its new name is the title
    await waitFor(() => page.div.querySelector("h4")!.textContent === "اعتبارات شرکتی", "the new name");
    expect(saved).toHaveBeenCalledWith("تنظیمات فضای کاری ذخیره شد.");
    await page.unmount();
  }, 30_000);

  it("a blank name is not sent", async () => {
    const page = await openPage();
    await openSettings(page);
    await act(async () => { typeInto(field("نام"), "   "); });
    await click(button(modal(), "ذخیره"));
    await waitFor(() => modal().textContent!.includes("نام فضای کاری لازم است."), "the field error");
    expect(page.calls.some((c) => c.method === "PUT")).toBe(false);
    await page.unmount();
  }, 30_000);

  it("archives only after a confirmation, then restores the same way", async () => {
    vi.spyOn(message, "success").mockImplementation(() => undefined as any);
    const page = await openPage();
    await openSettings(page);
    await click(button(modal(), "بایگانی فضای کاری"));
    await waitFor(() => !!confirmButton("بایگانی"), "the confirmation");
    // it says what archiving does, and nothing is archived until it is confirmed
    expect(document.querySelector(".ant-modal-confirm")!.textContent).toContain("فقط‌خواندنی");
    expect(confirmButton("انصراف")).toBeTruthy();
    expect(page.calls.some((c) => c.path.endsWith("/archive"))).toBe(false);
    await click(confirmButton("بایگانی")!);
    await waitFor(() => page.calls.some((c) => c.path === "/workspaces/w1/archive"), "the archive");
    expect(page.calls.find((c) => c.path === "/workspaces/w1/archive")!.query.get("restore")).toBeNull();
    // the page says so and its tabs are read-only
    await waitFor(() => page.div.querySelector(".tab")!.textContent === "فقط‌خواندنی", "the read-only tabs");
    expect(page.div.querySelector(".ant-alert")!.textContent).toContain("بایگانی شده است");

    // an archived workspace's settings are not edited; it is restored first
    await openSettings(page);
    expect(field("نام").disabled).toBe(true);
    expect((button(modal(), "ذخیره")).disabled).toBe(true);
    await click(button(modal(), "بازگردانی از بایگانی"));
    await waitFor(() => !!confirmButton("بازگردانی"), "the restore confirmation");
    await click(confirmButton("بازگردانی")!);
    await waitFor(() => page.calls.some((c) => c.query.get("restore") === "true"), "the restore");
    await waitFor(() => page.div.querySelector(".tab")!.textContent === "باز", "the open tabs");
    expect(page.div.querySelector(".ant-alert")).toBeNull();
    expect(page.current().archivedAt).toBeNull();
    await page.unmount();
  }, 30_000);

  it("a refused archive says why and leaves the workspace as it was", async () => {
    const failed = vi.spyOn(message, "error").mockImplementation(() => undefined as any);
    const page = await openPage();
    const served = globalThis.fetch as unknown as (input: string, init?: RequestInit) => Promise<unknown>;
    const why = "در فرایندهای این فضای کاری ۱ پروندهٔ در جریان هست؛ نخست آن‌ها را به پایان برسانید یا لغو کنید، سپس فضای کاری را بایگانی کنید.";
    vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) =>
      init?.method === "POST" && input.includes("/archive")
        ? { ok: false, status: 409, text: async () => JSON.stringify({ status: 409, code: "in_use", title: why }) }
        : served(input, init)));
    await openSettings(page);
    await click(button(modal(), "بایگانی فضای کاری"));
    await waitFor(() => !!confirmButton("بایگانی"), "the confirmation");
    await click(confirmButton("بایگانی")!);
    await waitFor(() => failed.mock.calls.length > 0, "the refusal");
    expect(failed).toHaveBeenCalledWith(why);
    expect(page.div.querySelector(".ant-alert")).toBeNull();
    expect(page.div.querySelector(".tab")!.textContent).toBe("باز");
    await page.unmount();
  }, 30_000);

  it("is only for the workspace's managers", async () => {
    const page = await openPage(space({ permissions: ["browse", "view"] }));
    expect([...page.div.querySelectorAll("button")].some((b) => b.textContent === "تنظیمات")).toBe(false);
    await page.unmount();
  }, 30_000);
});

describe("workspace list", () => {
  it("shows the archived workspaces under «بایگانی‌شده»", async () => {
    const calls = fakeApi({
      "GET /workspaces": (_, q) => q.get("archived") === "true"
        ? [space({ id: "w2", key: "old", name: "طرح‌های پیشین", description: "طرح‌های تا سال ۱۴۰۴", archivedAt: "2026-10-01T06:00:00Z" })]
        : [space()],
    });
    const page = await renderRoutes([{ path: "/workspaces", element: <WorkspaceList /> }, { path: "/workspaces/:id", element: <p>workspace</p> }], "/workspaces");
    await waitFor(() => page.div.textContent!.includes("اعتبارات"), "the workspaces in use");
    expect(page.div.textContent).not.toContain("طرح‌های پیشین");
    expect(calls[0].query.get("archived")).toBeNull();

    const archived = [...page.div.querySelectorAll<HTMLElement>(".ant-segmented-item")].find((i) => i.textContent === "بایگانی‌شده")!;
    await click(archived.querySelector("input")!);
    await waitFor(() => page.div.textContent!.includes("طرح‌های پیشین"), "the archived workspaces");
    expect(calls.some((c) => c.path === "/workspaces" && c.query.get("archived") === "true")).toBe(true);
    expect(page.div.querySelector(".ant-card .ant-tag")!.textContent).toContain("بایگانی‌شده");
    expect(page.div.textContent).not.toContain("اعتبارات");
    await page.unmount();
  }, 30_000);
});

describe("forms of an archived workspace", () => {
  it("offer reading, not writing", () => {
    const form = { permissions: ["view", "add", "edit", "delete", "comment", "manage_lists", "export"], workspaceArchived: true };
    expect(["view", "export"].every((c) => can(form, c))).toBe(true);
    expect(["add", "edit", "delete", "comment", "manage_lists"].some((c) => can(form, c))).toBe(false);
    expect(can({ ...form, workspaceArchived: false }, "add")).toBe(true);
  });
});
