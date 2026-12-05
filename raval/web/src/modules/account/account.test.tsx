// «حساب من» and the steps a session must pass first: what people see after changing a password, the two-step card, and
// a way out of the forced pages. Run: npx vitest run src/modules/account
import { afterEach, describe, expect, it, vi } from "vitest";
import { AuthProvider, type Me } from "@/app/auth";
import account from "./index";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "../process/testing";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const meta = { app: { name: "روال", nameEn: "Raval", tagline: "", version: "1.0.0" }, org: { name: "بانک نمونه" }, firstRun: false, directory: false, sso: false };
const me = (user: Partial<Me["user"]> = {}, extra: Partial<Me> = {}): Me => ({
  user: { id: "u1", username: "user1", displayName: "کاربر یک", isSystemAdmin: false, mfaEnabled: false, mustChangePassword: false, source: "local", ...user },
  mfaPassed: true, permissions: [], org: { name: "بانک نمونه" }, app: { name: "روال", nameEn: "Raval", version: "1.0.0" }, ...extra,
});
const session = (id: string, current = false) => ({ id, current, createdAt: "2026-12-01T08:00:00Z", lastSeenAt: "2026-12-01T08:00:00Z", ip: "10.0.0.1" });

async function renderAccount(routes: Record<string, (body: any) => unknown>) {
  const calls = fakeApi({ "GET /meta": () => meta, ...routes });
  const page = await renderRoutes([{ path: "/me", element: <AuthProvider>{account.routes[0].element}</AuthProvider> }], "/me");
  return { calls, page };
}

describe("the account page", () => {
  it("clears the typed passwords and lists the sessions the server left after a change", async () => {
    let listed = 0;
    const { calls, page } = await renderAccount({
      "GET /auth/me": () => me(),
      "GET /auth/sessions": () => (++listed === 1 ? [session("s1", true), session("s2"), session("s3")] : [session("s1", true)]),
      "POST /auth/change-password": () => ({ ok: true }),
    });
    await waitFor(() => page.div.querySelectorAll(".ant-table-tbody tr.ant-table-row").length === 3, "the three sessions");
    const fields = [...page.div.querySelectorAll<HTMLInputElement>("input[type=password]")];
    expect(fields).toHaveLength(3);
    typeInto(fields[0], "Old-Pass-1234");
    typeInto(fields[1], "Brand-New-Pass-99");
    typeInto(fields[2], "Brand-New-Pass-99");
    await click(button(page.div, "تغییر گذرواژه"));
    await waitFor(() => calls.some((c) => c.path === "/auth/change-password"), "the change");
    expect(calls.find((c) => c.path === "/auth/change-password")!.body).toEqual({ current: "Old-Pass-1234", new: "Brand-New-Pass-99" });
    await waitFor(() => page.div.querySelectorAll(".ant-table-tbody tr.ant-table-row").length === 1, "only this session left in the list");
    // a reset may render the inputs anew: read them again
    await waitFor(() => [...page.div.querySelectorAll<HTMLInputElement>("input[type=password]")].every((f) => f.value === ""), "empty password fields");
    await page.unmount();
  });

  it("says when the password expires once the policy's warning days have come", async () => {
    const soon = await renderAccount({
      "GET /auth/me": () => me({}, { passwordExpiresAt: "2026-12-10T08:00:00Z" }),
      "GET /auth/sessions": () => [session("s1", true)],
    });
    await waitFor(() => soon.page.div.textContent!.includes("منقضی می‌شود"), "the expiry warning");
    expect(soon.page.div.textContent).toContain("۱۴۰۵/۰۹/۱۹");
    await soon.page.unmount();

    const later = await renderAccount({ "GET /auth/me": () => me(), "GET /auth/sessions": () => [session("s1", true)] });
    await waitFor(() => later.page.div.textContent!.includes("تغییر گذرواژه"), "the account page");
    expect(later.page.div.textContent).not.toContain("منقضی می‌شود");
    await later.page.unmount();
  });

  it("offers enrolment in two-step sign-in, and its switch-off only where the policy allows it", async () => {
    const { calls, page } = await renderAccount({
      "GET /auth/me": () => me(),
      "GET /auth/sessions": () => [session("s1", true)],
      "POST /auth/mfa/setup": () => ({ secret: "JBSWY3DPEHPK3PXP", uri: "otpauth://totp/Raval:user1?secret=JBSWY3DPEHPK3PXP&issuer=Raval" }),
    });
    await waitFor(() => page.div.textContent!.includes("فعال کردن ورود دومرحله‌ای"), "the enrolment button");
    await click(button(page.div, "فعال کردن ورود دومرحله‌ای"));
    await waitFor(() => page.div.textContent!.includes("JBSWY3DPEHPK3PXP"), "the secret next to the QR code");
    expect(calls.some((c) => c.method === "POST" && c.path === "/auth/mfa/setup")).toBe(true);
    await page.unmount();

    const required = await renderAccount({
      "GET /auth/me": () => me({ mfaEnabled: true }, { mfaRequired: true }),
      "GET /auth/sessions": () => [session("s1", true)],
    });
    await waitFor(() => required.page.div.textContent!.includes("الزامی کرده است"), "the policy note");
    expect(required.page.div.textContent).not.toContain("خاموش کردن ورود دومرحله‌ای");
    await required.page.unmount();

    const optional = await renderAccount({
      "GET /auth/me": () => me({ mfaEnabled: true }),
      "GET /auth/sessions": () => [session("s1", true)],
    });
    await waitFor(() => optional.page.div.textContent!.includes("خاموش کردن ورود دومرحله‌ای"), "the switch-off form");
    await optional.page.unmount();
  });
});

describe("the forced steps", () => {
  it("offer «خروج» on the enrolment and on the forced password change", async () => {
    for (const user of [{ mfaEnabled: false }, { mustChangePassword: true }]) {
      const { calls, page } = await renderAccount({
        "GET /auth/me": () => me(user, { mfaPassed: !("mfaEnabled" in user) }),
        "POST /auth/mfa/setup": () => ({ secret: "JBSWY3DPEHPK3PXP", uri: "otpauth://totp/Raval:user1?secret=JBSWY3DPEHPK3PXP" }),
        "POST /auth/logout": () => ({ ok: true }),
      });
      await waitFor(() => !!page.div.querySelector("button") && page.div.textContent!.includes("خروج"), "the sign-out link");
      await click(button(page.div, "خروج"));
      await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/auth/logout"), "the sign-out");
      await page.unmount();
    }
  });
});
