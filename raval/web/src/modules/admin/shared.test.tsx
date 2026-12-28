// The admin pages' shared pieces.
// Run: npx vitest run src/modules/admin/shared.test.tsx
import { describe, expect, it } from "vitest";
import { renderRoutes } from "@/modules/process/testing";
import { When } from "./shared";

describe("a time on the admin pages", () => {
  it("stays in one piece: a narrow column breaks neither «۳۸ دقیقه پیش» nor a date into lines", async () => {
    const at = new Date(Date.now() - 38 * 60_000).toISOString();
    const page = await renderRoutes([{
      path: "*",
      element: <p><When value={at} /><When value={at} time={false} /><When value={null} /></p>,
    }], "/");
    const [ago, date] = [...page.div.querySelectorAll<HTMLElement>("p > span")];
    expect(ago.textContent).toBe("۳۸ دقیقه پیش");
    expect(date.textContent).toMatch(/^[۰-۹]{4}\/[۰-۹]{2}\/[۰-۹]{2}$/);
    expect([ago.style.whiteSpace, date.style.whiteSpace]).toEqual(["nowrap", "nowrap"]);
    await page.unmount();
  });
});
