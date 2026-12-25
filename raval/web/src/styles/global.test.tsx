// The global stylesheet's rules over the markup AntD renders. jsdom applies a stylesheet's rules (getComputedStyle)
// though it lays nothing out, so these check that the rules reach the elements they are for.
// Run: npx vitest run src/styles/global.test.tsx
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { act } from "react";
import { createRoot } from "react-dom/client";
import { ConfigProvider, Table } from "antd";
import { afterEach, describe, expect, it } from "vitest";
import { setupDom } from "@/modules/process/testing";

const css = readFileSync(join(dirname(fileURLToPath(import.meta.url)), "global.css"), "utf8");

afterEach(() => {
  document.head.querySelectorAll("style[data-global]").forEach((s) => s.remove());
  document.body.innerHTML = "";
});

async function render(node: React.ReactNode) {
  setupDom();
  const style = document.createElement("style");
  style.dataset.global = "";
  style.textContent = css;
  document.head.appendChild(style);
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  await act(async () => root.render(<ConfigProvider direction="rtl">{node}</ConfigProvider>));
  return { div, unmount: () => act(async () => root.unmount()) };
}

describe("the global stylesheet", () => {
  it("lets a table wider than its box scroll inside it instead of widening the page", async () => {
    const columns = ["نام", "دسته", "وضعیت", "نسخه", "به‌روزرسانی"].map((title, i) => ({ title, dataIndex: `c${i}` }));
    const page = await render(<Table rowKey="c0" columns={columns} dataSource={[{ c0: "درخواست مرخصی", c1: "منابع انسانی" }]} pagination={false} />);
    // a table without scroll.x: AntD gives its box no overflow of its own
    const box = page.div.querySelector<HTMLElement>(".ant-table-wrapper .ant-table-content")!;
    expect(box.style.overflowX).toBe("");
    expect(getComputedStyle(box).overflowX).toBe("auto");
    expect(getComputedStyle(box).overflowY).toBe("hidden");
    await page.unmount();
  });

  it("keeps a screen reader's text out of sight", async () => {
    const page = await render(<span className="sr-only">بورد</span>);
    const text = getComputedStyle(page.div.querySelector(".sr-only")!);
    expect([text.position, text.width, text.height, text.overflow]).toEqual(["absolute", "1px", "1px", "hidden"]);
    await page.unmount();
  });
});
