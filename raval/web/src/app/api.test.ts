import { afterEach, describe, expect, it, vi } from "vitest";
import { downloadPost } from "@/modules/reports/api";
import { api, apiError, statusMessage } from "./api";

describe("statusMessage", () => {
  it("explains a refused burst instead of «خطای 429»", () => {
    expect(statusMessage(429)).toBe("درخواست‌ها بیش از حد است؛ کمی بعد دوباره تلاش کنید.");
  });

  it("writes other statuses with Persian digits", () => {
    expect(statusMessage(418)).toBe("خطای ۴۱۸");
    expect(statusMessage(502)).toBe("سرور در دسترس نیست.");
  });
});

// Every hand-made request (a model upload over XMLHttpRequest, the reports' Excel download, a document's text preview)
// builds its error like api.get does: the server's Persian title, else statusMessage — never «خطای 413».
describe("errors of failed answers", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  /** fetch answering every request with this status and body (a proxy's HTML page, problem+json, a text file). */
  function answer(status: number, body: string) {
    const calls: { url: string; init?: RequestInit }[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      calls.push({ url, init });
      return {
        ok: status < 400, status, headers: new Headers(),
        text: async () => body, json: async () => JSON.parse(body), blob: async () => new Blob([body]),
      };
    }));
    return calls;
  }

  it("keep the server's Persian title, and otherwise name the status in Persian digits", () => {
    expect(apiError(413).message).toBe("خطای ۴۱۳");
    expect(apiError(500, "<html>Internal Server Error</html>").message).toBe("خطای ۵۰۰");
    expect(apiError(503, {}).message).toBe("سرور در دسترس نیست.");
    const refused = apiError(422, { status: 422, code: "validation", title: "اطلاعات واردشده درست نیست.", errors: { name: ["نام لازم است."] } });
    expect(refused).toMatchObject({ status: 422, code: "validation", message: "اطلاعات واردشده درست نیست.", errors: { name: ["نام لازم است."] } });
  });

  it("of a text answer (a document's preview) are those of api.get", async () => {
    const calls = answer(200, "متن سند\nسطر دوم");
    expect(await api.text("/documents/d1/preview", { versionId: "v1" })).toBe("متن سند\nسطر دوم");
    expect(calls[0].url).toBe("/api/documents/d1/preview?versionId=v1");
    answer(403, JSON.stringify({ status: 403, code: "forbidden", title: "دسترسی لازم برای این کار را ندارید." }));
    await expect(api.text("/documents/d1/preview")).rejects.toMatchObject({ status: 403, message: "دسترسی لازم برای این کار را ندارید." });
    answer(500, "<html>Internal Server Error</html>");
    await expect(api.text("/documents/d1/preview")).rejects.toMatchObject({ status: 500, message: "خطای ۵۰۰" });
  });

  it("of the reports' Excel download are Persian", async () => {
    answer(413, "<html>Request Entity Too Large</html>");
    await expect(downloadPost("/reports/query/export", {}, "report.xlsx")).rejects.toMatchObject({ status: 413, message: "خطای ۴۱۳" });
    answer(400, JSON.stringify({ status: 400, code: "bad_request", title: "گزارش خالی است." }));
    await expect(downloadPost("/reports/query/export", {}, "report.xlsx")).rejects.toMatchObject({ message: "گزارش خالی است." });
  });
});
