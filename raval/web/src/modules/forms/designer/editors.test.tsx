// A choice field's options: «استان‌های ایران» fills them with Iran's 31 provinces (lib/provinces: the code as the value, the
// Persian name as the label), asking first when the field has options of its own. Run: npx vitest run src/modules/forms
import { act } from "react";
import { createRoot } from "react-dom/client";
import { App as AntApp, ConfigProvider } from "antd";
import { afterEach, describe, expect, it } from "vitest";
import type { Option } from "@/components/forms/schema";
import { PROVINCE_OPTIONS } from "@/lib/provinces";
import { button, click, setupDom, waitFor } from "@/modules/process/testing";
import { OptionsEditor } from "./editors";

async function render(value: Option[], changes: Option[][]) {
  setupDom();
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  await act(async () =>
    root.render(
      <ConfigProvider direction="rtl">
        <AntApp>
          <OptionsEditor value={value} onChange={(v) => changes.push(v)} />
        </AntApp>
      </ConfigProvider>,
    ));
  return { div, unmount: async () => { await act(async () => root.unmount()); div.remove(); } };
}

describe("a choice field's options", () => {
  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("are Iran's provinces at a click", async () => {
    const changes: Option[][] = [];
    const page = await render([], changes);
    await click(button(page.div, "استان‌های ایران"));
    expect(changes).toEqual([PROVINCE_OPTIONS]);
    expect(changes[0]).toHaveLength(31);
    expect(changes[0][23]).toEqual({ value: "IR-23", label: "تهران" });
    await page.unmount();
  });

  it("replace the field's own options once that is confirmed", async () => {
    const changes: Option[][] = [];
    const page = await render([{ value: "tehran", label: "تهران" }, { value: "isfahan", label: "اصفهان" }], changes);
    await click(button(page.div, "استان‌های ایران"));
    expect(changes).toEqual([]);
    await waitFor(() => !!document.querySelector(".ant-popconfirm"), "the question");
    expect(document.querySelector(".ant-popconfirm")!.textContent).toContain("گزینه‌ها با ۳۱ استان ایران جایگزین شود؟");
    await click(button(document.body, "جایگزین شود"));
    expect(changes).toEqual([PROVINCE_OPTIONS]);
    await page.unmount();
  });
});
