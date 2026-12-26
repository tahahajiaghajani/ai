// A record of an older version of its form as people meet it: the record page says so and moves it (a renamed field's
// value into its new field, a value for a field the current version added), edits a list item on the current version, and
// tells a version published meanwhile apart from someone else's change; the bulk menu's dialog sends one mapping and the
// values for all the records. Run: npx vitest run src/modules/forms/upgrade
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, problem, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import type { RecordView } from "../api";
import { RecordPage } from "../RecordPage";
import { BulkUpgradeDialog } from "./BulkUpgradeDialog";
import type { UpgradePlan, UpgradePreview } from "./upgrade";

vi.mock("@/app/modules", () => ({ allRecordPanels: () => [] }));
vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
// the record page's «چاپ» reads who is signed in (a record of their own prints without export rights)
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u-reader" } }, can: () => true, canAny: () => true }) }));
vi.mock("@/components/PermissionsPanel", () => ({ PermissionsPanel: () => null }));
vi.mock("../FillPage", () => ({ ExtractModal: () => null }));
vi.mock("../collab", () => ({
  ActivityStream: () => null, AttachmentsPanel: () => null, LinksPanel: () => null, WatchButton: () => null,
  collabKeys: { watchers: (r: string) => ["record-watchers", r], attachments: (r: string) => ["record-attachments", r] },
}));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const R = "/forms/f1/records/r1";

const V1 = { components: [{ type: "text", key: "name", label: "نام" }, { type: "textarea", key: "note", label: "یادداشت" }] };
const V2 = {
  components: [
    { type: "text", key: "name", label: "نام" },
    { type: "textarea", key: "description", label: "شرح" },
    { type: "radio", key: "channel", label: "کانال", required: true, options: [{ value: "branch", label: "حضوری" }, { value: "web", label: "اینترنتی" }] },
  ],
};

const view = (upgrade: RecordView["upgrade"], kind = "form"): RecordView => ({
  record: {
    id: "r1", formId: "f1", formVersion: 1, number: "LN-7", title: "وام علی", status: "submitted", version: 3, data: { name: "علی", note: "شعبهٔ مرکزی" },
    createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-02T08:00:00Z", uniquePermissions: false,
  },
  form: { id: "f1", key: "loans", title: "وام‌ها", kind, securableId: "s1", currentVersion: 2 },
  schema: V1 as any,
  masked: [],
  fieldAccess: {},
  permissions: { edit: true, delete: false, restore: false, comment: true, history: false, share: false, managePermissions: true, export: false, viewSensitive: false, design: false },
  upgrade,
});

const preview: UpgradePreview = {
  from: 1, to: 2, schema: V2 as any, data: { name: "علی" }, masked: [], fieldAccess: {},
  dropped: [{ key: "note", label: "یادداشت", type: "textarea", family: "value", sensitive: false }],
  added: [{ key: "description", label: "شرح", type: "textarea", family: "value", sensitive: false }, { key: "channel", label: "کانال", type: "radio", family: "value", sensitive: false }],
  refused: {}, errors: { channel: ["«کانال» لازم است."] }, canMove: true, inCase: false,
};

const routes = [{ path: "/forms/:id/records/:rid", element: <RecordPage /> }];

const buttonWith = (root: ParentNode, text: string) => {
  const b = [...root.querySelectorAll("button")].find((x) => x.textContent?.replace(/\s/g, "") === text.replace(/\s/g, ""));
  if (!b) throw new Error(`no button «${text}»`);
  return b as HTMLButtonElement;
};
const modal = () => [...document.querySelectorAll<HTMLElement>(".ant-modal")].find((m) => m.textContent?.includes("انتقال به نسخهٔ"))!;

/** The options of this select's own dropdown. */
function options(select: Element) {
  const input = select.querySelector("input");
  const id = input?.getAttribute("aria-controls") ?? input?.getAttribute("aria-owns");
  const dropdown = id ? document.getElementById(id)?.closest(".ant-select-dropdown") : null;
  return [...(dropdown?.querySelectorAll<HTMLElement>(".ant-select-item-option") ?? [])];
}
async function pick(select: Element, label: string) {
  if (options(select).length === 0) await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  await waitFor(() => options(select).length > 0, "the options");
  const option = options(select).find((o) => o.textContent?.includes(label));
  if (!option) throw new Error(`no option «${label}»`);
  await click(option);
}
const radio = (root: ParentNode, label: string) =>
  [...root.querySelectorAll<HTMLLabelElement>("label.ant-radio-wrapper")].find((l) => l.textContent?.includes(label))!.querySelector("input")!;

