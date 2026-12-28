// The history of a settings section: each save is a version (who changed what, from what to what; a secret only as
// changed), compared with the section as it is now and restored — the restored values land in the form, and the
// secrets stay as they are (the history keeps none).
import { act } from "react";
import { Form, Input, InputNumber } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { SettingChanges, fieldLabels } from "./SettingsHistory";
import { SecretInput, SettingsForm } from "@/modules/admin/shared";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";

const MASK = "••••••••";

const changes = [
  { field: "smtpHost", before: "old.bank.local", after: "new.bank.local", secret: false },
  { field: "smtpPort", before: 25, after: 587, secret: false },
  { field: "smtpPassword", before: null, after: null, secret: true },
];

const versions = (restored = false) => [
  ...(restored
    ? [{ id: "v3", changedAt: "2026-11-21T08:00:00Z", changedByName: "مدیر سامانه", restoredFrom: "v1", baseline: false,
        changes: [{ field: "smtpHost", before: "new.bank.local", after: "old.bank.local" }] }]
    : []),
  { id: "v2", changedAt: "2026-11-20T08:00:00Z", changedByName: "مدیر سامانه", restoredFrom: null, baseline: false, changes },
  { id: "v1", changedAt: "2026-11-10T08:00:00Z", changedByName: "کارشناس فناوری", restoredFrom: null, baseline: false,
    changes: [{ field: "smtpHost", before: null, after: "old.bank.local" }] },
  { id: "v0", changedAt: "2026-11-01T08:00:00Z", changedByName: null, restoredFrom: null, baseline: true, changes: null },
];

const field = (label: string) =>
  [...document.querySelectorAll<HTMLElement>(".ant-form-item")].find((f) => f.querySelector("label")?.textContent?.includes(label));
const drawer = () => document.querySelector<HTMLElement>(".ant-drawer-open .ant-drawer-body");

describe("settings history", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("lists versions with the form's labels, compares one with now and restores it into the form", async () => {
    let current: Record<string, unknown> = { emailEnabled: true, smtpHost: "new.bank.local", smtpPort: 587, smtpPassword: MASK };
    let restored = false;
    const calls = fakeApi({
      "GET /admin/settings/notifications": () => current,
      "GET /admin/settings/notifications/history": () => versions(restored),
      "GET /admin/settings/notifications/history/v1": () => ({
        id: "v1", changedAt: "2026-11-10T08:00:00Z",
        fields: [
          { field: "emailEnabled", version: true, current: true, same: true, missing: false },
          { field: "smtpHost", version: "old.bank.local", current: "new.bank.local", same: false, missing: false },
          { field: "smtpPort", version: 25, current: 587, same: false, missing: false },
          { field: "smtpPassword", secret: true, same: false },
        ],
      }),
      "POST /admin/settings/notifications/history/v1/restore": () => {
        restored = true;
        current = { ...current, smtpHost: "old.bank.local", smtpPort: 25 };
        return current;
      },
    });
    await renderRoutes([{
      path: "/",
      element: (
        <SettingsForm section="notifications" title="ایمیل">
          <Form.Item name="smtpHost" label="میزبان SMTP"><Input /></Form.Item>
          <Form.Item name="smtpPort" label="درگاه SMTP"><InputNumber /></Form.Item>
          <Form.Item name="smtpPassword" label="گذرواژهٔ SMTP"><SecretInput /></Form.Item>
        </SettingsForm>
      ),
    }], "/");
    const host = () => field("میزبان SMTP")?.querySelector("input")?.value;
    await waitFor(() => host() === "new.bank.local", "the form");

    await click(button(document.body, "تاریخچه"));
    await waitFor(() => !!drawer()?.textContent?.includes("کارشناس فناوری"), "the versions");
    // the versions, not the rows of a version's changes opened below one
    const rows = () => [...drawer()!.querySelectorAll<HTMLElement>("tr.ant-table-row")].filter((r) => !r.closest(".ant-table-expanded-row"));
    expect(rows()).toHaveLength(3);
    // what each save changed, named as the form names it; the section as it was before its first recorded change
    expect(rows()[0].textContent).toContain("میزبان SMTP، درگاه SMTP، گذرواژهٔ SMTP");
    expect(rows()[2].textContent).toContain("پیش از نخستین تغییر ثبت‌شده");
    await click(rows()[0].querySelector<HTMLElement>(".ant-table-row-expand-icon")!);
    await waitFor(() => !!drawer()!.textContent?.includes("old.bank.local"), "the changes of the version");
    expect(drawer()!.textContent).toContain("تغییر کرد");
    expect(drawer()!.textContent).toContain("۵۸۷");

    // the first version beside now: only what differs; of the password only that it changed since
    await click(button(rows()[1], "مقایسه"));
    await waitFor(() => !!drawer()?.textContent?.includes("در برابر وضعیت فعلی") && !!drawer()?.textContent?.includes("old.bank.local"), "the comparison");
    const compared = drawer()!.textContent!;
    expect(compared).toContain("new.bank.local");
    expect(compared).toContain("از این نسخه تاکنون تغییر کرده");
    expect(compared).not.toContain("emailEnabled");
    await click(button(drawer()!, "بازگردانی این نسخه"));
    await waitFor(() => !!document.querySelector(".ant-popover:not(.ant-popover-hidden) .ant-popconfirm-description"), "the confirmation");
    expect(document.querySelector(".ant-popconfirm-description")!.textContent).toContain("رمزها و کلیدهای محرمانه همان که اکنون هست می‌ماند");
    await click(button(document.querySelector<HTMLElement>(".ant-popover:not(.ant-popover-hidden)")!, "بازگردانی"));

    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/admin/settings/notifications/history/v1/restore"), "the restore");
    // the restored values are what the form shows now, and the history lists the restore
    await waitFor(() => host() === "old.bank.local", "the restored form");
    await waitFor(() => rows().length === 4, "the restore in the history");
    expect(rows()[0].textContent).toContain("بازگردانی");
  });

  it("shows a secret's change without its value, and reads labels a form points at its fields", async () => {
    await renderRoutes([{ path: "/", element: <SettingChanges changes={changes} labels={{ smtpPort: "درگاه SMTP" }} /> }], "/");
    const text = document.body.textContent!;
    expect(text).toContain("درگاه SMTP");
    expect(text).toContain("۲۵");
    expect(text).toContain("تغییر کرد");
    expect(text).toContain("محرمانه");

    const div = document.createElement("div");
    div.innerHTML = `<label for="smtpHost">میزبان SMTP</label><label for="features_assistant">دستیار</label><label>بی‌نام</label>`;
    expect(fieldLabels(div)).toEqual({ smtpHost: "میزبان SMTP", features_assistant: "دستیار" });
    await act(async () => {});
  });
});
