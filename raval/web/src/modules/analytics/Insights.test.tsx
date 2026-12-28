// The insights widget of the home page: without insights it says what they are and when they come, in the small look of
// the other widgets; an AI recommendation shows its bulb in the theme's purple.
// Run: npx vitest run src/modules/analytics/Insights.test.tsx
import { afterEach, describe, expect, it, vi } from "vitest";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { Insight } from "./api";
import { InsightsWidget, NO_INSIGHTS } from "./Insights";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const insight = (extra: Partial<Insight>): Insight => ({
  id: "n1", kind: "bottleneck", scope: { processId: "p1", processName: "درخواست تسهیلات" }, title: "گلوگاه در «بررسی اعتبار»",
  severity: "warning", createdAt: "2026-12-20T05:30:00Z", ...extra,
});

describe("the insights widget", () => {
  it("says when insights come instead of a large empty picture", async () => {
    const calls = fakeApi({ "GET /analytics/insights": () => [] });
    const page = await renderRoutes([{ path: "/", element: <InsightsWidget /> }], "/");
    await waitFor(() => !!page.div.querySelector(".ant-empty"), "the empty state");
    expect(calls[0].query.get("limit")).toBe("6");
    const empty = page.div.querySelector(".ant-empty")!;
    expect(empty.className).toContain("ant-empty-normal");
    expect(empty.querySelector(".ant-empty-description")!.textContent).toBe(NO_INSIGHTS);
    expect(NO_INSIGHTS).toContain("هر روز");
    await page.unmount();
  });

  it("lists insights, a recommendation with its bulb", async () => {
    fakeApi({
      "GET /analytics/insights": () => [
        insight({}),
        insight({ id: "n2", kind: "recommendation", severity: "info", title: "یک کارشناس دیگر به «بررسی اعتبار» بدهید" }),
      ],
    });
    const page = await renderRoutes([{ path: "/", element: <InsightsWidget /> }], "/");
    await waitFor(() => page.div.textContent!.includes("یک کارشناس دیگر"), "the insights");
    expect(page.div.querySelector(".ant-empty")).toBeNull();
    const bulbs = [...page.div.querySelectorAll<HTMLElement>(".anticon-bulb")];
    expect(bulbs).toHaveLength(1);
    // AntD's purple token (#722ED1), not a colour of the page's own
    expect(bulbs[0].style.color).toBe("rgb(114, 46, 209)");
    await page.unmount();
  });
});
