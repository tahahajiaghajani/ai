// The sign-in gate while the web edition's server prepares its database (503 «starting», «migrating»): it waits and says
// so, then shows the first-run page, which asks for the code of SETUP_TOKEN unless the address carries it.
import { act } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { button, fakeApi, problem, renderRoutes, typeInto } from "@/modules/process/testing";
import { AuthProvider } from "./auth";
import { isWeb, setEdition } from "./edition";

const meta = { app: { name: "روال", nameEn: "Raval", tagline: "", version: "1.0.0" }, org: { name: "بانک نمونه" }, firstRun: true, directory: false, sso: false, edition: "web" };
const gate = [{ path: "*", element: <AuthProvider>درون برنامه</AuthProvider> }];
const wait = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });

describe("the gate while the server starts", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    history.replaceState(null, "", "/");
    setEdition("server");
    document.body.innerHTML = "";
  });

  it("waits for it, says so, and then asks for the code of the setup", async () => {
    let starts = 3;
    const calls = fakeApi({
      "GET /meta": () => (starts-- > 0 ? problem(503, starts > 1 ? "starting" : "migrating", "پایگاه داده آماده می‌شود.") : meta),
      "GET /auth/me": () => problem(401, "unauthorized", "وارد شوید."),
      "POST /setup/first-admin": () => ({ ok: true }),
    });
    const page = await renderRoutes(gate, "/");
    await wait(4000);
    expect(page.div.textContent).toContain("در حال آماده‌سازی سامانه…");
    await wait(60_000);
    expect(calls.filter((c) => c.path === "/meta")).toHaveLength(4);
    expect(isWeb()).toBe(true);
    expect(page.div.textContent).toContain("SETUP_TOKEN");
    const field = page.div.querySelector<HTMLInputElement>("input#token")!;
    expect(field).toBeTruthy();
    await act(async () => {
      typeInto(field, "کد-راه‌اندازی");
      const text = { username: "admin", displayName: "مدیر سامانه", password: "Raval@Test1405", password2: "Raval@Test1405" } as Record<string, string>;
      for (const [id, v] of Object.entries(text)) {
        const input = page.div.querySelector<HTMLInputElement>(`input#${id}`);
        if (input) typeInto(input, v);
      }
    });
    await act(async () => { (page.div.querySelector("button[type=submit]") as HTMLElement).click(); });
    await wait(1000);
    expect(calls.find((c) => c.method === "POST")?.body).toMatchObject({ token: "کد-راه‌اندازی", username: "admin" });
  });

  it("takes the code from the address", async () => {
    history.replaceState(null, "", "/?token=setup-token-1234");
    fakeApi({ "GET /meta": () => meta, "GET /auth/me": () => problem(401, "unauthorized", "وارد شوید.") });
    const page = await renderRoutes(gate, "/");
    await wait(1000);
    expect(page.div.querySelector("input#token")).toBeNull();
    expect(page.div.querySelector("button[type=submit]")).toBeTruthy();
  });

  it("does not wait for a refusal: what is wrong is said at once", async () => {
    const calls = fakeApi({ "GET /meta": () => problem(503, "db_auth", "رمز پایگاه داده در متغیر DATABASE_URL درست نیست."), "GET /auth/me": () => problem(503, "db_auth", "…") });
    const page = await renderRoutes(gate, "/");
    await wait(15_000);
    expect(page.div.textContent).toContain("رمز پایگاه داده در متغیر DATABASE_URL درست نیست.");
    expect(button(page.div, "تلاش دوباره")).toBeTruthy();
    expect(calls.filter((c) => c.path === "/meta").length).toBeLessThanOrEqual(3);
  });
});
