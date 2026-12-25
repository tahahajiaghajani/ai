// «خروجی کامل», «دریافت», «بازگردانی از فایل» and «شروع سریع» (PackageRestore.tsx, ../QuickStart.tsx; server
// Modules/Admin/Exports.cs and Imports.cs, docs/spec/DEMO.md §2): only a system administrator who manages backups is
// offered them; an upload is described in Persian before anything happens, the restore takes the word and the password
// (or the code), and the page waits full-screen until the server is back, then sends to the sign-in page — or shows why
// the restore was refused. Run: npx vitest run src/modules/admin/pages/PackageRestore.test.tsx
import { afterEach, describe, expect, it, vi } from "vitest";
import { act } from "react";
import { message } from "antd";
import OperationsPage from "./Operations";
import { QuickStart } from "../QuickStart";
import { restoreScreen } from "./PackageRestore";
import { FakeReply, button, click, fakeApi, problem, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

const auth = vi.hoisted(() => ({ codes: new Set<string>(), admin: false }));
vi.mock("@/app/auth", () => ({
  useAuth: () => ({
    me: { user: { isSystemAdmin: auth.admin } },
    can: (c: string) => auth.codes.has(c),
    canAny: (cs: string[]) => cs.some((c) => auth.codes.has(c)),
  }),
}));

const defaults = { ...restoreScreen };
const closeMessages = () => act(async () => { message.destroy(); });

afterEach(async () => {
  await closeMessages();
  Object.assign(restoreScreen, defaults);
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  document.body.innerHTML = "";
  auth.codes.clear();
  auth.admin = false;
});

const ID = "0193a5e1-0000-7000-8000-0000000000aa";
const FILE = "raval-export-14050914-101500.ravbak";

const imported = (over: Record<string, any> = {}, manifest: Record<string, any> = {}) => ({
  id: ID, fileName: FILE, size: 52_428_800, sha256: "ab".repeat(32), uploadedAt: "2026-12-05T07:00:00Z", source: "upload",
  manifest: {
    format: 1, app: "raval", kind: "export", version: "1.4.0", createdAt: "2026-12-05T06:45:00Z", jalali: "1405/09/14 10:15", keyId: "k-other",
    database: "raval", pgVersion: "17.2", dump: { file: "database.dump", bytes: 40_000_000, sha256: "cd".repeat(32) }, blobs: { count: 120, bytes: 10_485_760 },
    counts: { users: 250, workspaces: 3, forms: 12, processes: 5, cases: 900, records: 4200, documents: 75 }, organization: "بانک نمونه", ...manifest,
  },
  key: { situation: "otherKey", packageKeyId: "k-other", serverKeyId: "k-here" },
  version: { package: "1.4.0", server: "1.5.0", ok: true },
  reauth: "password", confirmWord: "بازگردانی", automaticRestart: true, ...over,
});

const backups = () => ({
  folder: "D:\\RavalData\\backups", freeBytes: 1e11, pgDump: "pg_dump", keyId: "k-here", keyEscrowed: true,
  items: [
    { id: "e1", kind: "export", status: "ok", startedAt: "2026-12-05T06:45:00Z", fileName: FILE, directory: "D:\\RavalData\\backups", sizeBytes: 52_428_800, exists: true },
    { id: "n1", kind: "nightly", status: "ok", startedAt: "2026-12-05T22:30:00Z", fileName: "raval.dump", directory: "D:\\RavalData\\backups\\raval-backup-1", sizeBytes: 1e6, exists: true },
  ],
});

/** The backups tab's own requests; `last` answers GET /admin/backups/restore/last. */
function backupApi(routes: Record<string, (body: any, query: URLSearchParams) => unknown> = {}, last: () => unknown = () => ({ last: null, pending: null })) {
  return fakeApi({
    "GET /admin/backups": backups,
    "GET /admin/settings/backup": () => ({ enabled: true, at: "02:00", keepDays: 14, path: "", maxImportGb: 50 }),
    "GET /admin/backups/restore/last": last,
    ...routes,
  });
}

interface Sent { method: string; url: string; headers: Record<string, string>; body: unknown }

/** XMLHttpRequest answering the package's upload with this status and body (the upload streams the file itself). */
function xhrAnswering(status: number, body: unknown) {
  const sent: Sent[] = [];
  vi.stubGlobal("XMLHttpRequest", class {
    status = 0;
    responseText = "";
    upload: { onprogress: ((e: any) => void) | null } = { onprogress: null };
    onload: (() => void) | null = null;
    onerror: (() => void) | null = null;
    onabort: (() => void) | null = null;
    private request = { method: "", url: "", headers: {} as Record<string, string> };
    open(method: string, url: string) {
      this.request.method = method;
      this.request.url = url;
    }
    setRequestHeader(name: string, value: string) {
      this.request.headers[name] = value;
    }
    abort() {
      this.onabort?.();
    }
    send(b: unknown) {
      sent.push({ ...this.request, body: b });
      queueMicrotask(() => {
        this.upload.onprogress?.({ lengthComputable: true, loaded: 50, total: 100 });
        this.status = status;
        this.responseText = JSON.stringify(body);
        this.onload?.();
      });
    }
  });
  return sent;
}

/** Chooses a file in a file input (AntD's Upload reads the input's change). */
async function choose(picker: HTMLInputElement, file: File) {
  Object.defineProperty(picker, "files", { value: [file], configurable: true });
  await act(async () => { picker.dispatchEvent(new Event("change", { bubbles: true })); });
}

const dialog = () => document.querySelector<HTMLElement>(".ant-modal")!;
const field = (id: string) => document.querySelector<HTMLInputElement>(`#packageRestore_${id}`)!;
const openOps = () => renderRoutes([{ path: "/admin/ops", element: <OperationsPage /> }], "/admin/ops?tab=backup");

/** Opens «بازگردانی از فایل» and uploads a package the server answers with `answer`. */
async function upload(answer: unknown, status = 200) {
  await click(button(document.body, "بازگردانی از فایل"));
  await waitFor(() => !!dialog()?.querySelector('input[type="file"]'), "the upload box");
  const sent = xhrAnswering(status, answer);
  await choose(dialog().querySelector<HTMLInputElement>('input[type="file"]')!, new File(["PK"], FILE, { type: "application/octet-stream" }));
  return sent;
}

describe("the whole server in one file", () => {
  it("is exported and downloaded by a system administrator who manages backups", async () => {
    auth.admin = true;
    auth.codes.add("backups");
    const calls = backupApi({ "POST /admin/backups/export": () => ({ jobId: "j1" }) });
    const page = await openOps();
    await waitFor(() => !!page.div.querySelector(".ant-table-row"), "the backups");
    // the export's row: its kind and its download; a nightly backup has none
    const rows = [...page.div.querySelectorAll<HTMLElement>(".ant-table-row")];
    expect(rows[0].textContent).toContain("خروجی کامل");
    const link = rows[0].querySelector<HTMLAnchorElement>("a[href]")!;
    expect(link.textContent).toContain("دریافت");
    expect(link.getAttribute("href")).toBe("/api/admin/backups/e1/download");
    expect(rows[1].textContent).not.toContain("دریافت");
    // the size an upload may have is a setting of the backups
    expect(page.div.querySelector("input#maxImportGb")).not.toBeNull();

    await click(button(page.div, "خروجی کامل"));
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/admin/backups/export"), "the export");
    await waitFor(() => document.body.textContent!.includes("خروجی کامل در صف قرار گرفت"), "the message");
    await page.unmount();
  });

  it("is neither exported, downloaded nor restored by one who is not a system administrator", async () => {
    auth.codes.add("backups");
    backupApi();
    const page = await openOps();
    await waitFor(() => !!page.div.querySelector(".ant-table-row"), "the backups");
    expect(button(page.div, "پشتیبان‌گیری اکنون")).toBeTruthy();
    const buttons = [...page.div.querySelectorAll("button, a")].map((b) => b.textContent?.trim());
    expect(buttons).not.toContain("خروجی کامل");
    expect(buttons).not.toContain("بازگردانی از فایل");
    expect(buttons).not.toContain("دریافت");
    // the export's row still says what it is
    expect(page.div.querySelector(".ant-table-row")!.textContent).toContain("خروجی کامل");
    await page.unmount();
  });

  it("is restored from a file after its summary, the word and the password, and the page waits for the server", async () => {
    auth.admin = true;
    auth.codes.add("backups");
    const signIn = vi.fn();
    Object.assign(restoreScreen, { pollMs: 10, signIn });
    let asked = false;
    let health = 0;
    const calls = backupApi({
      "POST /admin/backups/import/0193a5e1-0000-7000-8000-0000000000aa/restore": () => {
        asked = true;
        return new FakeReply(202, { restarting: true, automatic: true, message: "سرور برای بازگردانی دوباره راه‌اندازی می‌شود؛ چند دقیقه بعد دوباره وارد شوید." });
      },
      // up, down while it restores, then up again
      "GET /health": () => (++health === 2 ? problem(503, "down", "پایگاه داده در دسترس نیست.") : { ok: true }),
    }, () => (!asked ? { last: null, pending: null } : health < 2 ? { last: null, pending: { id: ID, fileName: FILE } } : problem(401, "unauthorized", "وارد شوید.")));
    const page = await openOps();
    await waitFor(() => !!page.div.querySelector(".ant-table-row"), "the backups");
    const sent = await upload(imported());
    await waitFor(() => dialog().textContent!.includes("بانک نمونه"), "the summary");
    expect(sent[0].url).toBe(`/api/admin/backups/import?fileName=${encodeURIComponent(FILE)}`);
    expect(sent[0].headers["X-Raval-Request"]).toBe("1");
    expect(sent[0].body).toBeInstanceOf(File);
    // what the file holds, in Persian: kind, version, date, counts, the key
    const text = dialog().textContent!;
    expect(text).toContain("خروجی کامل");
    expect(text).toContain("1.4.0");
    expect(text).toContain("1.5.0");
    expect(text).toContain("۲۵۰ کاربر");
    expect(text).toContain("۱۲ فرم");
    expect(text).toContain("۵ فرایند");
    expect(text).toContain("۱۲۰ فایل");
    expect(text).toContain("با کلید اصلی دیگری");
    expect(text).toContain("k-other");
    // what a restore hands over, said before it is confirmed: the file's accounts and passwords, to whoever made it
    expect(text).toContain("حساب‌ها و گذرواژه‌های این فایل جای حساب‌ها و گذرواژه‌های این سرور را می‌گیرد");
    expect(text).toContain("هر کس این فایل را ساخته، با آن‌ها وارد این سرور می‌شود");
    expect(text).toContain("فقط فایلی را بازگردانید که از منبعی مطمئن رسیده است.");

    // nothing without the word
    await click(button(dialog(), "بازگردانی"));
    await waitFor(() => dialog().textContent!.includes("واژهٔ «بازگردانی» را بنویسید."), "the word's error");
    expect(calls.some((c) => c.path.endsWith("/restore"))).toBe(false);

    typeInto(field("confirm"), "بازگردانی");
    typeInto(field("secret"), "Test-Pass-12345");
    // the escrow of the package's key, with its passphrase
    const escrowText = JSON.stringify({ format: "raval-master-key-escrow", keyId: "k-other" });
    await choose(dialog().querySelector<HTMLInputElement>('input[type="file"][accept*=".json"]')!, new File([escrowText], "raval-master-key-k-other.json", { type: "application/json" }));
    await waitFor(() => !!field("passphrase"), "the passphrase field");
    typeInto(field("passphrase"), "a long passphrase 1403");
    await click(button(dialog(), "بازگردانی"));
    await waitFor(() => calls.some((c) => c.path.endsWith("/restore")), "the restore");
    expect(calls.find((c) => c.path.endsWith("/restore"))!.body).toEqual({
      confirm: "بازگردانی", password: "Test-Pass-12345", escrow: escrowText, passphrase: "a long passphrase 1403",
    });

    // the whole page waits, then goes to the sign-in page once the restored server refuses the old session
    await waitFor(() => !!document.querySelector('[aria-label="در حال بازگردانی"]'), "the full-screen state");
    expect(document.body.textContent).toContain("در حال بازگردانی…");
    expect(document.body.textContent).toContain(FILE);
    await waitFor(() => signIn.mock.calls.length > 0, "the sign-in page");
    expect(health).toBeGreaterThanOrEqual(3);
    await page.unmount();
  });

  it("shows why a restore was refused, on the full screen and then on the tab", async () => {
    auth.admin = true;
    auth.codes.add("backups");
    Object.assign(restoreScreen, { pollMs: 10, signIn: vi.fn() });
    const refused = { id: ID, ok: false, at: "2026-12-05T07:10:00Z", fileName: FILE, error: "بسته چیزهایی دارد که روال نمی‌سازد و پذیرفته نشد: تریگر رویداد t_grab. چیزی جایگزین نشد.", requestedBy: { name: "مدیر سامانه" } };
    let asked = false;
    const calls = backupApi({
      "POST /admin/backups/import/0193a5e1-0000-7000-8000-0000000000aa/restore": () => {
        asked = true;
        return new FakeReply(202, { restarting: true, automatic: true, message: "سرور دوباره راه‌اندازی می‌شود." });
      },
      "GET /health": () => ({ ok: true }),
    }, () => (asked ? { last: refused, pending: null } : { last: null, pending: null }));
    const page = await openOps();
    await waitFor(() => !!page.div.querySelector(".ant-table-row"), "the backups");
    // this person has two-step sign-in: the code confirms it; the package has this server's key (no escrow asked)
    await upload(imported({ reauth: "code", key: { situation: "sameKey", packageKeyId: "k-here", serverKeyId: "k-here" }, version: { package: "1.5.0", server: "1.5.0", ok: true } }, { version: "1.5.0", keyId: "k-here" }));
    await waitFor(() => dialog().textContent!.includes("با کلید اصلی همین سرور"), "the summary");
    expect(dialog().textContent).not.toContain("فایل امانی");
    expect(dialog().textContent).toContain("کد ورود دومرحله‌ای");
    typeInto(field("confirm"), " بازگردانی ");
    typeInto(field("secret"), " 123456 ");
    await click(button(dialog(), "بازگردانی"));
    await waitFor(() => calls.some((c) => c.path.endsWith("/restore")), "the restore");
    expect(calls.find((c) => c.path.endsWith("/restore"))!.body).toEqual({ confirm: " بازگردانی ", code: "123456" });

    await waitFor(() => document.body.textContent!.includes("بازگردانی انجام نشد"), "the refusal");
    expect(document.body.textContent).toContain("تریگر رویداد t_grab");
    expect(restoreScreen.signIn).not.toHaveBeenCalled();
    await click(button(document.body, "بازگشت"));
    await waitFor(() => !document.querySelector('[aria-label="در حال بازگردانی"]'), "the page again");
    await waitFor(() => page.div.textContent!.includes("آخرین بازگردانی از فایل انجام نشد"), "the error on the tab");
    expect(page.div.textContent).toContain("تریگر رویداد t_grab");
    expect(page.div.textContent).toContain("مدیر سامانه");
    await page.unmount();
  });

  it("says why an upload is refused and keeps the upload box", async () => {
    auth.admin = true;
    auth.codes.add("backups");
    backupApi();
    const page = await openOps();
    await waitFor(() => !!page.div.querySelector(".ant-table-row"), "the backups");
    await upload({ status: 400, code: "newer_version", title: "این فایل با نسخهٔ 2.0.0 روال ساخته شده است؛ ابتدا نسخهٔ 2.0.0 را نصب کنید." }, 400);
    await waitFor(() => dialog().textContent!.includes("ابتدا نسخهٔ 2.0.0 را نصب کنید"), "the refusal");
    expect(dialog().querySelector('input[type="file"]')).not.toBeNull();
    expect(dialog().textContent).not.toContain("بانک نمونه");
    await page.unmount();
  });

  it("tells a waiting restore and the last one that went through on the tab", async () => {
    auth.codes.add("health");
    fakeApi({
      "GET /admin/backups": backups,
      "GET /admin/backups/restore/last": () => ({
        last: { id: ID, ok: true, at: new Date().toISOString(), fileName: FILE, keyPlan: "foreign", warnings: [], before: "raval__before_restore_14050914101500" },
        pending: { id: "p1", fileName: "next.ravbak" },
      }),
    });
    const page = await openOps();
    await waitFor(() => page.div.textContent!.includes("next.ravbak"), "the waiting restore");
    expect(page.div.textContent).toContain("در انتظار راه‌اندازی دوبارهٔ سرور");
    expect(page.div.textContent).toContain("رمزهای ذخیره‌شده را دوباره وارد کنید");
    expect(page.div.textContent).toContain("raval__before_restore_14050914101500");
    await page.unmount();
  });

  it("asks for the stored secrets again only when the package of another key holds some this key cannot open", async () => {
    auth.codes.add("health");
    const restored = (fileName: string, over: Record<string, unknown>) => () => ({
      last: { id: ID, ok: true, at: new Date().toISOString(), fileName, keyPlan: "foreign", warnings: [], ...over },
      pending: null,
    });
    // a demo package holds none
    fakeApi({ "GET /admin/backups": backups, "GET /admin/backups/restore/last": restored("raval-demo.ravbak", { kind: "demo", unreadableSecrets: false }) });
    let page = await openOps();
    await waitFor(() => page.div.textContent!.includes("raval-demo.ravbak"), "the demo's restore");
    expect(page.div.textContent).toContain("انجام شد");
    expect(page.div.textContent).not.toContain("رمزهای ذخیره‌شده");
    await page.unmount();

    fakeApi({ "GET /admin/backups": backups, "GET /admin/backups/restore/last": restored(FILE, { kind: "export", unreadableSecrets: true }) });
    page = await openOps();
    await waitFor(() => page.div.textContent!.includes(FILE), "the export's restore");
    expect(page.div.textContent).toContain("با کلید اصلی دیگری نوشته شده بود: رمزهای ذخیره‌شده را دوباره وارد کنید.");
    await page.unmount();
  });

  it("names a backup restored by raval restore as a backup", async () => {
    auth.codes.add("health");
    const folder = "raval-backup-20261201-020000";
    fakeApi({ "GET /admin/backups": backups, "GET /admin/backups/restore/last": () => ({
      last: { id: ID, ok: true, at: new Date().toISOString(), fileName: folder, source: "backup", keyPlan: "same", warnings: [] },
      pending: null,
    }) });
    let page = await openOps();
    await waitFor(() => page.div.textContent!.includes(folder), "the restore");
    expect(page.div.textContent).toContain(`بازگردانی پشتیبان «${folder}»`);
    expect(page.div.textContent).not.toContain(`بازگردانی از فایل «${folder}»`);
    await page.unmount();

    fakeApi({ "GET /admin/backups": backups, "GET /admin/backups/restore/last": () => ({
      last: { id: ID, ok: false, at: new Date().toISOString(), fileName: folder, source: "backup", error: "پشتیبان پذیرفته نشد." },
      pending: null,
    }) });
    page = await openOps();
    await waitFor(() => page.div.textContent!.includes("پشتیبان پذیرفته نشد."), "the failure");
    expect(page.div.textContent).toContain("آخرین بازگردانی پشتیبان انجام نشد");
    expect(page.div.textContent).not.toContain("آخرین بازگردانی از فایل انجام نشد");
    await page.unmount();
  });

  it("asks for the stored secrets again after a restore of this key too, also one finished at the next start", async () => {
    auth.codes.add("health");
    const unreadable = "برخی رمزهای ذخیره‌شده با کلید اصلی باز نمی‌شوند و باید دوباره وارد شوند.";
    const restored = (over: Record<string, unknown>) => () => ({
      last: { id: ID, ok: true, at: new Date().toISOString(), fileName: FILE, keyPlan: "same", warnings: [], ...over },
      pending: null,
    });
    // a restore cut off after the swap and finished at the next start: its only word on the secrets is unreadableSecrets
    fakeApi({ "GET /admin/backups": backups, "GET /admin/backups/restore/last": restored({ unreadableSecrets: true }) });
    let page = await openOps();
    await waitFor(() => page.div.textContent!.includes(FILE), "the restore");
    expect(page.div.textContent).toContain(unreadable);
    expect(page.div.textContent).not.toContain("با کلید اصلی دیگری");
    await page.unmount();

    // the outcome of an earlier version, which put it among the warnings: said once
    fakeApi({ "GET /admin/backups": backups, "GET /admin/backups/restore/last": restored({ unreadableSecrets: true, warnings: [unreadable] }) });
    page = await openOps();
    await waitFor(() => page.div.textContent!.includes(FILE), "the restore");
    expect(page.div.textContent!.split(unreadable).length).toBe(2);
    await page.unmount();

    // the secrets open, or none are stored: nothing to ask
    for (const over of [{ unreadableSecrets: false }, { unreadableSecrets: null }, {}]) {
      fakeApi({ "GET /admin/backups": backups, "GET /admin/backups/restore/last": restored(over) });
      page = await openOps();
      await waitFor(() => page.div.textContent!.includes(FILE), "the restore");
      expect(page.div.textContent).toContain("انجام شد");
      expect(page.div.textContent).not.toContain("رمزهای ذخیره‌شده");
      await page.unmount();
    }
  });
});

describe("«شروع سریع»", () => {
  const routes = [{ path: "/", element: <QuickStart /> }, { path: "/admin/ops", element: <OperationsPage /> }];

  it("leads a system administrator of an empty system to the demo package's restore", async () => {
    auth.admin = true;
    auth.codes.add("backups");
    const calls = backupApi({
      "GET /admin/backups/quick-start": () => ({ show: true, demo: { fileName: "Raval-Demo-1.5.0.ravbak", version: "1.5.0", createdAt: "2026-12-01T08:00:00Z" } }),
      "POST /admin/backups/import/demo": () => imported({ source: "demo", fileName: "Raval-Demo-1.5.0.ravbak", key: { situation: "otherKey", packageKeyId: "k-demo", serverKeyId: "k-here" } }, { kind: "demo", keyId: "k-demo" }),
      [`DELETE /admin/backups/import/${ID}`]: () => ({ ok: true }),
    });
    const page = await renderRoutes(routes, "/");
    await waitFor(() => page.div.textContent!.includes("شروع سریع"), "the card");
    expect(page.div.textContent).toContain("1.5.0");
    await click(button(page.div, "بازگردانی بستهٔ نمایشی"));
    await waitFor(() => calls.some((c) => c.method === "POST" && c.path === "/admin/backups/import/demo"), "the demo package staged");
    await waitFor(() => dialog()?.textContent!.includes("بستهٔ نمایشی"), "its summary");
    expect(dialog().textContent).toContain("رویدادهای ممیزی بستهٔ نمایشی کنار گذاشته می‌شوند");
    expect(dialog().textContent).toContain("حساب‌ها و گذرواژه‌های این فایل جای حساب‌ها و گذرواژه‌های این سرور را می‌گیرد");
    expect(page.router.state.location.search).toContain("restore=demo");
    // closing it takes the staged file away and the dialog off the address
    await click(button(dialog(), "انصراف"));
    await waitFor(() => calls.some((c) => c.method === "DELETE"), "the staged file removed");
    await waitFor(() => !page.router.state.location.search.includes("restore"), "the address");
    await page.unmount();
  });

  it("is not shown, nor asked for, to anyone else", async () => {
    auth.codes.add("backups");
    const calls = fakeApi({ "GET /admin/backups/quick-start": () => ({ show: true, demo: null }) });
    const page = await renderRoutes(routes, "/");
    await act(async () => { await new Promise((r) => setTimeout(r, 50)); });
    expect(page.div.textContent).not.toContain("شروع سریع");
    expect(calls).toHaveLength(0);
    await page.unmount();

    // a system administrator of a system that has forms or processes of its own
    auth.admin = true;
    fakeApi({ "GET /admin/backups/quick-start": () => ({ show: false }) });
    const busy = await renderRoutes(routes, "/");
    await act(async () => { await new Promise((r) => setTimeout(r, 50)); });
    expect(busy.div.textContent).not.toContain("شروع سریع");
    await busy.unmount();
  });
});
