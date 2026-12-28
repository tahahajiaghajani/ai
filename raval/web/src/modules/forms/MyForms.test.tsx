// «فرم‌های من»: the home widget's empty state looks like the other widgets', and the form cards take the theme's accent.
// Run: npx vitest run src/modules/forms/MyForms.test.tsx
import { afterEach, describe, expect, it, vi } from "vitest";
import { ConfigProvider } from "antd";
import { theme } from "@/app/theme";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { FormSummary } from "./api";
import { MyForms, MyFormsWidget } from "./MyForms";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const form = (extra: Partial<FormSummary>): FormSummary => ({
  id: "f1", key: "leave", title: "درخواست مرخصی", kind: "form", status: "published", currentVersion: 1, workspaceId: "w1",
  workspaceName: "منابع انسانی", securableId: "s1", createdAt: "2026-12-01T08:00:00Z", updatedAt: "2026-12-01T08:00:00Z", permissions: ["submit"],
  ...extra,
});

describe("my forms", () => {
  it("says there is no form in the small look of the home page's widgets", async () => {
    fakeApi({ "GET /forms/mine": () => ({ forms: [], drafts: [], recent: [] }) });
    const page = await renderRoutes([{ path: "/", element: <MyFormsWidget /> }], "/");
    await waitFor(() => !!page.div.querySelector(".ant-empty"), "the empty state");
    const empty = page.div.querySelector(".ant-empty")!;
    expect(empty.className).toContain("ant-empty-normal");
    expect(empty.querySelector(".ant-empty-description")!.textContent).toBe("فرمی در دسترس نیست");
    await page.unmount();
  });

  it("colours the cards' icons with the theme's primary colour", async () => {
    fakeApi({ "GET /forms/mine": () => ({ forms: [form({}), form({ id: "f2", key: "people", title: "فهرست کارکنان", kind: "list" })], drafts: [], recent: [] }) });
    const page = await renderRoutes([{ path: "/forms", element: <ConfigProvider theme={theme}><MyForms /></ConfigProvider> }], "/forms");
    await waitFor(() => page.div.textContent!.includes("فهرست کارکنان"), "the forms");
    const icons = [...page.div.querySelectorAll<HTMLElement>(".anticon-form, .anticon-database")];
    expect(icons).toHaveLength(2);
    // #4263eb, the brand's primary (app/theme.ts), not the first look's #1f4e8c
    for (const icon of icons) expect(icon.style.color).toBe("rgb(66, 99, 235)");
    await page.unmount();
  });
});
