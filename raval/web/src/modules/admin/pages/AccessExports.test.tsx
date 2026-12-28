// «Who has access to what» as files: the access reports, the separation-of-duties violations and the access reviews
// offer «خروجی اکسل», a download of the export endpoint with the filters the page shows; a review's decisions go to
// those who administer or audit access, not to the reviewer who only decides.
import { afterEach, describe, expect, it, vi } from "vitest";
import { AccessReport } from "../components/AccessReport";
import { ReviewDrawer } from "../components/Workflows";
import { ExportButton } from "../shared";
import { fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";

const auth = vi.hoisted(() => ({ codes: new Set<string>() }));
vi.mock("@/app/auth", () => ({
  useAuth: () => ({ can: (c: string) => auth.codes.has(c), canAny: (cs: string[]) => cs.some((c) => auth.codes.has(c)) }),
}));

const link = (text: string) => [...document.querySelectorAll<HTMLAnchorElement>("a")].find((a) => a.textContent?.includes(text));

describe("entitlement exports", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    auth.codes.clear();
    document.body.innerHTML = "";
  });

  it("downloads a principal's access for the principal the report shows", async () => {
    fakeApi({
      "GET /admin/access/principal": (_, q) => ({
        principal: { type: q.get("type"), id: q.get("id"), name: "کارمند خزانه" }, systemAdmin: false, active: true, global: [], items: [],
      }),
      "GET /permission-levels/catalog": () => [],
    });
    await renderRoutes([{ path: "/", element: <AccessReport type="group" id="g7" /> }], "/");
    await waitFor(() => !!link("خروجی اکسل"), "the export");
    expect(link("خروجی اکسل")!.getAttribute("href")).toBe("/api/admin/access/principal/export?type=group&id=g7");
  });

  it("offers a review's decisions to auditors, not to the reviewer alone", async () => {
    fakeApi({
      "GET /access-reviews/r1": () => ({
        id: "r1", name: "بازبینی فضای خزانه", kind: "securable", status: "open", reviewerName: "رئیس اداره", lines: [], canDecide: true,
      }),
    });
    auth.codes.add("audit_log");
    const page = await renderRoutes([{ path: "/", element: <ReviewDrawer id="r1" onClose={() => {}} /> }], "/");
    await waitFor(() => !!document.body.textContent?.includes("رئیس اداره"), "the review");
    expect(link("خروجی اکسل")!.getAttribute("href")).toBe("/api/admin/access-reviews/export?id=r1");
    await page.unmount();
    document.body.innerHTML = "";

    auth.codes.clear();
    await renderRoutes([{ path: "/", element: <ReviewDrawer id="r1" onClose={() => {}} /> }], "/");
    await waitFor(() => !!document.body.textContent?.includes("رئیس اداره"), "the review for its reviewer");
    expect(link("خروجی اکسل")).toBeUndefined();
  });

  it("leaves empty filters out of the file's address", async () => {
    await renderRoutes([{ path: "/", element: <ExportButton path="/admin/access-reviews/export" query={{ status: "", id: null, largeGroup: 0 }} /> }], "/");
    expect(link("خروجی اکسل")!.getAttribute("href")).toBe("/api/admin/access-reviews/export?largeGroup=0");
  });
});