describe("a record of an older version", () => {
  it("is moved with a renamed field's value and a value for a field the current version added", async () => {
    const calls = fakeApi({
      [`GET ${R}`]: () => view({ from: 1, to: 2, canMove: true, onEdit: false }),
      [`GET ${R}/upgrade`]: () => preview,
      [`POST ${R}/upgrade`]: () => ({ moved: true, version: 4, formVersion: 2, number: "LN-7" }),
    });
    const page = await renderRoutes(routes, R);
    await waitFor(() => page.div.textContent!.includes("این رکورد با نسخهٔ ۱ فرم ثبت شده است؛ نسخهٔ فعلی ۲ است."), "the note");
    // a form's edits keep the record's version: nothing says an edit moves it
    expect(page.div.textContent).not.toContain("با ویرایش، رکورد به نسخهٔ فعلی منتقل می‌شود.");

    await click(buttonWith(page.div, "انتقال به نسخهٔ فعلی"));
    await waitFor(() => !!modal()?.textContent?.includes("فیلدهایی که در نسخهٔ فعلی نیستند"), "the dialog");
    const dialog = modal();
    expect(dialog.textContent).toContain("انتقال به نسخهٔ ۲ فرم");
    expect(dialog.textContent).toContain("شعبهٔ مرکزی");               // the value the dropped field holds
    expect(dialog.textContent).toContain("«کانال» لازم است.");          // the current version's rules, checked first
    await pick(dialog.querySelector(".ant-table .ant-select")!, "شرح");
    await click(radio(dialog, "اینترنتی"));
    await click(buttonWith(dialog, "انتقال"));

    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === `${R}/upgrade`), "the move");
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({
      mapping: [{ from: "note", to: "description" }], values: { channel: "web" }, version: 3, formVersion: 2,
    });
    await page.unmount();
  }, 30_000);

  it("of a list is edited on the current version and saved under it", async () => {
    const calls = fakeApi({
      [`GET ${R}`]: () => view({ from: 1, to: 2, canMove: true, onEdit: true }, "list"),
      [`GET ${R}/upgrade`]: () => ({ ...preview, data: { name: "علی", channel: "branch" }, errors: {} }),
      [`PUT ${R}`]: () => ({ version: 4 }),
    });
    const page = await renderRoutes(routes, R);
    await waitFor(() => page.div.textContent!.includes("با ویرایش، رکورد به نسخهٔ فعلی منتقل می‌شود."), "the note");
    await click(buttonWith(page.div, "ویرایش"));
    await waitFor(() => page.div.textContent!.includes("شرح") && page.div.textContent!.includes("کانال"), "the current version's form");
    expect(page.div.textContent).toContain("با ذخیره، رکورد به نسخهٔ فعلی منتقل می‌شود.");
    const description = page.div.querySelector<HTMLTextAreaElement>("textarea")!;
    await act(async () => typeInto(description, "از شعبه"));
    await click(buttonWith(page.div, "ذخیره"));

    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    expect(calls.find((c) => c.method === "PUT")!.body).toEqual({
      data: { name: "علی", channel: "branch", description: "از شعبه" }, version: 3, formVersion: 2,
    });
    await page.unmount();
  }, 30_000);

  it("is not saved over a version published while it was edited", async () => {
    fakeApi({
      [`GET ${R}`]: () => view({ from: 1, to: 2, canMove: true, onEdit: true }, "list"),
      [`GET ${R}/upgrade`]: () => ({ ...preview, data: { name: "علی", channel: "branch" }, errors: {} }),
      [`PUT ${R}`]: () => problem(409, "form_version_changed", "نسخهٔ تازه‌تری از این فرم منتشر شده است."),
    });
    const page = await renderRoutes(routes, R);
    await waitFor(() => page.div.textContent!.includes("با ویرایش"), "the note");
    await click(buttonWith(page.div, "ویرایش"));
    await waitFor(() => page.div.textContent!.includes("شرح"), "the current version's form");
    await click(buttonWith(page.div, "ذخیره"));
    await waitFor(() => document.body.textContent!.includes("در این فاصله نسخهٔ تازه‌تری از فرم منتشر شده است."), "the refusal");
    expect(document.body.textContent).not.toContain("شخص دیگری");
    await page.unmount();
  }, 30_000);
});

describe("a bulk move", () => {
  const plan: UpgradePlan = {
    current: 3,
    versions: [{ version: 1, count: 12 }, { version: 2, count: 3 }],
    dropped: [{ key: "note", label: "یادداشت", type: "textarea", family: "value", sensitive: false, versions: [1, 2] }],
    added: [
      { key: "description", label: "شرح", type: "textarea", family: "value", sensitive: false, versions: [1, 2], computed: false, editable: true, required: false },
      { key: "channel", label: "کانال", type: "radio", family: "value", sensitive: false, versions: [1], computed: false, editable: true, required: true },
    ],
  };

  it("counts the records by version and sends one mapping and the values for all of them", async () => {
    fakeApi({ "GET /forms/f1/upgrade": () => plan });
    const runs: unknown[] = [];
    const form = {
      id: "f1", key: "loans", title: "وام‌ها", kind: "list" as const, status: "published" as const, currentVersion: 3, workspaceId: "w1", securableId: "s1",
      createdAt: "", updatedAt: "", permissions: ["view", "edit"],
    };
    const page = await renderRoutes([{
      path: "/", element: <BulkUpgradeDialog form={form} fields={V2.components as any} count={15} busy={false} onCancel={() => {}} onRun={(v) => runs.push(v)} />,
    }], "/");
    await waitFor(() => !!modal()?.textContent?.includes("۱۲ رکورد با نسخهٔ ۱، ۳ رکورد با نسخهٔ ۲"), "the counts");
    const dialog = modal();
    expect(dialog.textContent).toContain("نسخه‌های ۱ و ۲");
    expect(dialog.textContent).toContain("رکوردهای ثبت‌شده بدون «کانال» منتقل نمی‌شوند.");
    await pick(dialog.querySelector(".ant-table .ant-select")!, "شرح");
    await click(radio(dialog, "حضوری"));
    expect(dialog.textContent).not.toContain("منتقل نمی‌شوند");
    await click(buttonWith(dialog, "انتقال"));
    expect(runs).toEqual([{ mapping: [{ from: "note", to: "description" }], values: { channel: "branch" } }]);
    await page.unmount();
  }, 30_000);
});
