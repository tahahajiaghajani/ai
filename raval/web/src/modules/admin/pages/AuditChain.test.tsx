// The audit chain card: whether the chain is keyed, the signed head to download and keep away from the server, and a
// check of the log against a head file someone kept; an unkeyed chain (no master key) offers neither and says why
// events wait unsealed.
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import AuditPage from "./Audit";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";

const history = (patch: Record<string, unknown>) => ({
  total: 12, unsealed: 0, verifications: [], checkpoints: [], keyed: true, keyId: "0123456789abcdef",
  switch: { seq: 3, at: "2026-12-01T08:00:00Z" }, heads: [{ seq: 9, at: "2026-12-04T20:50:00Z", createdByName: "سامانه" }], blocked: null,
  ...patch,
});

const text = () => document.body.textContent ?? "";
const link = (label: string) => [...document.querySelectorAll<HTMLAnchorElement>("a")].find((a) => a.textContent?.includes(label));

describe("audit chain card", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("offers the signed head and checks the log against a kept head file", async () => {
    const calls = fakeApi({
      "GET /admin/audit/search": () => ({ items: [], total: 0, page: 1, pageSize: 50 }),
      "GET /admin/audit/actions": () => [],
      "GET /admin/audit/chain/history": () => history({}),
      "POST /admin/audit/chain/head/verify": (body) => ({ ok: true, checked: 12, fromSeq: 0, headsChecked: 2, head: { seq: body.seq, at: body.at } }),
    });
    await renderRoutes([{ path: "/", element: <AuditPage /> }], "/");
    await waitFor(() => text().includes("کلیددار"), "the key state");
    expect(text()).toContain("آخرین سرآیند: ردیف ۹");
    expect(link("دریافت سرآیند")!.getAttribute("href")).toBe("/api/admin/audit/chain/head");

    const head = { format: "raval-audit-head/1", seq: 9, hash: "ab".repeat(32), switchSeq: 3, at: "2026-12-04T20:50:00.0000000Z", keyId: "0123456789abcdef", signature: "cd".repeat(32) };
    const input = document.querySelector<HTMLInputElement>("input[type=file]")!;
    Object.defineProperty(input, "files", { value: [new File([JSON.stringify(head)], "head.json", { type: "application/json" })] });
    await act(async () => { input.dispatchEvent(new Event("change", { bubbles: true })); });
    await waitFor(() => text().includes("با سرآیند ردیف ۹"), "the check's verdict");
    expect(calls.find((c) => c.path === "/admin/audit/chain/head/verify")?.body).toEqual(head);
    expect(text()).toContain("زنجیره سالم است");
  });

  it("says why events wait and offers no head while the chain has no key", async () => {
    fakeApi({
      "GET /admin/audit/search": () => ({ items: [], total: 0, page: 1, pageSize: 50 }),
      "GET /admin/audit/actions": () => [],
      "GET /admin/audit/chain/history": () => history({ keyed: false, switch: null, heads: [], unsealed: 4, blocked: "رویدادنگار پیش‌تر با کلید مهر شده است" }),
    });
    await renderRoutes([{ path: "/", element: <AuditPage /> }], "/");
    await waitFor(() => text().includes("بی‌کلید"), "the key state");
    expect(text()).toContain("رویدادنگار پیش‌تر با کلید مهر شده است");
    expect(link("دریافت سرآیند")).toBeUndefined();
    expect(document.querySelector("input[type=file]")).toBeNull();
  });
});
