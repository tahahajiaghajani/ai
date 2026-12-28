// Prints of records: «چاپ» on a record asks the server for the PDF (the form's default template, or one chosen) and saves
// the file it names — for whoever has «خروجی و چاپ» or owns the record, in an archived workspace too (a print is a read) —
// and lists the prints kept, each file only where the server allows it; the designer's «قالب‌های چاپ» makes, checks, previews and deletes
// templates; the page a print's QR opens checks it without the session's cookie and shows no value of the record.
// Run: npx vitest run src/modules/forms/print
import { act } from "react";
import { Button, ConfigProvider, message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import type { FormSchema } from "@/components/forms/schema";
import type { PrintTemplate, RecordPrint, Verification } from "./api";
import { PrintMenu } from "./PrintMenu";
import { PrintTemplates } from "./PrintTemplates";
import { VerifyPage } from "./VerifyPage";

vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { user: { id: "u-me", displayName: "کارشناس" } } }) }));

/** The files saved, by the name the server gave them. */
const saved: string[] = [];

const theme = (el: React.ReactNode) => <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}>{el}</ConfigProvider>;

const templates: PrintTemplate[] = [
  { id: "t1", name: "نامهٔ تأیید", isDefault: true, body: { orientation: "portrait", blocks: [{ type: "heading", text: "{{$title}}" }] }, updatedAt: "2026-11-20T08:00:00Z" },
  { id: "t2", name: "رسید", isDefault: false, body: { orientation: "landscape", blocks: [{ type: "fields" }, { type: "divider" }] }, updatedAt: "2026-11-21T08:00:00Z" },
];

/** The PDFs the page asks for (POST …/print, …/preview): their path and body, answered with a file named `name`, or refused. */
function pdfFiles(name: string, refuse?: { status: number; body: unknown }) {
  const files: { path: string; body: any }[] = [];
  const inner = globalThis.fetch;
  vi.stubGlobal("fetch", async (input: string, init?: RequestInit) => {
    const url = new URL(input, "http://raval.test");
    if (!/\/(print|preview)$/.test(url.pathname)) return inner(input, init);
    files.push({ path: url.pathname.replace(/^\/api/, ""), body: JSON.parse(String(init?.body)) });
    if (refuse) return { ok: false, status: refuse.status, json: async () => refuse.body, text: async () => JSON.stringify(refuse.body) };
    return {
      ok: true, status: 200, blob: async () => new Blob(["%PDF-1.7"], { type: "application/pdf" }),
      headers: new Headers({ "Content-Disposition": `attachment; filename*=UTF-8''${encodeURIComponent(name)}` }),
    };
  });
  return files;
}

const menuItems = () => [...document.querySelectorAll<HTMLElement>(".ant-dropdown:not(.ant-dropdown-hidden) .ant-dropdown-menu-item")];
const menuItem = (label: string) => menuItems().find((i) => i.textContent === label);

async function openMenu(root: HTMLElement, label: string) {
  await click(button(root, label));
  await waitFor(() => menuItems().length > 0, "the menu");
}

beforeEach(() => {
  saved.length = 0;
  Object.assign(URL, { createObjectURL: () => "blob:print", revokeObjectURL: () => {} });
  // a file saved is a click on a link that names it (download); any other link is clicked as usual
  const follow = HTMLElement.prototype.click;
  vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
    if (this.download) saved.push(this.download);
    else follow.call(this);
  });
  // the toasts render through their own React root: record them instead
  vi.spyOn(message, "error").mockImplementation((() => Promise.resolve(true)) as any);
  vi.spyOn(message, "success").mockImplementation((() => Promise.resolve(true)) as any);
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const menu = (props: Partial<React.ComponentProps<typeof PrintMenu>> = {}) =>
  theme(<PrintMenu formId="f1" recordId="r1" ownerId="u-other" canExport {...props}><Button>چاپ</Button></PrintMenu>);

