// The sign-in page after a restore from a file (admin/pages/PackageRestore.tsx sends everyone to «/?restored=1»): it says
// so once and takes the notice off the address. Run: npx vitest run src/app/restoredNotice.test.tsx
import { afterEach, describe, expect, it, vi } from "vitest";
import { AuthProvider } from "./auth";
import { fakeApi, problem, renderRoutes, waitFor } from "@/modules/process/testing";

const meta = { app: { name: "روال", nameEn: "Raval", tagline: "", version: "1.0.0" }, org: { name: "بانک نمونه" }, firstRun: false, directory: false, sso: false };

afterEach(() => {
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  document.body.innerHTML = "";
});

describe("the sign-in page after a restore", () => {
  it("tells that the restore went through and takes the notice off the address", async () => {
    history.replaceState(null, "", "/?restored=1&x=2");
    fakeApi({ "GET /meta": () => meta, "GET /auth/me": () => problem(401, "unauthorized", "وارد شوید.") });
    const page = await renderRoutes([{ path: "/", element: <AuthProvider><div>app</div></AuthProvider> }], "/");
    await waitFor(() => page.div.textContent!.includes("نام کاربری"), "the sign-in page");
    expect(page.div.textContent).toContain("بازگردانی از فایل انجام شد؛ دوباره وارد شوید.");
    expect(location.search).toBe("?x=2");
    await page.unmount();
  });

  it("says nothing of it otherwise", async () => {
    fakeApi({ "GET /meta": () => meta, "GET /auth/me": () => problem(401, "unauthorized", "وارد شوید.") });
    const page = await renderRoutes([{ path: "/", element: <AuthProvider><div>app</div></AuthProvider> }], "/");
    await waitFor(() => page.div.textContent!.includes("نام کاربری"), "the sign-in page");
    expect(page.div.textContent).not.toContain("بازگردانی");
    await page.unmount();
  });
});
