// A file the library refuses (an extension it does not take, the antivirus, a proxy's «413») stays red in the upload
// list with the same Persian text as the message the page shows: the list's tooltip showed rc-upload's own error,
// «cannot post /api/documents/upload?libraryId=… 422'», or a proxy's HTML page as is. The page is rendered inside the
// app's AntD configuration (theme.ts), whose upload request builds the errors. Run: npx vitest run src/modules/documents
import { act } from "react";
import { ConfigProvider, message } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { appConfig } from "@/app/theme";
import { faNum } from "@/lib/persian";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import { LibraryPage } from "./LibraryPage";
import type { Library } from "./types";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));
vi.mock("@/app/auth", () => ({ useAuth: () => ({ me: { id: "u1", name: "مریم" }, can: () => true }) }));

const library: Library = {
  id: "l1", workspaceId: "w1", securableId: "s1", key: "letters", name: "نامه‌ها", createdAt: "2026-01-01T00:00:00Z",
  permissions: ["view", "add", "edit"],
  settings: { versioning: "none", maxVersions: 0, requireCheckout: false, contentApproval: false, aiEnabled: false, autoSummary: false, sensitivity: "internal", columns: [], allowedExtensions: [] },
};

interface Sent { method: string; url: string; headers: Record<string, string>; body: FormData }

/** XMLHttpRequest answering every upload with this status and body, or failing without an answer (status 0). */
function xhrAnswering(status: number, body: string) {
  const sent: Sent[] = [];
  vi.stubGlobal("XMLHttpRequest", class {
    status = 0;
    responseText = "";
    response = "";
    withCredentials = false;
    upload: { onprogress: ((e: ProgressEvent) => void) | null } = { onprogress: null };
    onload: (() => void) | null = null;
    onerror: ((e: unknown) => void) | null = null;
    private request = { method: "", url: "", headers: {} as Record<string, string> };
    open(method: string, url: string) {
      this.request.method = method;
      this.request.url = url;
    }
    setRequestHeader(name: string, value: string) {
      // as XMLHttpRequest does: a header set twice is sent once, with both values
      const had = this.request.headers[name];
      this.request.headers[name] = had === undefined ? value : `${had}, ${value}`;
    }
    abort() {}
    send(form: FormData) {
      sent.push({ ...this.request, body: form });
      queueMicrotask(() => {
        if (status === 0) return this.onerror?.(new Event("error"));
        this.status = status;
        this.responseText = this.response = body;
        this.onload?.();
      });
    }
  });
  return sent;
}

/** The library page inside the app's AntD configuration, its upload box open. */
async function openLibrary(lib: Library = library) {
  const calls = fakeApi({
    "GET /libraries/l1": () => lib,
    "GET /libraries/l1/folders": () => [],
    "GET /documents": () => ({ items: [], total: 0, page: 1, pageSize: 50 }),
  });
  const element = <ConfigProvider {...appConfig}><LibraryPage /></ConfigProvider>;
  const page = await renderRoutes([{ path: "/libraries/:id", element }], "/libraries/l1");
  await waitFor(() => page.div.textContent!.includes("نامه‌ها"), "the library");
  await click(button(page.div, "بارگذاری"));
  return { ...page, calls };
}

/** Chooses a file in the library's upload box (its hidden input). */
async function choose(root: ParentNode, name: string) {
  const input = root.querySelector<HTMLInputElement>(".ant-upload-drag input[type=file]");
  if (!input) throw new Error("no upload input");
  const file = new File(["MZ"], name, { type: "application/octet-stream" });
  Object.defineProperty(input, "files", { value: [file], configurable: true });
  await act(async () => {
    input.dispatchEvent(new Event("change", { bubbles: true }));
  });
}

/** The tooltip of the failed file in the upload list (shown on hover), and the message the page showed. */
async function failure(root: HTMLElement) {
  await waitFor(() => !!root.querySelector(".ant-upload-list-item-error"), "the failed file");
  const item = root.querySelector<HTMLElement>(".ant-upload-list-item-error")!;
  await act(async () => {
    item.dispatchEvent(new MouseEvent("mouseover", { bubbles: true }));
  });
  await waitFor(() => !!root.querySelector("[role=tooltip]")?.textContent, "the tooltip");
  expect(message.error).toHaveBeenCalledTimes(1);
  return { tooltip: root.querySelector("[role=tooltip]")!.textContent!, message: vi.mocked(message.error).mock.calls[0][0] };
}

