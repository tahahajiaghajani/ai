// What the administration shows in each edition (app/edition.ts): the web edition has no machine of its own — no
// directory, no local backup, no master key's escrow, no hardware — and has its setup guide instead.
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { setEdition } from "@/app/edition";
import { allNav } from "@/app/modules";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import AdminHome from "./pages/AdminHome";
import HelpPage from "./pages/Help";
import OperationsPage from "./pages/Operations";
import SecurityPage from "./pages/Security";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u1", isSystemAdmin: true } }, can: () => true, canAny: () => true }) }));

const tabs = (root: ParentNode) => [...root.querySelectorAll(".ant-tabs-tab-btn")].map((t) => t.textContent?.trim());
const monitoring = { alertsEnabled: true, alertEmail: false, repeatHours: 24, queueStuckMinutes: 30, memoryPressureMinutes: 10, aiDownMinutes: 10, certificateWarnDays: 30, diskWarnPercent: 10, diskWarnGb: 20 };

describe("the administration in the web edition", () => {
  afterEach(async () => {
    setEdition("server");
    vi.unstubAllGlobals();
    await act(async () => { message.destroy(); });
    document.body.innerHTML = "";
  });

  it("has its setup guide in the menu, and a server of one's own does not", () => {
    const guide = () => allNav().some((n) => n.path === "/admin/setup-guide");
    expect(guide()).toBe(false);
    setEdition("web");
    expect(guide()).toBe(true);
  });

  it("tells where its backup is taken, and has no tabs of a machine", async () => {
    const calls = fakeApi({});
    const open = async () => renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=backup");
    const own = await open();
    expect(tabs(own.div)).toEqual(expect.arrayContaining(["پشتیبان‌گیری", "کلید اصلی", "سخت‌افزار"]));
    await own.unmount();
    calls.length = 0;
    setEdition("web");
    const web = await open();
    expect(tabs(web.div)).toEqual(["سلامت سامانه", "پایش و هشدار", "پشتیبان‌گیری", "نگهداشت داده", "فایل‌ها", "تنظیمات عمومی", "فرم‌ها", "اسناد", "گزارش‌ها", "پایگاه داده"]);
    expect(web.div.textContent).toContain("APP_SECRET");
    expect(web.div.querySelector("a[href='/admin/setup-guide#backup']")).toBeTruthy();
    expect(calls).toEqual([]); // nothing asks for the backups of a server of one's own
  });

  it("speaks of no backup and no machine of its own on its home and health pages", async () => {
    fakeApi({
      "GET /admin/overview": () => ({ users: {}, lastBackup: null, lastAuditCheck: null }),
      "GET /admin/health": () => ({ status: "ok", version: "1.0.0", machine: "1df91a9bd51f", uptimeSeconds: 60, checks: [] }),
    });
    const text = async (path: string, element: React.ReactElement, until: string) => {
      const page = await renderRoutes([{ path, element }], path);
      await waitFor(() => page.div.textContent!.includes(until), until);
      const t = page.div.textContent!;
      await page.unmount();
      return t;
    };
    const home = () => text("/admin", <AdminHome />, "رویدادنگار");
    const health = () => text("/admin/ops", <OperationsPage />, "وضعیت کلی");
    expect(await home()).toContain("آخرین پشتیبان");
    expect(await health()).toContain("1df91a9bd51f");
    setEdition("web");
    expect(await home()).not.toContain("پشتیبان");
    const web = await health();
    expect(web).toContain("نسخهٔ 1.0.0");
    expect(web).not.toContain("1df91a9bd51f");
  });

  it("keeps the thresholds it does not show as they are", async () => {
    setEdition("web");
    const calls = fakeApi({ "GET /admin/settings/monitoring": () => monitoring, "PUT /admin/settings/monitoring": (b) => b });
    const page = await renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=monitoring");
    await waitFor(() => !!page.div.querySelector("input#repeatHours"), "the settings");
    expect(page.div.querySelector("input#diskWarnGb")).toBeNull();
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    expect(calls.find((c) => c.method === "PUT")!.body).toEqual(monitoring);
  });

  it("offers no directory", async () => {
    fakeApi({});
    const open = async () => renderRoutes([{ path: "/admin/security", element: <SecurityPage /> }], "/admin/security?tab=sessions");
    const own = await open();
    expect(tabs(own.div)).toContain("Active Directory");
    await own.unmount();
    setEdition("web");
    expect(tabs((await open()).div)).toEqual(["سیاست امنیتی", "دسترسی اضطراری", "نشست‌ها", "توکن‌های API"]);
  });

  it("asks nothing of a domain, a demo or the server's own console in the security policy", async () => {
    fakeApi({ "GET /admin/settings/security": () => ({}), "GET /admin/settings/identity": () => ({}), "GET /admin/settings/sharing": () => ({}), "GET /admin/settings/demo": () => ({}) });
    const text = async () => {
      const page = await renderRoutes([{ path: "/admin/security", element: <SecurityPage /> }], "/admin/security");
      await waitFor(() => page.div.textContent!.includes("نشانی‌های مجاز"), "the policy");
      const t = page.div.textContent!;
      await page.unmount();
      return t;
    };
    const own = ["ورود با حساب محلی مجاز است", "حالت نمایشی", "localhost"];
    const server = await text();
    for (const s of own) expect(server).toContain(s);
    setEdition("web");
    const web = await text();
    for (const s of own) expect(web).not.toContain(s);
    expect(web).toContain("تفکیک وظایف مدیران سامانه");
  });

  it("explains itself and not a server's command line in the help", async () => {
    fakeApi({ "GET /permission-levels": () => [] });
    const text = async () => {
      const page = await renderRoutes([{ path: "/admin/help", element: <HelpPage /> }], "/admin/help");
      const t = page.div.textContent!;
      await page.unmount();
      return t;
    };
    const own = await text();
    for (const s of ["raval reset-admin", "raval restore", "Active Directory", "raval.json"]) expect(own).toContain(s);
    for (const s of ["iam.reset_admin", "Supabase", "APP_SECRET"]) expect(own).not.toContain(s);
    setEdition("web");
    const web = await text();
    for (const s of ["iam.reset_admin", "iam.reset_security", "Supabase", "APP_SECRET"]) expect(web).toContain(s);
    for (const s of ["raval reset-admin", "raval restore", "raval.json", "raval setup", "LDAPS"]) expect(web).not.toContain(s);
  });
});
