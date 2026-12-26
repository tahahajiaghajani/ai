// Paged report and analytics tables: Persian page numbers, no pager for one page. Run: npx vitest run src/modules/reports
import { act } from "react";
import { createRoot } from "react-dom/client";
import { ConfigProvider, Table } from "antd";
import { afterEach, describe, expect, it } from "vitest";
import { setupDom } from "@/modules/process/testing";
import { faPagination } from "./format";

afterEach(() => {
  document.body.innerHTML = "";
});

async function table(rows: number) {
  setupDom();
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  const data = Array.from({ length: rows }, (_, i) => ({ id: i, step: `بررسی ${i}` }));
  await act(async () => {
    root.render(
      <ConfigProvider direction="rtl">
        <Table rowKey="id" dataSource={data} columns={[{ key: "step", dataIndex: "step", title: "مرحله" }]} pagination={faPagination(20)} />
      </ConfigProvider>,
    );
  });
  return { div, unmount: () => act(async () => root.unmount()) };
}

describe("table pages", () => {
  it("are numbered in Persian digits", async () => {
    const t = await table(45);
    expect([...t.div.querySelectorAll(".ant-pagination-item")].map((li) => li.textContent)).toEqual(["۱", "۲", "۳"]);
    expect(t.div.querySelector(".ant-pagination")!.textContent).not.toMatch(/[0-9]/);
    await t.unmount();
  });

  it("need no pager for a single page (the SLA-risk table showed a lone «1»)", async () => {
    const t = await table(5);
    expect(t.div.querySelector(".ant-pagination")).toBeNull();
    await t.unmount();
  });
});
