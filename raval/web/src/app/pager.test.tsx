// The number of every page under a table (and a list) is Persian also where a tooltip and a screen reader read it: AntD
// writes it into each page item's title and aria-label itself, in Latin digits («2», «24»), whatever font draws the item.
// Run: npx vitest run src/app
import { act } from "react";
import { createRoot } from "react-dom/client";
import { ConfigProvider, Table } from "antd";
import { afterEach, describe, expect, it } from "vitest";
import { setupDom } from "@/modules/process/testing";
import { persianPagerDigits } from "./pager";
import { appConfig } from "./theme";

afterEach(() => {
  document.body.innerHTML = "";
});

const rows = Array.from({ length: 120 }, (_, i) => ({ id: i, name: `مورد ${i}` }));

/** What a tooltip or a screen reader reads of the pager: each title and aria-label inside it. */
function readOut(root: ParentNode) {
  return [...root.querySelectorAll(".ant-pagination [title], .ant-pagination [aria-label]")]
    .flatMap((el) => [el.getAttribute("title"), el.getAttribute("aria-label")])
    .filter((v): v is string => !!v);
}

const pageItems = (root: ParentNode) => [...root.querySelectorAll<HTMLElement>(".ant-pagination-item")];

/** A page item's accessible name (rc-pagination puts it on the item's link, which it makes a button). */
const nameOf = (li: Element) => (li.matches("[aria-label]") ? li : li.querySelector("[aria-label]"))?.getAttribute("aria-label");

/** Clicks the page item with this title (its link: the item's button). */
const goTo = (root: ParentNode, title: string) => pageItems(root).find((li) => li.getAttribute("title") === title)!.querySelector("a")!.click();

describe("page numbers", () => {
  it("are Persian in each page item's tooltip and accessible name", async () => {
    setupDom();
    const stop = persianPagerDigits(document.body);
    const div = document.createElement("div");
    document.body.appendChild(div);
    const root = createRoot(div);
    await act(async () => {
      root.render(
        <ConfigProvider {...appConfig}>
          <Table rowKey="id" dataSource={rows} columns={[{ key: "name", dataIndex: "name", title: "نام" }]} pagination={{ pageSize: 5, showSizeChanger: true }} />
        </ConfigProvider>,
      );
    });
    expect(pageItems(div).map((li) => li.getAttribute("title"))).toEqual(["۱", "۲", "۳", "۴", "۵", "۲۴"]);
    expect(pageItems(div).map(nameOf)).toEqual(["۱", "۲", "۳", "۴", "۵", "۲۴"]);
    expect(readOut(div).length).toBeGreaterThan(6);
    expect(readOut(div).join(" ")).not.toMatch(/[0-9]/);

    // another page: the items AntD writes then (new ones, and the ones it updates) are Persian too
    await act(async () => goTo(div, "۲۴"));
    expect(div.querySelector(".ant-pagination-item-active")!.getAttribute("title")).toBe("۲۴");
    expect(pageItems(div).map((li) => li.getAttribute("title"))).toEqual(["۱", "۲۰", "۲۱", "۲۲", "۲۳", "۲۴"]);
    expect(pageItems(div).map(nameOf)).toEqual(["۱", "۲۰", "۲۱", "۲۲", "۲۳", "۲۴"]);
    expect(readOut(div).join(" ")).not.toMatch(/[0-9]/);

    // a pager drawn after it stopped watching keeps AntD's digits (App.tsx watches for as long as the app runs)
    stop();
    await act(async () => goTo(div, "۱"));
    expect(pageItems(div).some((li) => /[0-9]/.test(li.getAttribute("title") ?? ""))).toBe(true);
    await act(async () => root.unmount());
  });

  it("leave every other title of the page as it is", async () => {
    setupDom();
    const stop = persianPagerDigits(document.body);
    const div = document.createElement("div");
    document.body.appendChild(div);
    const root = createRoot(div);
    await act(async () => {
      root.render(
        <ConfigProvider {...appConfig}>
          <span title="v2.4.1" aria-label="esb.bank.local:8443">۱</span>
        </ConfigProvider>,
      );
    });
    const span = div.querySelector("span[title]")!;
    expect(span.getAttribute("title")).toBe("v2.4.1");
    expect(span.getAttribute("aria-label")).toBe("esb.bank.local:8443");
    stop();
    await act(async () => root.unmount());
  });
});