describe("library upload", () => {
  beforeEach(() => {
    // the toasts render through their own React root, which keeps working after the file ends: record them instead
    for (const kind of ["success", "error"] as const) vi.spyOn(message, kind).mockImplementation((() => Promise.resolve(true)) as any);
  });
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows the server's refusal in the upload list as in its message", async () => {
    const title = "پسوند این فایل در این کتابخانه پذیرفته نیست.";
    const sent = xhrAnswering(422, JSON.stringify({ status: 422, code: "validation", title }));
    const page = await openLibrary();
    await choose(page.div, "نامه.exe");
    const shown = await failure(page.div);
    expect(shown.tooltip).toBe(title);
    expect(shown.message).toBe(`نامه.exe: ${title}`);
    // the request itself is the one rc-upload sent: the action, the CSRF header, the file in the field «file»
    const req = sent[0];
    expect(req.method.toUpperCase()).toBe("POST");
    expect(req.url).toBe("/api/documents/upload?libraryId=l1&replace=false&publish=false");
    expect(req.headers["X-Raval-Request"]).toBe("1");
    expect((req.body.get("file") as File).name).toBe("نامه.exe");
    await page.unmount();
  });

  it("names a refusal without a Persian message (a proxy's page) in Persian digits", async () => {
    xhrAnswering(413, "<html><body><h1>413 Request Entity Too Large</h1></body></html>");
    const page = await openLibrary();
    await choose(page.div, "گزارش.pdf");
    const shown = await failure(page.div);
    expect(shown.tooltip).toBe("خطای ۴۱۳");
    expect(shown.message).toBe("گزارش.pdf: خطای ۴۱۳");
    await page.unmount();
  });

  it("explains an upload that got no answer in Persian", async () => {
    xhrAnswering(0, "");
    const page = await openLibrary();
    await choose(page.div, "نامه.docx");
    const shown = await failure(page.div);
    expect(shown.tooltip).toBe("ارتباط با سرور برقرار نشد؛ شبکه را بررسی کنید.");
    expect(shown.message).toBe("نامه.docx: ارتباط با سرور برقرار نشد؛ شبکه را بررسی کنید.");
    await page.unmount();
  });

  it("asks for the library's columns (their defaults filled in) and sends them with each file", async () => {
    const sent = xhrAnswering(200, JSON.stringify([{ name: "نامه.docx", outcome: "created", documentId: "d1", version: "1.0", status: "published" }]));
    const page = await openLibrary({
      ...library,
      settings: {
        ...library.settings,
        columns: [
          { key: "number", label: "شمارهٔ نامه", type: "text", required: true, help: "شماره را همان‌طور که روی نامه آمده بنویسید." },
          { key: "kind", label: "نوع", type: "select", options: [{ value: "c", label: "بخشنامه" }, { value: "d", label: "دستورالعمل" }], default: "c" },
        ],
      },
    });
    expect(page.div.textContent).toContain("شماره را همان‌طور که روی نامه آمده بنویسید.");
    expect(page.div.textContent).toContain("بخشنامه");
    // published at once (no drafts in this library): the required column comes first, as the server refuses without it
    expect(page.div.textContent).toContain("برای انتشار این مشخصات را پر کنید: «شمارهٔ نامه»");
    expect(page.div.querySelector(".ant-upload-drag")!.className).toContain("disabled");
    const number = [...page.div.querySelectorAll<HTMLInputElement>(".ant-form-item input")].find((i) => i.type === "text" && !i.closest(".ant-select"))!;
    await act(async () => typeInto(number, "۱۲۳/الف"));
    await waitFor(() => !page.div.querySelector(".ant-upload-drag")!.className.includes("disabled"), "the upload box enabled");
    await choose(page.div, "نامه.docx");
    await waitFor(() => sent.length === 1, "the upload");
    expect(JSON.parse(sent[0].body.get("metadata") as string)).toEqual({ kind: "c", number: "۱۲۳/الف" });
    await page.unmount();
  });

  it("sends a file the library takes as before and reports it", async () => {
    const sent = xhrAnswering(200, JSON.stringify([{ name: "نامه.docx", outcome: "created", documentId: "d1", version: "1.0", status: "published" }]));
    const page = await openLibrary();
    const listed = page.calls.filter((c) => c.path === "/documents").length;
    await choose(page.div, "نامه.docx");
    await waitFor(() => vi.mocked(message.success).mock.calls.length > 0, "the report");
    expect(message.success).toHaveBeenCalledWith(`${faNum(1)} فایل بارگذاری شد`);
    expect(message.error).not.toHaveBeenCalled();
    expect(sent).toHaveLength(1);
    await waitFor(() => page.calls.filter((c) => c.path === "/documents").length > listed, "the list read again");
    await page.unmount();
  });
});
