// A document's text preview that cannot be read says why in Persian: the server's message (problem+json title), else
// the status in Persian digits — not «خطای 403». Run: npx vitest run src/modules/documents
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderRoutes, waitFor } from "@/modules/process/testing";
import { Preview } from "./DocumentPage";
import type { DocDetail } from "./types";

const doc = { id: "d1", name: "یادداشت.txt", preview: "text", visibleVersionId: "v1", previewRestricted: false } as DocDetail;

/** fetch answering the preview with this status and body. */
function answer(status: number, body: string) {
  vi.stubGlobal("fetch", vi.fn(async () => ({ ok: status < 400, status, headers: new Headers(), text: async () => body, json: async () => JSON.parse(body) })));
}

async function previewText() {
  const page = await renderRoutes([{ path: "/documents/d1", element: <Preview doc={doc} /> }], "/documents/d1");
  await waitFor(() => !!page.div.querySelector(".ant-alert, pre"), "the preview");
  const text = page.div.textContent ?? "";
  await page.unmount();
  return text;
}

describe("document text preview", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows the text", async () => {
    answer(200, "متن سند");
    expect(await previewText()).toContain("متن سند");
  });

  it("explains a refusal with the server's message", async () => {
    answer(403, JSON.stringify({ status: 403, code: "forbidden", title: "دسترسی لازم برای این کار را ندارید." }));
    expect(await previewText()).toContain("دسترسی لازم برای این کار را ندارید.");
  });

  it("names a status without a message in Persian digits", async () => {
    answer(413, "<html>Request Entity Too Large</html>");
    const text = await previewText();
    expect(text).toContain("خطای ۴۱۳");
    expect(text).not.toMatch(/[0-9]/);
  });
});
