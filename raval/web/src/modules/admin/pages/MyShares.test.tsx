// «اشتراک‌های من»: the items a person shared, with whom and until when, and taking a share back — an item they may no
// longer read is listed without its title (the server hides it).
import { afterEach, describe, expect, it, vi } from "vitest";
import { MyShares } from "./MyAccess";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";

describe("my shares", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("lists what the person shared and takes a share back", async () => {
    let shares = [
      {
        id: "a1", securableId: "s1", type: "document", title: "قرارداد شعبه", principal: { type: "group", id: "g1", name: "تیم حقوقی" },
        levelName: "خواندن", validTo: "2027-03-05T20:29:59Z", grantedAt: "2026-12-01T10:00:00Z",
      },
      {
        id: "a2", securableId: "s2", type: "record", title: null, principal: { type: "user", id: "p1", name: "علی" },
        levelName: "ویرایش", validTo: null, grantedAt: "2026-11-01T10:00:00Z",
      },
    ];
    const calls = fakeApi({
      "GET /sharing/mine": () => shares,
      "DELETE /securables/s1/permissions/a1": () => {
        shares = shares.filter((s) => s.id !== "a1");
        return { ok: true };
      },
    });
    const page = await renderRoutes([{ path: "/", element: <MyShares /> }], "/");
    await waitFor(() => !!document.querySelector('tr[data-row-key="a1"]'), "the shares");
    const first = document.querySelector('tr[data-row-key="a1"]')!.textContent!;
    expect(first).toContain("قرارداد شعبه");
    expect(first).toContain("تیم حقوقی");
    expect(first).toContain("سند");
    const second = document.querySelector('tr[data-row-key="a2"]')!.textContent!;
    expect(second).toContain("موردی که اکنون به آن دسترسی ندارید");
    expect(second).toContain("بی‌پایان");

    await click(button(document.querySelector('tr[data-row-key="a1"]')!, "لغو اشتراک"));
    await waitFor(() => !!document.querySelector(".ant-popconfirm-buttons .ant-btn-primary"), "the confirmation");
    await click(document.querySelector<HTMLElement>(".ant-popconfirm-buttons .ant-btn-primary")!);
    await waitFor(() => calls.some((c) => c.method === "DELETE"), "taking the share back");
    await waitFor(() => !document.querySelector('tr[data-row-key="a1"]'), "the list without it");
    await page.unmount();
  });
});
