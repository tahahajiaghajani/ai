// «حالت نمایشی» on the security page (docs/spec/DEMO.md §3): the «demo» settings section is saved as the server reads it,
// and what shows demo mode (here the banner) asks the server again once it is saved.
// Run: npx vitest run src/modules/admin/pages/SecurityDemo.test.tsx
import { afterEach, describe, expect, it, vi } from "vitest";
import { AuthProvider, type Me } from "@/app/auth";
import { DemoBanner } from "@/app/demo/DemoBanner";
import SecurityPage from "./Security";
import { button, click, fakeApi, problem, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

const meta = { app: { name: "روال", nameEn: "Raval", tagline: "", version: "1.0.0" }, org: { name: "بانک نمونه" }, firstRun: false, directory: false, sso: false };
const me: Me = {
  user: { id: "u1", username: "sec", displayName: "مدیر امنیت", isSystemAdmin: false, mfaEnabled: true, mustChangePassword: false, source: "local" },
  mfaPassed: true, permissions: ["manage_security"], org: { name: "بانک نمونه" }, app: { name: "روال", nameEn: "Raval", version: "1.0.0" },
};

describe("demo mode on the security page", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("turns demo mode on with its notice, and the banner follows", async () => {
    let demo: { enabled: boolean; notice: string | null } = { enabled: false, notice: null };
    let saved: any = null;
    fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => me,
      "GET /admin/settings/security": () => ({ passwordMinLength: 10, mfaRequired: "none", allowLocalLogin: true, ipAllowList: [], networkRules: [] }),
      "GET /admin/settings/identity": () => ({ accessRequestsEnabled: true, apiTokenDefaultDays: 90, apiTokenMaxDays: 365 }),
      "GET /admin/settings/demo": () => demo,
      "PUT /admin/settings/demo": (body) => {
        saved = body;
        demo = { enabled: body.enabled, notice: body.notice };
        return demo;
      },
      "GET /auth/demo": () => (demo.enabled ? { notice: demo.notice, accounts: [] } : problem(404, "not_found", "نسخهٔ نمایشی روشن نیست.")),
    });
    const page = await renderRoutes([{ path: "/admin/security", element: <AuthProvider><DemoBanner /><SecurityPage /></AuthProvider> }], "/admin/security");
    const card = () =>
      [...page.div.querySelectorAll<HTMLElement>(".ant-card")].find((c) => c.querySelector(".ant-card-head-title")?.textContent === "حالت نمایشی");
    await waitFor(() => !!card()?.querySelector("input#notice"), "the demo card");
    expect(page.div.querySelector(".demo-banner")).toBeNull();

    await click(card()!.querySelector<HTMLInputElement>("input[type=checkbox]")!);
    typeInto(card()!.querySelector<HTMLInputElement>("input#notice")!, "همهٔ نام‌ها ساختگی‌اند.");
    await click(button(card()!, "ذخیره"));
    await waitFor(() => saved !== null, "the save");
    expect(saved).toMatchObject({ enabled: true, notice: "همهٔ نام‌ها ساختگی‌اند." });
    await waitFor(() => !!page.div.querySelector(".demo-banner"), "the banner");
    expect(page.div.querySelector(".demo-banner")!.textContent).toBe("نسخهٔ نمایشی — همهٔ نام‌ها ساختگی‌اند.");
    await page.unmount();
  });
});
