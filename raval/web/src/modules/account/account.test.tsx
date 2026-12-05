// «حساب من» and the steps a session must pass first: what people see after changing a password, the two-step card, and
// a way out of the forced pages. Run: npx vitest run src/modules/account
import { afterEach, describe, expect, it, vi } from "vitest";
import { message } from "antd";
import { AuthProvider, type Me } from "@/app/auth";
import account from "./index";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "../process/testing";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  document.body.innerHTML = "";
});

const input = (root: ParentNode, id: string) => root.querySelector<HTMLInputElement>(`#${id}`);
const RECOVERY_LINK = "برنامهٔ احراز هویت در دسترس نیست (کد بازیابی)";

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

  it("shows the first recovery codes once, after the code turns two-step sign-in on", async () => {
    let enabled = false;
    const { calls, page } = await renderAccount({
      "GET /auth/me": () => me({ mfaEnabled: enabled }),
      "GET /auth/sessions": () => [session("s1", true)],
      "GET /auth/mfa/recovery-codes": () => ({ remaining: 10, total: 10 }),
      "POST /auth/mfa/setup": () => ({ secret: "JBSWY3DPEHPK3PXP", uri: "otpauth://totp/Raval:user1?secret=JBSWY3DPEHPK3PXP" }),
      "POST /auth/mfa/enable": () => {
        enabled = true;
        return { ok: true, recoveryCodes: ["AAAAA-BBBBB-CCCCC", "DDDDD-EEEEE-FFFFF"] };
      },
    });
    await waitFor(() => page.div.textContent!.includes("فعال کردن ورود دومرحله‌ای"), "the enrolment button");
    await click(button(page.div, "فعال کردن ورود دومرحله‌ای"));
    await waitFor(() => page.div.textContent!.includes("JBSWY3DPEHPK3PXP") && !!input(page.div, "code"), "the secret and the code field");
    typeInto(input(page.div, "code")!, "123456");
    await click(button(page.div, "تأیید"));
    await waitFor(() => page.div.textContent!.includes("AAAAA-BBBBB-CCCCC"), "the recovery codes");
    expect(calls.find((c) => c.path === "/auth/mfa/enable")!.body).toEqual({ code: "123456" });
    expect(page.div.textContent).toContain("دیگر نشان داده نمی‌شوند");
    // the card moves on only once they are kept, and never shows them again
    await click(button(page.div, "کدها را نگه داشتم"));
    await waitFor(() => page.div.textContent!.includes("۱۰ از ۱۰"), "the codes left");
    expect(page.div.textContent).not.toContain("AAAAA-BBBBB-CCCCC");
    await page.unmount();
  });

  it("makes new recovery codes with a code, and replaces the app with a recovery code and the password", async () => {
    const { calls, page } = await renderAccount({
      "GET /auth/me": () => me({ mfaEnabled: true }, { mfaRequired: true }),
      "GET /auth/sessions": () => [session("s1", true)],
      "GET /auth/mfa/recovery-codes": () => ({ remaining: 7, total: 10 }),
      "POST /auth/mfa/recovery-codes": () => ({ codes: ["GGGGG-HHHHH-JJJJJ", "KKKKK-LLLLL-MMMMM"] }),
      "POST /auth/mfa/replace/start": () => ({ secret: "KRSXG5CTMVRXEZLU", uri: "otpauth://totp/Raval:user1?secret=KRSXG5CTMVRXEZLU" }),
      "POST /auth/mfa/replace": () => ({ ok: true }),
    });
    await waitFor(() => page.div.textContent!.includes("۷ از ۱۰"), "the codes left");
    await click(button(page.div, "ساخت کدهای بازیابی تازه"));
    typeInto(input(page.div, "code")!, "654321");
    await click(button(page.div, "ساخت کدها"));
    await waitFor(() => page.div.textContent!.includes("GGGGG-HHHHH-JJJJJ"), "the new codes");
    expect(calls.find((c) => c.method === "POST" && c.path === "/auth/mfa/recovery-codes")!.body).toEqual({ code: "654321" });
    await click(button(page.div, "کدها را نگه داشتم"));
    await waitFor(() => !page.div.textContent!.includes("GGGGG-HHHHH-JJJJJ"), "the codes put away");
    expect(calls.filter((c) => c.method === "GET" && c.path === "/auth/mfa/recovery-codes").length).toBeGreaterThan(1);

    await click(button(page.div, "جایگزینی برنامهٔ احراز هویت"));
    await waitFor(() => page.div.textContent!.includes("KRSXG5CTMVRXEZLU"), "the new app's secret");
    typeInto(input(page.div, "code")!, "111222");
    typeInto(input(page.div, "proof")!, "KKKKK-LLLLL-MMMMM");
    typeInto(input(page.div, "password")!, "Test-Pass-12345");
    const listed = calls.filter((c) => c.path === "/auth/sessions").length;
    await click(button(page.div, "جایگزینی"));
    await waitFor(() => calls.some((c) => c.path === "/auth/mfa/replace"), "the replacement");
    expect(calls.find((c) => c.path === "/auth/mfa/replace")!.body).toEqual({ code: "111222", proof: "KKKKK-LLLLL-MMMMM", password: "Test-Pass-12345" });
    await waitFor(() => page.div.textContent!.includes("ساخت کدهای بازیابی تازه"), "back to the card");
    // the other sessions ended with the old app: the list is read again
    await waitFor(() => calls.filter((c) => c.path === "/auth/sessions").length > listed, "the sessions listed again");
    await page.unmount();
  });

  it("warns when few recovery codes are left", async () => {
    const { page } = await renderAccount({
      "GET /auth/me": () => me({ mfaEnabled: true }),
      "GET /auth/sessions": () => [session("s1", true)],
      "GET /auth/mfa/recovery-codes": () => ({ remaining: 1, total: 10 }),
    });
    await waitFor(() => page.div.textContent!.includes("فقط ۱ کد بازیابی مانده است"), "the warning");
    await page.unmount();
  });
});

