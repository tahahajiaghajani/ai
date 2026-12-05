// «درخواست دسترسی» where access stops a person: a page the server refuses names what refused it (extra.securableId) and
// offers the request for exactly that; the administration pages ask on the system root; the request page takes
// ?securable= and says who confirms first; the requester's manager confirms before the item's managers decide.
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import RequestAccessPage from "./RequestAccess";
import { Guard, ROOT_SECURABLE } from "../shared";
import { RequestsTable } from "../components/Workflows";
import { StartPage } from "@/modules/process/StartPage";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

const auth = vi.hoisted(() => ({ codes: new Set<string>() }));
vi.mock("@/app/auth", () => ({
  useAuth: () => ({ can: (c: string) => auth.codes.has(c), canAny: (cs: string[]) => cs.some((c) => auth.codes.has(c)) }),
}));

/** The server's refusal of GET `path`, naming the securable it was refused on; everything else goes to the fake API. */
function refuse(path: string, securableId: string) {
  const inner = globalThis.fetch;
  vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
    const url = new URL(input, "http://raval.test");
    if (url.pathname === `/api${path}` && (init?.method ?? "GET") === "GET")
      return {
        ok: false, status: 403,
        text: async () => JSON.stringify({ status: 403, code: "forbidden", title: "دسترسی لازم برای این کار را ندارید.", extra: { securableId } }),
      };
    return inner(input, init);
  }));
}

const target = (more: Record<string, unknown> = {}) => ({
  securable: { id: "s9", type: "process", title: null },
  mine: ["browse"],
  levels: [{ id: "l1", code: "submit", name: "ثبت و آغاز" }],
  pending: [],
  enabled: true,
  manager: null,
  expiryDays: 30,
  ...more,
});

/** Opens an AntD select (mousedown, as a pointer does) and clicks the visible option whose text holds the label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-dropdown:not(.ant-select-dropdown-hidden) .ant-select-item-option")]
    .find((o) => o.textContent?.includes(label));
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

const field = (root: ParentNode, label: string) =>
  [...root.querySelectorAll<HTMLElement>(".ant-form-item")].find((f) => f.querySelector("label")?.textContent?.includes(label));

describe("request access where access stops", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    auth.codes.clear();
    document.body.innerHTML = "";
  });

  it("offers the request on a refused page for what refused it, and sends it for that item", async () => {
    const calls = fakeApi({
      "GET /access-requests/target/s9": () => target({ manager: { id: "m1", name: "رئیس اداره" } }),
      "POST /access-requests": () => ({ id: "q1" }),
    });
    refuse("/processes/p1/start", "s9");
    const page = await renderRoutes([
      { path: "/processes/:id/start", element: <StartPage /> },
      { path: "/access/request", element: <RequestAccessPage /> },
    ], "/processes/p1/start");
    await waitFor(() => !!document.querySelector(".ant-result-403"), "the refusal");
    expect(document.body.textContent).toContain("این فرایند را نمی‌توانید آغاز کنید");

    await click(button(document.body, "درخواست دسترسی"));
    await waitFor(() => page.router.state.location.pathname === "/access/request", "the request page");
    expect(page.router.state.location.search).toBe("?securable=s9");
    await waitFor(() => !!field(document.body, "سطح دسترسی"), "the request form");
    // the item's title stays hidden from someone who may not browse it; the manager confirms first
    expect(document.body.textContent).toContain("موردی که به آن دسترسی ندارید");
    expect(document.body.textContent).toContain("نخست مدیرتان، رئیس اداره، درخواست را تأیید می‌کند.");
    await pick(field(document.body, "سطح دسترسی")!.querySelector(".ant-select")!, "ثبت و آغاز");
    typeInto(field(document.body, "دلیل")!.querySelector("textarea")!, "آغاز پرونده‌های شعبه");
    await click(button(document.body, "فرستادن درخواست"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the request");
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({ securableId: "s9", permissionLevelId: "l1", reason: "آغاز پرونده‌های شعبه", validTo: null });
    await waitFor(() => !!document.body.textContent?.includes("نخست مدیرتان آن را تأیید می‌کند"), "the confirmation");
    await page.unmount();
  });

  it("asks for administration rights on the system root, and says when requests are off", async () => {
    let enabled = true;
    fakeApi({
      [`GET /access-requests/target/${ROOT_SECURABLE}`]: () => target({ securable: { id: ROOT_SECURABLE, type: "system", title: "سامانه" }, enabled }),
    });
    const page = await renderRoutes([
      { path: "/admin/users", element: <Guard any={["manage_users"]}><div>فهرست کاربران</div></Guard> },
      { path: "/access/request", element: <RequestAccessPage /> },
    ], "/admin/users");
    expect(document.body.textContent).not.toContain("فهرست کاربران");
    await click(button(document.body, "درخواست دسترسی"));
    await waitFor(() => page.router.state.location.pathname === "/access/request", "the request page");
    expect(page.router.state.location.search).toBe(`?securable=${encodeURIComponent(ROOT_SECURABLE)}`);
    await waitFor(() => !!field(document.body, "سطح دسترسی"), "the request form");
    expect(document.body.textContent).toContain("سامانه");
    await page.unmount();

    enabled = false;
    const off = await renderRoutes([{ path: "/access/request", element: <RequestAccessPage /> }], `/access/request?securable=${ROOT_SECURABLE}`);
    await waitFor(() => !!document.body.textContent?.includes("درخواست دسترسی در این سامانه خاموش است"), "requests off");
    expect(field(document.body, "سطح دسترسی")).toBeUndefined();
    await off.unmount();
  });

  it("lets the requester's manager confirm before the item's managers decide", async () => {
    const calls = fakeApi({ "POST /access-requests/q1/approve": () => ({ assignmentId: null }) });
    const rows = [
      {
        id: "q1", step: "manager", status: "manager", requesterName: "کارشناس", securableType: "process", securableTitle: null, levelName: "ثبت و آغاز",
        reason: "آغاز پرونده‌ها", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2026-12-31T10:00:00Z", managerName: "رئیس اداره",
      },
      {
        id: "q2", step: "owners", status: "pending", requesterName: "کارشناس دیگر", securableType: "process", securableTitle: "وام مسکن", levelName: "خواندن",
        reason: "گزارش", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2026-12-31T10:00:00Z", endorsedByName: "رئیس اداره",
      },
    ];
    let changed = 0;
    const page = await renderRoutes([{ path: "/", element: <RequestsTable rows={rows} mode="approvals" onChanged={() => { changed++; }} /> }], "/");
    const first = document.querySelector('tr[data-row-key="q1"]')!;
    expect(first.textContent).toContain("در انتظار مدیر");
    expect(first.textContent).toContain("مهلت تا");
    expect(document.querySelector('tr[data-row-key="q2"]')!.textContent).toContain("تأیید مدیر: رئیس اداره");

    await click(button(first, "تأیید مدیر"));
    const modal = () => document.querySelector<HTMLElement>(".ant-modal");
    await waitFor(() => !!modal()?.querySelector("textarea"), "the manager's confirmation");
    expect(modal()!.textContent).toContain("موردی که به آن دسترسی ندارید");
    // no level, end or place to grant: the item's managers decide those
    expect(modal()!.querySelector(".ant-select")).toBeNull();
    typeInto(modal()!.querySelector("textarea")!, "لازم است");
    await click(button(modal()!, "تأیید و فرستادن برای مدیران دسترسی"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the confirmation");
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({ note: "لازم است" });
    await waitFor(() => changed > 0, "the list refreshed");
    await page.unmount();
  });
});