describe("a record's «چاپ»", () => {
  it("is for whoever has «خروجی و چاپ» or owns the record", async () => {
    fakeApi({ "GET /forms/f1/print-templates": () => templates });
    const none = await renderRoutes([{ path: "/", element: menu({ canExport: false }) }], "/");
    expect(none.div.querySelector("button")).toBeNull();
    await none.unmount();
    const owner = await renderRoutes([{ path: "/", element: menu({ canExport: false, ownerId: "u-me" }) }], "/");
    expect(button(owner.div, "چاپ")).toBeTruthy();
    await owner.unmount();
  });

  it("prints by the form's default template or one chosen, and saves the file the server makes", async () => {
    const calls = fakeApi({ "GET /forms/f1/print-templates": () => templates });
    const files = pdfFiles("درخواست تسهیلات LN-1405-0007.pdf");
    const page = await renderRoutes([{ path: "/", element: menu() }], "/");
    await waitFor(() => calls.some((c) => c.path === "/forms/f1/print-templates"), "the templates");
    await openMenu(page.div, "چاپ");
    await waitFor(() => !!menuItem("چاپ با «نامهٔ تأیید»"), "the templates in the menu");
    expect(menuItems().map((i) => i.textContent)).toEqual(["چاپ با «نامهٔ تأیید»", "چاپ با «رسید»", "چاپ‌های پیشین"]);
    await click(menuItem("چاپ با «نامهٔ تأیید»")!);
    await waitFor(() => saved.length === 1, "the file");
    // no template named: the server prints by the form's default (it decides, as it does for every print)
    expect(files[0]).toEqual({ path: "/forms/f1/records/r1/print", body: { templateId: null } });
    expect(saved).toEqual(["درخواست تسهیلات LN-1405-0007.pdf"]);

    await waitFor(() => !button(page.div, "چاپ").classList.contains("ant-btn-loading"), "the first print done");
    await openMenu(page.div, "چاپ");
    await click(menuItem("چاپ با «رسید»")!);
    await waitFor(() => saved.length === 2, "the second file");
    expect(files[1]).toEqual({ path: "/forms/f1/records/r1/print", body: { templateId: "t2" } });
    await page.unmount();
  });

  it("without a template prints every field; refused, is a message and nothing is saved", async () => {
    fakeApi({ "GET /forms/f1/print-templates": () => [] });
    const files = pdfFiles("x.pdf", { status: 403, body: { status: 403, code: "forbidden", title: "اجازهٔ چاپ این رکورد را ندارید." } });
    const page = await renderRoutes([{ path: "/", element: menu() }], "/");
    await openMenu(page.div, "چاپ");
    expect(menuItems().map((i) => i.textContent)).toEqual(["چاپ همهٔ فیلدها", "چاپ‌های پیشین"]);
    await click(menuItem("چاپ همهٔ فیلدها")!);
    await waitFor(() => vi.mocked(message.error).mock.calls.length === 1, "the refusal");
    expect(vi.mocked(message.error).mock.calls[0][0]).toBe("اجازهٔ چاپ این رکورد را ندارید.");
    expect(files).toHaveLength(1);
    expect(saved).toEqual([]);
    await page.unmount();
  });

  it("lists the prints kept, each file only where the server allows it", async () => {
    const prints: RecordPrint[] = [
      { id: "p2", templateName: "نامهٔ تأیید", recordVersion: 3, current: true, printedAt: "2026-12-01T06:30:00Z", printedByName: "کارشناس", canDownload: true, blobId: "b2" },
      { id: "p1", templateName: null, recordVersion: 1, current: false, printedAt: "2026-11-01T06:30:00Z", printedByName: "مدیر سامانه", canDownload: false, blobId: null },
    ];
    const calls = fakeApi({ "GET /forms/f1/print-templates": () => templates, "GET /forms/f1/records/r1/prints": () => prints });
    const page = await renderRoutes([{ path: "/", element: menu() }], "/");
    await waitFor(() => calls.some((c) => c.path === "/forms/f1/print-templates"), "the templates");
    await openMenu(page.div, "چاپ");
    await waitFor(() => !!menuItem("چاپ با «نامهٔ تأیید»"), "the templates in the menu");
    expect(menuItems().map((i) => i.textContent)).toEqual(["چاپ با «نامهٔ تأیید»", "چاپ با «رسید»", "چاپ‌های پیشین"]);
    await click(menuItem("چاپ‌های پیشین")!);
    const rows = () => [...document.querySelectorAll<HTMLElement>(".ant-drawer .ant-list-item")];
    await waitFor(() => rows().length === 2, "the prints");
    expect(rows()[0].textContent).toContain("نامهٔ تأیید");
    expect(rows()[0].textContent).toContain("نسخهٔ کنونی");
    expect(rows()[0].querySelector("a")!.getAttribute("href")).toBe("/api/files/b2?download=true");
    expect(rows()[1].textContent).toContain("همهٔ فیلدها");
    expect(rows()[1].textContent).toContain("نسخهٔ ۱");
    expect(rows()[1].querySelector("a")).toBeNull();
    await page.unmount();
  });
});

