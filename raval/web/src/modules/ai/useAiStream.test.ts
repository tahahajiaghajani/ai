import { act, createElement } from "react";
import { createRoot } from "react-dom/client";
import { describe, expect, it, vi } from "vitest";

/** Each streamSse call stays open until the test ends it; aborting rejects it, as fetch does. */
const calls: { onEvent: (e: any) => void; finish: () => void }[] = [];
vi.mock("@/app/api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/app/api")>()),
  streamSse: (_path: string, _body: unknown, onEvent: (e: any) => void, signal?: AbortSignal) =>
    new Promise<void>((resolve, reject) => {
      calls.push({ onEvent, finish: resolve });
      signal?.addEventListener("abort", () => reject(new DOMException("aborted", "AbortError")));
    }),
}));

const { useAiStream } = await import("./useAiStream");
type Stream = ReturnType<typeof useAiStream>;

(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;

function mount() {
  let stream!: Stream;
  const Probe = () => {
    stream = useAiStream();
    return null;
  };
  act(() => createRoot(document.createElement("div")).render(createElement(Probe)));
  return () => stream;
}

describe("useAiStream", () => {
  it("is idle after reset() during an answer (the aborted call writes nothing)", async () => {
    const stream = mount();
    let pending!: Promise<{ status: string; text: string }>;
    act(() => {
      pending = stream().start("/ai/chat", {});
    });
    act(() => calls[calls.length - 1].onEvent({ type: "delta", text: "پاسخ نیمه" }));
    await act(async () => {
      stream().reset();
      await pending;
    });
    expect(stream().status).toBe("idle");
    expect(stream().text).toBe("");
    // the caller of the aborted call still learns how its own call ended
    expect(await pending).toMatchObject({ status: "cancelled", text: "پاسخ نیمه" });
  });

  it("does not mark a restarted stream as cancelled", async () => {
    const stream = mount();
    let first!: Promise<{ status: string; text: string }>;
    act(() => {
      first = stream().start("/rag/ask", { q: 1 });
    });
    act(() => calls[calls.length - 1].onEvent({ type: "delta", text: "قبلی" }));
    await act(async () => {
      void stream().start("/rag/ask", { q: 2 });
      await first;
    });
    expect(stream().status).toBe("waiting");
    expect(stream().text).toBe("");
    expect(await first).toMatchObject({ status: "cancelled", text: "قبلی" });
    await act(async () => {
      calls[calls.length - 1].onEvent({ type: "final", model: "m", provider: "p", tokensIn: 1, tokensOut: 1, durationMs: 1, queueMs: 0 });
      calls[calls.length - 1].finish();
    });
    expect(stream().status).toBe("done");
  });
});
