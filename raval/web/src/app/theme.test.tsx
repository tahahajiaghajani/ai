// Page numbers under every multi-page table (and list) of the app are drawn with Persian digits: the app's theme gives the
// pager the Farsi-digits build of the bundled Vazirmatn, which draws 0–9 as ۰–۹. AntD has no app-wide itemRender, so
// tables without faPagination (reports/format.ts) showed «1 2 3». Run: npx vitest run src/app
import { act } from "react";
import { createRoot } from "react-dom/client";
import { ConfigProvider, Table } from "antd";
import faIR from "antd/locale/fa_IR";
import { afterEach, describe, expect, it } from "vitest";
import { setupDom } from "@/modules/process/testing";
import { theme } from "./theme";

afterEach(() => {
  document.body.innerHTML = "";
});

/** The CSS rules AntD wrote for the page (its styles live in <style> elements). */
const css = () => [...document.querySelectorAll("style")].map((s) => s.textContent ?? "").join("\n");

/** The value a rule for this selector gives the font custom property. */
function fontOf(selector: RegExp): string | undefined {
  for (const rule of css().match(/[^{}]+\{[^{}]*\}/g) ?? []) {
    const [sel, body] = rule.split("{");
    if (!selector.test(sel.trim())) continue;
    const m = /--ant-font-family:([^;}]+)/.exec(body);
    if (m) return m[1].trim();
  }
  return undefined;
}

describe("the app theme", () => {
  it("draws the page numbers of any table with Persian digits", async () => {
    setupDom();
    const div = document.createElement("div");
    document.body.appendChild(div);
    const root = createRoot(div);
    const rows = Array.from({ length: 45 }, (_, i) => ({ id: i, name: `مورد ${i}` }));
    await act(async () => {
      root.render(
        <ConfigProvider direction="rtl" locale={faIR} theme={theme}>
          <Table rowKey="id" dataSource={rows} columns={[{ key: "name", dataIndex: "name", title: "نام" }]} pagination={{ pageSize: 20 }} />
        </ConfigProvider>,
      );
    });
    expect(div.querySelectorAll(".ant-pagination-item")).toHaveLength(3);
    // the pager's own font: the Farsi-digits Vazirmatn first; the rest of the app keeps the regular one
    expect(fontOf(/\.ant-pagination$/)).toMatch(/^"Vazirmatn FD",\s*Vazirmatn/);
    expect(fontOf(/^\.css-var-[^.\s]+$/)).toMatch(/^Vazirmatn/);
    await act(async () => root.unmount());
  });
});