const schema: FormSchema = {
  components: [
    { type: "text", key: "customer", label: "نام مشتری" },
    { type: "grid", key: "items", label: "اقلام", components: [{ type: "text", key: "title", label: "شرح" }] },
  ],
};

/** The fake api with one call answered by the server's checks (422, field by field). */
function checked(key: string, errors: Record<string, string[]>) {
  const inner = globalThis.fetch;
  vi.stubGlobal("fetch", async (input: string, init?: RequestInit) => {
    const path = new URL(input, "http://raval.test").pathname.replace(/^\/api/, "");
    if (`${init?.method ?? "GET"} ${path}` !== key) return inner(input, init);
    const body = { status: 422, code: "validation", title: "قالب چاپ درست نیست.", errors };
    return { ok: false, status: 422, text: async () => JSON.stringify(body) };
  });
}

describe("the designer's «قالب‌های چاپ»", () => {
  it("lists the templates and makes one: checked by the server, block by block, then kept", async () => {
    const calls = fakeApi({ "GET /forms/f1/print-templates": () => templates, "POST /forms/f1/print-templates": () => ({ id: "t3" }) });
    const page = await renderRoutes([{ path: "/", element: theme(<PrintTemplates formId="f1" schema={schema} />) }], "/");
    await waitFor(() => page.div.querySelectorAll(".ant-list-item").length === 2, "the templates");
    expect(page.div.querySelector(".ant-list-item")!.textContent).toContain("پیش‌فرض");

    await click(button(page.div, "قالب تازه"));
    const drawer = () => document.querySelector<HTMLElement>(".ant-drawer")!;
    await waitFor(() => !!drawer()?.querySelector('input[aria-label="نام قالب"]'), "the drawer");
    // a new template starts as the layout printed without one: the record's title, then its fields
    expect([...drawer().querySelectorAll(".ant-card-head-title")].map((t) => t.textContent)).toEqual(["عنوان", "فیلدها"]);
    await act(async () => typeInto(drawer().querySelector<HTMLInputElement>('input[aria-label="نام قالب"]')!, "نامهٔ پرداخت"));
    // one more block: signature boxes
    await click(button(drawer(), "افزودن بخش"));
    await waitFor(() => !!menuItem("جای امضا"), "the kinds of block");
    await click(menuItem("جای امضا")!);
    await waitFor(() => drawer().querySelectorAll(".ant-card").length === 3, "the new block");

    checked("POST /forms/f1/print-templates", { "blocks[2].labels": ["یک تا ۴ جای امضا لازم است."] });
    await click(button(drawer(), "ذخیره"));
    await waitFor(() => !!drawer().querySelector(".ant-typography-danger"), "the server's check");
    const cards = drawer().querySelectorAll(".ant-card");
    expect(cards[2].textContent).toContain("یک تا ۴ جای امضا لازم است.");
    expect(cards[0].querySelector(".ant-typography-danger")).toBeNull();
    expect(vi.mocked(message.error).mock.calls[0][0]).toBe("قالب چاپ درست نیست. یک تا ۴ جای امضا لازم است.");

    // the block removed, saved
    vi.unstubAllGlobals();
    const kept = fakeApi({ "GET /forms/f1/print-templates": () => templates, "POST /forms/f1/print-templates": () => ({ id: "t3" }) });
    await click(cards[2].querySelector<HTMLElement>(".ant-card-extra button.ant-btn-dangerous")!);
    await click(button(drawer(), "ذخیره"));
    await waitFor(() => kept.some((c) => c.method === "POST"), "the save");
    expect(kept.find((c) => c.method === "POST")!.body).toEqual({
      name: "نامهٔ پرداخت", isDefault: false,
      body: { orientation: "portrait", blocks: [{ type: "heading", text: "{{$title}}" }, { type: "fields" }] },
    });
    await waitFor(() => !document.querySelector('input[aria-label="نام قالب"]'), "the drawer closed");
    expect(calls.filter((c) => c.method !== "GET")).toEqual([]);
    await page.unmount();
  });

  it("previews a template as the server draws it, and changes or deletes one", async () => {
    const calls = fakeApi({
      "GET /forms/f1/print-templates": () => templates,
      "PUT /forms/f1/print-templates/t2": () => ({ id: "t2" }),
      "DELETE /forms/f1/print-templates/t2": () => ({ ok: true }),
    });
    const files = pdfFiles("درخواست تسهیلات پیش‌نمایش.pdf");
    const page = await renderRoutes([{ path: "/", element: theme(<PrintTemplates formId="f1" schema={schema} />) }], "/");
    await waitFor(() => page.div.querySelectorAll(".ant-list-item").length === 2, "the templates");
    const design = () => [...page.div.querySelectorAll<HTMLElement>(".ant-list-item")][1].querySelector<HTMLElement>(".ant-list-item-action a")!;
    await click(design());
    const drawer = () => document.querySelector<HTMLElement>(".ant-drawer")!;
    await waitFor(() => !!drawer()?.querySelector('input[aria-label="نام قالب"]'), "the drawer");
    expect(drawer().querySelector<HTMLInputElement>('input[aria-label="نام قالب"]')!.value).toBe("رسید");

    await click(button(drawer(), "پیش‌نمایش"));
    await waitFor(() => saved.length === 1, "the preview");
    expect(files[0]).toEqual({ path: "/forms/f1/print-templates/preview", body: { body: templates[1].body } });
    expect(saved).toEqual(["درخواست تسهیلات پیش‌نمایش.pdf"]);

    await act(async () => typeInto(drawer().querySelector<HTMLInputElement>('input[aria-label="نام قالب"]')!, "رسید پرداخت"));
    await click(button(drawer(), "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the change");
    expect(calls.find((c) => c.method === "PUT")!.body).toEqual({ name: "رسید پرداخت", isDefault: false, body: templates[1].body });

    await click(design());
    await waitFor(() => !!drawer()?.querySelector('input[aria-label="نام قالب"]'), "the drawer again");
    await click(button(drawer(), "حذف"));
    const confirm = () => document.querySelector<HTMLElement>(".ant-popconfirm .ant-btn-primary");
    await waitFor(() => !!confirm(), "the confirmation");
    await click(confirm()!);
    await waitFor(() => calls.some((c) => c.method === "DELETE"), "the deletion");
    expect(calls.find((c) => c.method === "DELETE")!.path).toBe("/forms/f1/print-templates/t2");
    await page.unmount();
  });
});

describe("the page a print's QR opens", () => {
  /** Answers GET /api/verify/{token}; returns how each request was sent. */
  function verifying(answer: Verification) {
    const sent: { path: string; credentials?: RequestCredentials }[] = [];
    vi.stubGlobal("fetch", async (input: string, init?: RequestInit) => {
      sent.push({ path: new URL(input, "http://raval.test").pathname, credentials: init?.credentials });
      return { ok: true, status: 200, text: async () => JSON.stringify(answer) };
    });
    return sent;
  }
  const genuine: Verification = {
    valid: true, organization: "بانک نمونه", form: "درخواست تسهیلات", number: "LN-1405-0007", printedAt: "2026-12-01T06:30:00Z",
    printedAtText: "۱۴۰۵/۰۹/۱۰ ۱۰:۰۰", recordVersion: 3, unchanged: true, deleted: false,
  };
  const open = async (token: string) => {
    const page = await renderRoutes([{ path: "/verify/:token", element: theme(<VerifyPage />) }], `/verify/${token}`);
    await waitFor(() => !!page.div.querySelector(".ant-result"), "the answer");
    return page;
  };

  it("says the print is genuine and the record unchanged, asked without the session's cookie", async () => {
    const sent = verifying(genuine);
    const page = await open("AbC123_-xyz");
    expect(sent).toEqual([{ path: "/api/verify/AbC123_-xyz", credentials: "omit" }]);
    const text = page.div.textContent!;
    expect(text).toContain("صحت‌سنجی سند چاپی");
    expect(text).toContain("این سند را این سامانه چاپ کرده است");
    expect(text).toContain("رکورد از زمان چاپ تغییر نکرده است.");
    expect(text).toContain("بانک نمونه");
    expect(text).toContain("LN-1405-0007");
    expect(text).toContain("۱۴۰۵/۰۹/۱۰");
    expect(text).toContain("۳");
    await page.unmount();
  });

  it("tells a changed or deleted record, and a print this server did not make", async () => {
    verifying({ ...genuine, unchanged: false });
    let page = await open("t1");
    expect(page.div.textContent).toContain("رکورد پس از چاپ تغییر کرده است");
    await page.unmount();

    verifying({ ...genuine, unchanged: false, deleted: true });
    page = await open("t2");
    expect(page.div.textContent).toContain("رکورد این سند پس از چاپ حذف شده است.");
    await page.unmount();

    verifying({ valid: false });
    page = await open("forged");
    expect(page.div.textContent).toContain("این سند را این سامانه چاپ نکرده است");
    expect(page.div.textContent).not.toContain("سازمان");
    await page.unmount();
  });
});
