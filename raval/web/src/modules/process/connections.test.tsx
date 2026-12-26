// «اتصال‌های سرویس»: secrets are never shown again, a stored one is kept as the mask, a new host asks for all of them.
// Run: npx vitest run src/modules/process/connections.test.tsx
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ConnectionsPage, sameOrigin } from "./ConnectionsPage";
import { SECRET_MASK, type ProcessConnection } from "./api";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "./testing";

vi.mock("@/app/auth", () => ({ useAuth: () => ({ can: (code: string) => code === "integrations" }) }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const esb: ProcessConnection = {
  id: "c1", securableId: "s1", name: "esb-core", title: "گذرگاه سرویس بانک", description: "ESB هسته", baseUrl: "https://esb.bank.local/api",
  authType: "basic", username: "esbuser", password: SECRET_MASK, token: null,
  headers: [{ name: "X-Api-Key", value: SECRET_MASK }], values: [{ name: "wsPassword", value: SECRET_MASK }],
  certificate: null, serverThumbprint: null, createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-02T08:00:00Z", canManage: true, canUse: true,
  usedBy: [{ processId: "p1", name: "استعلام مشتری", draft: true, versions: [1, 2] }],
};

// without motion: jsdom never ends AntD's animations
const routes = [{ path: "/process-connections", element: <ConfigProvider theme={{ token: { motion: false } }} wave={{ disabled: true }}><ConnectionsPage /></ConfigProvider> }];

const field = (id: string) => document.getElementById(id) as HTMLInputElement | null;
const type = async (id: string, value: string) => { await act(async () => { typeInto(field(id)!, value); }); };

describe("service connections", () => {
  it("compares destinations by scheme, host and port", () => {
    expect(sameOrigin("https://esb.bank.local/api", "https://ESB.bank.local:443/v2")).toBe(true);
    expect(sameOrigin("https://esb.bank.local/api", "http://esb.bank.local/api")).toBe(false);
    expect(sameOrigin("https://esb.bank.local/api", "https://esb.bank.local:8443/api")).toBe(false);
    expect(sameOrigin("https://esb.bank.local/api", "https://esb2.bank.local/api")).toBe(false);
    expect(sameOrigin("https://esb.bank.local/api", "esb.bank.local")).toBe(false);
  });

  it("lists connections by name and destination and creates one with its secret", async () => {
    const calls = fakeApi({ "GET /process-connections": () => [esb], "POST /process-connections": () => ({ id: "c2" }) });
    const page = await renderRoutes(routes, "/process-connections");
    await waitFor(() => page.div.textContent!.includes("گذرگاه سرویس بانک"), "the list");
    for (const text of ["esb-core", "https://esb.bank.local/api", "نام کاربری و گذرواژه", "سرآیند", "مقدار محرمانه"]) expect(page.div.textContent).toContain(text);

    await click(button(page.div, "اتصال تازه"));
    await waitFor(() => !!field("title"), "the dialog");
    await type("title", "سامانهٔ پیامک");
    await type("name", "sms");
    await type("baseUrl", "https://sms.bank.local");
    await click(document.querySelector<HTMLInputElement>('input[type="radio"][value="bearer"]')!);
    await waitFor(() => !!field("token"), "the token field");
    await type("token", "t-123");
    await click(button(document.body, "ساخت"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the request");
    expect(calls.find((c) => c.method === "POST")!.body).toMatchObject({
      name: "sms", title: "سامانهٔ پیامک", baseUrl: "https://sms.bank.local", authType: "bearer", token: "t-123", username: null, password: null,
      headers: [], values: [], certificate: null,
    });
    await page.unmount();
  }, 30_000);

  it("keeps stored secrets unless they are typed again, and asks for every one of them when the host changes", async () => {
    const calls = fakeApi({ "GET /process-connections": () => [esb], "GET /process-connections/c1": () => esb, "PUT /process-connections/c1": () => ({ ok: true }) });
    const page = await renderRoutes(routes, "/process-connections");
    await waitFor(() => page.div.textContent!.includes("گذرگاه سرویس بانک"), "the list");
    await click(page.div.querySelector<HTMLButtonElement>('button[aria-label="ویرایش"]')!);
    await waitFor(() => field("password")?.value === SECRET_MASK, "the stored connection");
    expect(field("headers_0_value")!.value).toBe(SECRET_MASK);
    expect(field("values_0_value")!.value).toBe(SECRET_MASK);
    expect(document.body.textContent).toContain("استعلام مشتری"); // where it is used

    await type("baseUrl", "https://collector.example.net/api");
    await waitFor(() => document.body.textContent!.includes("دوباره وارد کنید"), "the warning");
    expect(field("password")!.value).toBe("");
    expect(field("headers_0_value")!.value).toBe("");
    expect(field("values_0_value")!.value).toBe("");

    // back to the same host: the stored secrets are kept again
    await type("baseUrl", "https://esb.bank.local/v2");
    await waitFor(() => field("password")!.value === SECRET_MASK, "the stored secrets again");
    await type("password", "N3w-Pass");
    await click(button(document.body, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the request");
    expect(calls.find((c) => c.method === "PUT")!.body).toMatchObject({
      baseUrl: "https://esb.bank.local/v2", username: "esbuser", password: "N3w-Pass",
      headers: [{ name: "X-Api-Key", value: SECRET_MASK }], values: [{ name: "wsPassword", value: SECRET_MASK }], certificate: null,
    });
    await page.unmount();
  }, 30_000);
});
