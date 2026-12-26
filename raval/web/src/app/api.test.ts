import { afterEach, describe, expect, it, vi } from "vitest";
import { downloadPost } from "@/modules/reports/api";
import { api, ApiError, apiError, errorMessage, statusMessage, streamSse } from "./api";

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

  it("send the page to sign-in when the session ended or may not work from this address, not when a right is missing", async () => {
    const signedOut = vi.fn();
    window.addEventListener("raval:unauthorized", signedOut);
    try {
      answer(403, JSON.stringify({ status: 403, code: "network_not_allowed", title: "دسترسی از این نشانی شبکه مجاز نیست." }));
      await expect(api.get("/workspaces")).rejects.toMatchObject({ status: 403, code: "network_not_allowed" });
      expect(signedOut).toHaveBeenCalledTimes(1);
      answer(401, JSON.stringify({ status: 401, code: "unauthorized", title: "ابتدا وارد شوید." }));
      await expect(api.get("/workspaces")).rejects.toMatchObject({ status: 401 });
      expect(signedOut).toHaveBeenCalledTimes(2);
      answer(403, JSON.stringify({ status: 403, code: "forbidden", title: "دسترسی لازم برای این کار را ندارید." }));
      await expect(api.get("/workspaces")).rejects.toMatchObject({ status: 403, code: "forbidden" });
      // sign-in's own refusal is shown on the login page, which is where the person already is
      answer(403, JSON.stringify({ status: 403, code: "network_not_allowed", title: "ورود از این نشانی شبکه مجاز نیست." }));
      await expect(api.post("/auth/login", {})).rejects.toMatchObject({ code: "network_not_allowed" });
      expect(signedOut).toHaveBeenCalledTimes(2);
    } finally {
      window.removeEventListener("raval:unauthorized", signedOut);
    }
  });

  it("of the reports' Excel download are Persian", async () => {
    answer(413, "<html>Request Entity Too Large</html>");
    await expect(downloadPost("/reports/query/export", {}, "report.xlsx")).rejects.toMatchObject({ status: 413, message: "خطای ۴۱۳" });
    answer(400, JSON.stringify({ status: 400, code: "bad_request", title: "گزارش خالی است." }));
    await expect(downloadPost("/reports/query/export", {}, "report.xlsx")).rejects.toMatchObject({ message: "گزارش خالی است." });
  });
});

// A request that gets no answer (no network, the server down, the connection cut while the answer arrives) explains
// itself in Persian on every path — api.*, the reports' Excel download, a streamed AI answer (DocChat, useAiStream) —
// not with the browser's «Failed to fetch»; a request the person cancelled stays an AbortError, which they tell apart.
describe("requests that get no answer", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  const NETWORK = { status: 0, code: "network", message: "ارتباط با سرور برقرار نشد؛ شبکه را بررسی کنید." };
  const cut = () => {
    throw new TypeError("network error");
  };

  it("explain it in Persian", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => {
      throw new TypeError("Failed to fetch");
    }));
    const failures = [
      api.get("/x"),
      downloadPost("/reports/export", {}, "report.xlsx"),
      streamSse("/rag/ask", { question: "?" }, () => {}),
    ].map((p) => p.then(() => null, (e) => e));
    for (const e of await Promise.all(failures)) {
      expect(e).toBeInstanceOf(ApiError);
      expect(e).toMatchObject(NETWORK);
      expect(errorMessage(e)).not.toMatch(/[A-Za-z0-9]/);
    }
    // a fetch that throws at once (not through its promise)
    vi.stubGlobal("fetch", vi.fn(() => cut()));
    await expect(api.get("/x")).rejects.toMatchObject(NETWORK);
    await expect(downloadPost("/reports/export", {}, "report.xlsx")).rejects.toMatchObject(NETWORK);
  });

  it("explain a connection cut while the answer arrives in Persian", async () => {
    // a streamed answer: the first event arrives, then the connection drops
    let reads = 0;
    const body = {
      getReader: () => ({
        read: async () => (reads++ === 0 ? { done: false, value: new TextEncoder().encode('data: {"type":"delta","text":"سلام"}\n\n') } : cut()),
      }),
    };
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, status: 200, headers: new Headers(), body })));
    const events: unknown[] = [];
    await expect(streamSse("/rag/ask", { question: "?" }, (e) => events.push(e))).rejects.toMatchObject(NETWORK);
    expect(events).toEqual([{ type: "delta", text: "سلام" }]);

    // an answer or a file cut off while it is read
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, status: 200, headers: new Headers(), text: async () => cut(), blob: async () => cut() })));
    await expect(api.get("/x")).rejects.toMatchObject(NETWORK);
    await expect(downloadPost("/reports/export", {}, "report.xlsx")).rejects.toMatchObject(NETWORK);
  });

  it("stay an AbortError when the person cancelled them", async () => {
    const aborted = () => {
      throw new DOMException("The operation was aborted.", "AbortError");
    };
    const ac = new AbortController();
    ac.abort();
    vi.stubGlobal("fetch", vi.fn(async () => aborted()));
    await expect(api.get("/x", undefined, ac.signal)).rejects.toMatchObject({ name: "AbortError" });
    await expect(streamSse("/rag/ask", {}, () => {}, ac.signal)).rejects.toMatchObject({ name: "AbortError" });
    // stopped while the answer streams
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, status: 200, headers: new Headers(), body: { getReader: () => ({ read: async () => aborted() }) } })));
    await expect(streamSse("/rag/ask", {}, () => {}, ac.signal)).rejects.toMatchObject({ name: "AbortError" });
  });
});
