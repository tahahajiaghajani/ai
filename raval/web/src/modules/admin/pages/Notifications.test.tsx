// «اعلان‌ها» › «ایمیل و پیامک»: the administrator's policy for the files of scheduled reports — attached to their emails or
// behind the email's link only, and the most one email carries — is saved with the other delivery details.
// Run: npx vitest run src/modules/admin/pages/Notifications.test.tsx
import { act } from "react";
import { message } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import NotificationsPage from "./Notifications";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

describe("the email attachments policy", () => {
  it("is saved with the other delivery details", async () => {
    vi.spyOn(message, "success").mockImplementation((() => Promise.resolve(true)) as any);
    const state = {
      notifications: { emailEnabled: true, smtpHost: "mail.bank.local", smtpPort: 25, smtpSsl: false, smsEnabled: false, smsMethod: "GET" } as Record<string, any>,
      delivery: {
        smsContentType: "application/x-www-form-urlencoded", smsMaxLength: 300, smsQuietStart: "22:00", smsQuietEnd: "07:00", timeoutSeconds: 20,
        emailAttachments: true, emailAttachmentMaxMb: 10,
      } as Record<string, any>,
    };
    const calls = fakeApi({
      "GET /admin/settings/notifications": () => state.notifications,
      "GET /admin/settings/notify_delivery": () => state.delivery,
      "PUT /admin/settings/notify_delivery": (body) => (state.delivery = { ...body }),
    });
    const page = await renderRoutes([{ path: "/admin/notifications", element: <NotificationsPage /> }], "/admin/notifications");
    await waitFor(() => page.div.querySelector<HTMLInputElement>("input#emailAttachmentMaxMb")?.value === "10", "the delivery details");
    const attach = page.div.querySelector<HTMLInputElement>("input#emailAttachments")!;
    expect(attach.checked).toBe(true);

    // link only, and a smaller cap
    await click(attach);
    await act(async () => { typeInto(page.div.querySelector<HTMLInputElement>("input#emailAttachmentMaxMb")!, "5"); });
    const card = [...page.div.querySelectorAll<HTMLElement>(".ant-card")].find((c) => c.textContent?.includes("جزئیات ارسال"))!;
    await click(button(card, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    const put = calls.find((c) => c.method === "PUT")!;
    expect(put.path).toBe("/admin/settings/notify_delivery");
    expect(put.body).toMatchObject({ emailAttachments: false, emailAttachmentMaxMb: 5, timeoutSeconds: 20, smsMaxLength: 300 });
    await page.unmount();
  });
});

describe("the test notification for oneself", () => {
  it("says where it goes and, as a warning, which channel that is on cannot reach the presser", async () => {
    const success = vi.spyOn(message, "success").mockImplementation((() => Promise.resolve(true)) as any);
    const warning = vi.spyOn(message, "warning").mockImplementation((() => Promise.resolve(true)) as any);
    let answer = { ok: true, complete: false, message: "اعلان آزمایشی فرستاده شد؛ پیامک آن به «09120000002» می‌رود. ایمیلی نمی‌رود، چون نشانی ایمیلی در نمایهٔ شما نیست." };
    const calls = fakeApi({ "POST /admin/notifications/test-me": () => answer });
    const page = await renderRoutes([{ path: "/admin/notifications", element: <NotificationsPage /> }], "/admin/notifications?tab=test");
    await waitFor(() => !!page.div.textContent?.includes("اعلان آزمایشی برای خودم"), "the test tab");
    expect(page.div.textContent).toContain("هر چه ترجیحات شما باشد");
    const card = [...page.div.querySelectorAll<HTMLElement>(".ant-card")].find((c) => c.textContent?.includes("اعلان آزمایشی برای خودم"))!;

    await click(button(card, "ارسال اعلان آزمایشی"));
    await waitFor(() => warning.mock.calls.length === 1, "the warning");
    expect(warning).toHaveBeenCalledWith(answer.message);
    expect(success).not.toHaveBeenCalled();
    expect(calls.filter((c) => c.method === "POST" && c.path === "/admin/notifications/test-me")).toHaveLength(1);

    answer = { ok: true, complete: true, message: "اعلان آزمایشی فرستاده شد؛ ایمیل آن به «ops@bank.local» و پیامک آن به «09120000002» می‌رود." };
    await click(button(card, "ارسال اعلان آزمایشی"));
    await waitFor(() => success.mock.calls.length === 1, "the success");
    expect(success).toHaveBeenCalledWith(answer.message);
    expect(warning).toHaveBeenCalledTimes(1);
    await page.unmount();
  });
});
