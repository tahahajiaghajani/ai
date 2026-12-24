// The thin «نسخهٔ نمایشی» banner (docs/spec/DEMO.md §3): only while demo mode is on, with the settings' notice.
// Run: npx vitest run src/app/demo
import { afterEach, describe, expect, it, vi } from "vitest";
import { DemoBanner } from "./DemoBanner";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";

describe("the demo banner", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows nothing while demo mode is off", async () => {
    const calls = fakeApi({});
    const page = await renderRoutes([{ path: "*", element: <DemoBanner /> }], "/");
    await waitFor(() => calls.some((c) => c.path === "/auth/demo"), "the question");
    await waitFor(() => !page.client.isFetching(), "the answer");
    expect(page.div.querySelector("[role=status]")).toBeNull();
    expect(page.div.textContent).toBe("");
    await page.unmount();
  });

  it("says it is the demo version, with the notice", async () => {
    fakeApi({ "GET /auth/demo": () => ({ notice: "همهٔ نام‌ها و داده‌ها ساختگی‌اند.", accounts: [] }) });
    const page = await renderRoutes([{ path: "*", element: <DemoBanner /> }], "/");
    await waitFor(() => !!page.div.querySelector("[role=status]"), "the banner");
    expect(page.div.querySelector("[role=status]")!.textContent).toBe("نسخهٔ نمایشی — همهٔ نام‌ها و داده‌ها ساختگی‌اند.");
    await page.unmount();
  });

  it("is only the words without a notice", async () => {
    fakeApi({ "GET /auth/demo": () => ({ notice: null, accounts: [] }) });
    const page = await renderRoutes([{ path: "*", element: <DemoBanner /> }], "/");
    await waitFor(() => !!page.div.querySelector("[role=status]"), "the banner");
    expect(page.div.querySelector("[role=status]")!.textContent).toBe("نسخهٔ نمایشی");
    await page.unmount();
  });
});
