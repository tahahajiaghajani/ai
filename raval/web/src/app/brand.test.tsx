// The app's look (docs/spec/DEMO.md §5) where it is more than tokens: the sign-in page's brand panel beside its card (and
// the card still signs in), the page header's badge of the menu section, and the AntD classes brand.css styles (primary
// buttons for the gradient, borderless cards). Run: npx vitest run src/app/brand
import { act } from "react";
import { createRoot } from "react-dom/client";
import { Button, Card, ConfigProvider } from "antd";
import { AppstoreOutlined } from "@ant-design/icons";
import { afterEach, describe, expect, it, vi } from "vitest";
import { PageHeader, SectionIcon } from "@/components/PageHeader";
import { button, click, fakeApi, problem, renderRoutes, setupDom, typeInto, waitFor } from "@/modules/process/testing";
import { AuthProvider, type Meta } from "./auth";
import { appConfig } from "./theme";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const meta: Meta = {
  app: { name: "روال", nameEn: "Raval", tagline: "فرایندساز، فرم‌ساز و دستیار هوشمند سازمانی", version: "1.4.0" },
  org: { name: "بانک نمونه" },
  firstRun: false,
  directory: false,
  sso: false,
};

/** Renders inside the app's ConfigProvider (its theme and borderless cards). */
async function render(node: React.ReactNode) {
  setupDom();
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  await act(async () => root.render(<ConfigProvider {...appConfig}>{node}</ConfigProvider>));
  return { div, unmount: () => act(async () => root.unmount()) };
}

describe("the sign-in page", () => {
  it("shows the brand panel — the name and its one line — beside the card, and the card signs in", async () => {
    let signedIn = false;
    const calls = fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => signedIn
        ? { user: { id: "u1", username: "admin", displayName: "مدیر", isSystemAdmin: false, mfaEnabled: false, mustChangePassword: false }, mfaPassed: true, permissions: [] }
        : problem(401, "unauthorized", "وارد نشده‌اید."),
      "POST /auth/login": () => { signedIn = true; return { status: "ok" }; },
    });
    const page = await renderRoutes([{ path: "/", element: <AuthProvider><p className="the-app">برنامه</p></AuthProvider> }], "/");
    await waitFor(() => !!page.div.querySelector(".raval-signin-card form"), "the sign-in page");

    const brand = page.div.querySelector(".raval-signin-brand")!;
    expect(brand.querySelector("h1")!.textContent).toBe("روال");
    expect(brand.textContent).toContain("فرایندساز، فرم‌ساز و دستیار هوشمند سازمانی");
    const card = page.div.querySelector<HTMLElement>(".raval-signin-card")!;
    expect(card.textContent).toContain("ورود به روال");
    expect(card.textContent).toContain("بانک نمونه");
    // the card heads the form column; what goes under it (the demo's quick sign-in) follows it there
    expect(page.div.querySelector(".raval-signin-main")!.firstElementChild).toBe(card);

    await act(async () => {
      typeInto(card.querySelector<HTMLInputElement>("#username")!, "admin");
      typeInto(card.querySelector<HTMLInputElement>("#password")!, "secret");
    });
    await click(button(card, "ورود"));
    await waitFor(() => !!page.div.querySelector(".the-app"), "the app after signing in");
    expect(calls.find((c) => c.method === "POST" && c.path === "/auth/login")!.body).toEqual({ username: "admin", password: "secret" });
    await page.unmount();
  });

  it("puts the demo's quick sign-in under the card, at the card's width, while demo mode is on", async () => {
    fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => problem(401, "unauthorized", "وارد نشده‌اید."),
      "GET /auth/demo": () => ({
        notice: "نسخهٔ نمایشی — همهٔ نام‌ها و داده‌ها ساختگی‌اند",
        accounts: [{ id: "d1", username: "dev.ghasemi", displayName: "محمد قاسمی", title: "کارشناس ارشد نرم‌افزار", unit: "ادارهٔ توسعهٔ نرم‌افزار", roles: [], color: "#4263eb", hints: ["منابع انسانی"], admin: false }],
      }),
    });
    const page = await renderRoutes([{ path: "/", element: <AuthProvider><p>برنامه</p></AuthProvider> }], "/");
    await waitFor(() => !!page.div.querySelector(".demo-quick-sign-in"), "the quick sign-in");
    const card = page.div.querySelector<HTMLElement>(".raval-signin-card")!;
    const below = page.div.querySelector<HTMLElement>(".raval-signin-below")!;
    expect(card.querySelector(".demo-quick-sign-in")).toBeNull();
    expect(below.querySelector(".demo-quick-sign-in")!.textContent).toContain("محمد قاسمی");
    expect(card.nextElementSibling).toBe(below);
    expect(below.style.width).toBe(card.style.width);
    await page.unmount();
  });
});

describe("the page header", () => {
  it("shows the icon of the page's menu section in a badge, a page's own icon instead of it, or none", async () => {
    const page = await render(
      <SectionIcon.Provider value={<AppstoreOutlined />}>
        <PageHeader title="فضاهای کاری" actions={<Button>تازه</Button>} />
        <PageHeader title="گزارش" icon={<span className="own-icon" />} />
        <PageHeader title="بی‌نشان" icon={null} />
      </SectionIcon.Provider>,
    );
    const [section, own, none] = [...page.div.querySelectorAll<HTMLElement>(".raval-page-header")];
    expect(section.querySelector(".raval-page-icon .anticon-appstore")).not.toBeNull();
    expect(section.querySelector("h4")!.textContent).toBe("فضاهای کاری");
    expect(section.querySelector(".raval-page-actions")!.textContent).toBe("تازه");
    expect(own.querySelector(".raval-page-icon .own-icon")).not.toBeNull();
    expect(own.querySelector(".anticon-appstore")).toBeNull();
    expect(none.querySelector(".raval-page-icon")).toBeNull();
    await page.unmount();
  });
});

describe("the theme's components", () => {
  it("gives primary buttons the classes brand.css paints with the gradient, and cards no border", async () => {
    const page = await render(
      <>
        <Button type="primary">ذخیره</Button>
        <Button type="primary" danger>حذف</Button>
        <Button>انصراف</Button>
        <Card title="کارت">متن</Card>
      </>,
    );
    const [primary, danger, plain] = [...page.div.querySelectorAll("button")];
    const painted = (b: Element) => b.matches(".ant-btn.ant-btn-color-primary.ant-btn-variant-solid");
    expect(painted(primary)).toBe(true);
    expect(painted(danger)).toBe(false);
    expect(painted(plain)).toBe(false);
    expect(page.div.querySelector(".ant-card")!.classList.contains("ant-card-bordered")).toBe(false);
    // the brand's tokens reach AntD's variables
    const css = [...document.querySelectorAll("style")].map((s) => s.textContent ?? "").join("\n");
    expect(css).toMatch(/--ant-color-primary:\s*#4263eb/);
    expect(css).toMatch(/--ant-control-height:\s*36px/);
    expect(css).toMatch(/--ant-border-radius:\s*10px/);
    await page.unmount();
  });
});
