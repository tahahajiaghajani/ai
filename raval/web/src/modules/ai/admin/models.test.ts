import { afterEach, describe, expect, it, vi } from "vitest";
import { currentModelUpload, modelPatch, trackModelUpload, uploadModel } from "./models";

describe("model edit form", () => {
  it("clears the context-length override when the field is emptied", () => {
    expect(modelPatch({ role: "chat", ctx: "" }, true).ctx).toBe(0);
    expect(modelPatch({ role: "chat", ctx: undefined }, true).ctx).toBe(0);
    expect(modelPatch({ role: "chat", ctx: " 8192 " }, true).ctx).toBe(8192);
  });

  it("sends no context length from the register form and reads args as one line", () => {
    const patch = modelPatch({ role: "embed", args: " --jinja  -fa on " }, false);
    expect(patch.ctx).toBeUndefined();
    expect(patch.args).toEqual(["--jinja", "-fa", "on"]);
    expect(modelPatch({ args: "" }, true).args).toEqual([]);
  });
});

describe("model upload", () => {
  it("stays visible while it runs (outside the tab) and refuses a second one", async () => {
    let finish!: () => void;
    let progress!: (p: number) => void;
    const first = trackModelUpload("big.gguf", (onProgress) => {
      progress = onProgress;
      return new Promise<string>((resolve) => (finish = () => resolve("ok")));
    });
    expect(currentModelUpload()).toEqual({ name: "big.gguf", percent: 0 });
    progress(42);
    expect(currentModelUpload()).toEqual({ name: "big.gguf", percent: 42 });
    await expect(trackModelUpload("big.gguf", async () => "again")).rejects.toThrow("big.gguf");
    finish();
    await expect(first).resolves.toBe("ok");
    expect(currentModelUpload()).toBeNull();
  });

  it("ends when the upload fails", async () => {
    await expect(trackModelUpload("bad.gguf", async () => Promise.reject(new Error("boom")))).rejects.toThrow("boom");
    expect(currentModelUpload()).toBeNull();
  });
});

describe("model upload request", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  /** XMLHttpRequest answering the upload with this status and body. */
  function answer(status: number, body: string) {
    vi.stubGlobal("XMLHttpRequest", class {
      status = 0;
      responseText = "";
      upload: { onprogress: ((e: ProgressEvent) => void) | null } = { onprogress: null };
      onload: (() => void) | null = null;
      onerror: (() => void) | null = null;
      open() {}
      setRequestHeader() {}
      send() {
        this.status = status;
        this.responseText = body;
        queueMicrotask(() => this.onload?.());
      }
    });
  }

  it("names a refusal without a Persian title in Persian digits (a proxy's limit on gigabytes)", async () => {
    answer(413, "<html><body>413 Request Entity Too Large</body></html>");
    await expect(uploadModel(new File(["gguf"], "big.gguf"), {}, () => {})).rejects.toMatchObject({ status: 413, message: "خطای ۴۱۳" });
  });

  it("keeps the server's Persian title", async () => {
    answer(409, JSON.stringify({ status: 409, code: "exists", title: "مدلی با این نام هست." }));
    await expect(uploadModel(new File(["gguf"], "big.gguf"), {}, () => {})).rejects.toMatchObject({ status: 409, code: "exists", message: "مدلی با این نام هست." });
  });
});
