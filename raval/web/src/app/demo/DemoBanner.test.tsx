// The thin «نسخهٔ نمایشی» banner (docs/spec/DEMO.md §3): only while demo mode is on, with the settings' notice — and the
// title once, also when the notice starts with it.
// Run: npx vitest run src/app/demo
import { afterEach, describe, expect, it, vi } from "vitest";
import { DemoBanner } from "./DemoBanner";
import { noticeAfterTitle } from "./demo";
import { setEdition } from "@/app/edition";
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

  it("asks nothing in the web edition, which has no demo mode", async () => {
    setEdition("web");
    try {
      const calls = fakeApi({});
      const page = await renderRoutes([{ path: "*", element: <DemoBanner /> }], "/");
      await waitFor(() => page.client.getQueryState(["demo"])?.status === "success", "the answer");
      expect(calls).toEqual([]);
      expect(page.div.textContent).toBe("");
      await page.unmount();
    } finally {
      setEdition("server");
    }
  });

  it("says it is the demo version, with the notice", async () => {
    fakeApi({ "GET /auth/demo": () => ({ notice: "همهٔ نام‌ها و داده‌ها ساختگی‌اند.", accounts: [] }) });
    const page = await renderRoutes([{ path: "*", element: <DemoBanner /> }], "/");
    await waitFor(() => !!page.div.querySelector("[role=status]"), "the banner");
    expect(page.div.querySelector("[role=status]")!.textContent).toBe("نسخهٔ نمایشی — همهٔ نام‌ها و داده‌ها ساختگی‌اند.");
    await page.unmount();
  });

  it("says the title once when the notice starts with it", async () => {
    fakeApi({ "GET /auth/demo": () => ({ notice: "نسخهٔ نمایشی — همهٔ نام‌ها و داده‌ها ساختگی‌اند", accounts: [] }) });
    const page = await renderRoutes([{ path: "*", element: <DemoBanner /> }], "/");
    await waitFor(() => !!page.div.querySelector("[role=status]"), "the banner");
    expect(page.div.querySelector("[role=status]")!.textContent).toBe("نسخهٔ نمایشی — همهٔ نام‌ها و داده‌ها ساختگی‌اند");
    await page.unmount();
  });

  it("finds the title however it is written, and only the title", () => {
    expect(noticeAfterTitle("نسخهٔ نمایشی — همهٔ نام‌ها ساختگی‌اند")).toBe("همهٔ نام‌ها ساختگی‌اند");
    expect(noticeAfterTitle("  نسخه نمایشی: داده‌ها ساختگی‌اند ")).toBe("داده‌ها ساختگی‌اند");
    expect(noticeAfterTitle("نسخه‌ی نمایشی - داده‌ها ساختگی‌اند")).toBe("داده‌ها ساختگی‌اند");
    expect(noticeAfterTitle("نسخۀ نمایشی، داده‌ها ساختگی‌اند")).toBe("داده‌ها ساختگی‌اند");
    // the title alone, or with only a dash after it, leaves nothing
    expect(noticeAfterTitle("نسخهٔ نمایشی")).toBeNull();
    expect(noticeAfterTitle("نسخهٔ نمایشی —")).toBeNull();
    expect(noticeAfterTitle("  ")).toBeNull();
    expect(noticeAfterTitle(null)).toBeNull();
    // a notice that only begins with the same letters, or names the title later, stays whole
    expect(noticeAfterTitle("نسخهٔ نمایشی‌ها جداست")).toBe("نسخهٔ نمایشی‌ها جداست");
    expect(noticeAfterTitle("این نسخهٔ نمایشی است")).toBe("این نسخهٔ نمایشی است");
  });

  it("is only the words without a notice", async () => {
    fakeApi({ "GET /auth/demo": () => ({ notice: null, accounts: [] }) });
    const page = await renderRoutes([{ path: "*", element: <DemoBanner /> }], "/");
    await waitFor(() => !!page.div.querySelector("[role=status]"), "the banner");
    expect(page.div.querySelector("[role=status]")!.textContent).toBe("نسخهٔ نمایشی");
    await page.unmount();
  });
});
