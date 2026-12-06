// The app's pages: a module's public pages (a printed record's QR opens /verify/:token) are for anyone holding the paper —
// no sign-in, no shell —, every other page is inside the sign-in and the shell. Run: npx vitest run src/app
import { act, type ReactNode } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("./modules", () => ({
  allRoutes: () => [{ path: "home", element: <p className="inside">کار من</p> }],
  allPublicRoutes: () => [{ path: "/verify/:token", element: <p className="public">صحت‌سنجی</p> }],
}));
// the sign-in and the shell as markers: the real ones ask the server who is signed in
vi.mock("./auth", () => ({ AuthProvider: ({ children }: { children: ReactNode }) => <div className="sign-in">{children}</div> }));
vi.mock("./AppShell", async () => {
  const { Outlet } = await import("react-router");
  return { AppShell: () => <div className="shell"><Outlet /></div> };
});

afterEach(() => {
  document.body.innerHTML = "";
});

describe("the app's pages", () => {
  it("opens a module's public page without the sign-in or the shell, and every other page inside both", async () => {
    // the router reads the address the app opens at
    window.history.replaceState(null, "", "/verify/AbC123_-xyz");
    const { App } = await import("./App");
    const div = document.createElement("div");
    document.body.appendChild(div);
    const root = createRoot(div);
    await act(async () => root.render(<App />));

    expect(div.querySelector(".public")?.textContent).toBe("صحت‌سنجی");
    expect(div.querySelector(".sign-in")).toBeNull();
    expect(div.querySelector(".shell")).toBeNull();

    await act(async () => {
      window.history.pushState(null, "", "/home");
      window.dispatchEvent(new PopStateEvent("popstate"));
    });
    expect(div.querySelector(".sign-in .shell .inside")?.textContent).toBe("کار من");
    expect(div.querySelector(".public")).toBeNull();
    await act(async () => root.unmount());
  });
});
