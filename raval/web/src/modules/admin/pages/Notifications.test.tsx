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
