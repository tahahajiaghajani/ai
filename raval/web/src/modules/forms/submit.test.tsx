// «ثبت» on a form's own page is offered as its fill page decides (the server's canSubmit): a case form, whose records come only
// through its process, offers its starters none — neither in the workspace's forms tab nor on its records page — and its title
// opens their own records, not a fill page that refuses them. Run: npx vitest run src/modules/forms/submit.test.tsx
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Workspace } from "@/app/modules";
import { click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";
import type { FormSummary } from "./api";
import { WorkspaceForms } from "./MyForms";
import { RecordsPage } from "./RecordsPage";

vi.mock("./ImportWizard", () => ({ ImportWizard: () => null }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const STARTER = ["browse", "add", "comment", "start", "ai"];

const form = (over: Partial<FormSummary> = {}): FormSummary => ({
  id: "f1", key: "leave", title: "درخواست مرخصی", kind: "form", status: "published", currentVersion: 2, workspaceId: "w1", workspaceName: "منابع انسانی",
  securableId: "s1", createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-01T08:00:00Z", permissions: STARTER, canSubmit: false, ...over,
});
const caseForm = form();
const openForm = form({ id: "f2", key: "suggestion", title: "صندوق پیشنهادها", securableId: "s2", canSubmit: true });

const ws: Workspace = { id: "w1", securableId: "ws1", key: "hr", name: "منابع انسانی", permissions: ["browse", "add"] };
const routes = [
  { path: "/", element: <WorkspaceForms ws={ws} /> },
  { path: "/forms/:id/records", element: <RecordsPage /> },
  { path: "/forms/:key/new", element: <p>صفحهٔ ثبت</p> },
];
const server = (f: FormSummary) => ({
  [`GET /forms/${f.id}`]: () => ({ form: f, schema: { components: [{ type: "text", key: "name", label: "نام" }] }, settings: {}, versions: 2, draftChanged: false }),
  [`GET /forms/${f.id}/fields`]: () => [{ key: "name", label: "نام", type: "text", sensitive: false, system: false, filterable: true }],
  [`GET /forms/${f.id}/views`]: () => [],
  [`POST /forms/${f.id}/records/query`]: () => ({ items: [], total: 0, page: 1, pageSize: 50 }),
});

const buttons = (root: ParentNode, text: string) => [...root.querySelectorAll("button")].filter((b) => b.textContent?.trim() === text);
const row = (root: ParentNode, id: string) => root.querySelector<HTMLElement>(`tr[data-row-key="${id}"]`)!;

describe("submitting on a form's own page", () => {
  it("the forms tab offers «ثبت» on a form filled on its page, and none on a case form, whose title opens the starter's own records", async () => {
    fakeApi({ "GET /forms": () => [caseForm, openForm], ...server(caseForm), ...server(openForm) });
    const page = await renderRoutes(routes, "/");
    await waitFor(() => !!row(page.div, "f2"), "the forms");
    expect(buttons(row(page.div, "f1"), "ثبت")).toHaveLength(0);
    expect(buttons(row(page.div, "f1"), "رکوردها")).toHaveLength(1);
    expect(buttons(row(page.div, "f2"), "ثبت")).toHaveLength(1);

    await click(row(page.div, "f1").querySelector("a")!);
    await waitFor(() => !!page.div.querySelector(".raval-page-header h4")?.textContent?.includes("درخواست مرخصی"), "the case form's records page");
    expect(page.div.textContent).not.toContain("صفحهٔ ثبت");
    // its records page offers no «ثبت جدید» either
    expect(buttons(page.div.querySelector(".raval-page-header")!, "ثبت جدید")).toHaveLength(0);
    await page.unmount();
  }, 30_000);

  it("the title of a form filled on its page opens its fill page, and its records page offers «ثبت جدید»", async () => {
    fakeApi({ "GET /forms": () => [caseForm, openForm], ...server(caseForm), ...server(openForm) });
    const page = await renderRoutes(routes, "/");
    await waitFor(() => !!row(page.div, "f2"), "the forms");
    await click(row(page.div, "f2").querySelector("a")!);
    await waitFor(() => page.div.textContent!.includes("صفحهٔ ثبت"), "the fill page");
    await page.unmount();

    fakeApi({ ...server(openForm) });
    const records = await renderRoutes(routes, "/forms/f2/records");
    await waitFor(() => !!records.div.querySelector(".raval-page-header h4")?.textContent?.includes("صندوق پیشنهادها"), "the records page");
    expect(buttons(records.div.querySelector(".raval-page-header")!, "ثبت جدید")).toHaveLength(1);
    await records.unmount();
  }, 30_000);
});
