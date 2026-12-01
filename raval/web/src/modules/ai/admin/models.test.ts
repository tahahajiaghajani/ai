import { describe, expect, it } from "vitest";
import { currentModelUpload, modelPatch, trackModelUpload } from "./models";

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