describe("signing in", () => {
  it("takes a recovery code in place of the app's code and says how many are left", async () => {
    const warn = vi.spyOn(message, "warning");
    const { calls, page } = await renderAccount({
      "POST /auth/login": (body) => (body.mfaCode ? { status: "ok", recoveryCodesLeft: 3 } : { status: "mfa_code_required" }),
    });
    await waitFor(() => !!input(page.div, "username"), "the login form");
    typeInto(input(page.div, "username")!, "user1");
    typeInto(input(page.div, "password")!, "Test-Pass-12345");
    await click(button(page.div, "ورود"));
    await waitFor(() => input(page.div, "mfaCode")?.maxLength === 6, "the app's code field");
    await click(button(page.div, RECOVERY_LINK));
    await waitFor(() => input(page.div, "mfaCode")?.maxLength === 23, "the recovery code field");
    typeInto(input(page.div, "mfaCode")!, "ggggg hhhhh jjjjj");
    await click(button(page.div, "ورود"));
    await waitFor(() => calls.filter((c) => c.path === "/auth/login").length === 2, "the second step");
    expect(calls.filter((c) => c.path === "/auth/login")[1].body).toEqual({ username: "user1", password: "Test-Pass-12345", mfaCode: "ggggg hhhhh jjjjj" });
    await waitFor(() => warn.mock.calls.length > 0, "the warning");
    expect(JSON.stringify(warn.mock.calls[0][0])).toContain("۳ کد دیگر مانده است");
    await page.unmount();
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

  it("finish a session that owes the code with a recovery code", async () => {
    const warn = vi.spyOn(message, "warning");
    const { calls, page } = await renderAccount({
      "GET /auth/me": () => me({ mfaEnabled: true }, { mfaPassed: false }),
      "POST /auth/mfa/verify": () => ({ ok: true, recoveryCodesLeft: 0 }),
    });
    await waitFor(() => input(page.div, "code")?.maxLength === 6, "the code field");
    await click(button(page.div, RECOVERY_LINK));
    await waitFor(() => input(page.div, "code")?.maxLength === 23, "the recovery code field");
    typeInto(input(page.div, "code")!, "GGGGG-HHHHH-JJJJJ");
    await click(button(page.div, "تأیید"));
    await waitFor(() => calls.some((c) => c.path === "/auth/mfa/verify"), "the verification");
    expect(calls.find((c) => c.path === "/auth/mfa/verify")!.body).toEqual({ code: "GGGGG-HHHHH-JJJJJ" });
    await waitFor(() => warn.mock.calls.length > 0, "the last-code warning");
    expect(JSON.stringify(warn.mock.calls[0][0])).toContain("آخرین کد بازیابی");
    await page.unmount();
  });
});
