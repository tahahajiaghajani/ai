// Separation of duties (دسترسی‌ها ← تفکیک وظایف): a rule pairs two roles or groups, or two permission levels on one item
// (warning when one level holds every right of the other); a rule is edited in place (saying which exceptions end when
// its sides change); a violation is accepted as an exception until a date and the exception revoked; those who only
// audit see all of it and change nothing.
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as DateObjectModule from "react-date-object";
import * as PersianModule from "react-date-object/calendars/persian";
import * as PersianFaModule from "react-date-object/locales/persian_fa";
import { Sod, exceptionDays, type SodRule } from "../components/Sod";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

const auth = vi.hoisted(() => ({ codes: new Set<string>() }));
vi.mock("@/app/auth", () => ({
  useAuth: () => ({ can: (c: string) => auth.codes.has(c), canAny: (cs: string[]) => cs.some((c) => auth.codes.has(c)) }),
}));

const unwrap = (m: any): any => (m && typeof m === "object" && "default" in m && m.default !== m ? unwrap(m.default) : m);
const DateObject = unwrap(DateObjectModule);
const persian = unwrap(PersianModule);
const persian_fa = unwrap(PersianFaModule);

/** The options of this select's own dropdown (the form has several, and a closed one may linger while it animates). */
function options(select: Element) {
  const input = select.querySelector("input");
  const id = input?.getAttribute("aria-controls") ?? input?.getAttribute("aria-owns");
  const dropdown = id ? document.getElementById(id)?.closest(".ant-select-dropdown") : null;
  return [...(dropdown?.querySelectorAll<HTMLElement>(".ant-select-item-option") ?? [])];
}

/** Opens an AntD select (mousedown, as a pointer does) unless it is open, and waits for its options. */
async function open(select: Element) {
  if (options(select).length === 0) await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  await waitFor(() => options(select).length > 0, "the options");
  return options(select);
}

/** Clicks the select's option with this text (or holding it). */
async function pick(select: Element, label: string) {
  await open(select);
  const option = () => options(select).find((o) => o.textContent?.trim() === label) ?? options(select).find((o) => o.textContent?.includes(label));
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

const field = (root: ParentNode, label: string) =>
  [...root.querySelectorAll<HTMLElement>(".ant-form-item")].find((f) => f.querySelector("label")?.textContent?.includes(label));
const radio = (root: ParentNode, label: string) =>
  [...root.querySelectorAll<HTMLLabelElement>("label.ant-radio-wrapper")].find((l) => l.textContent?.includes(label))!.querySelector("input")!;
const drawer = () => document.querySelector<HTMLElement>(".ant-drawer-open")!;
const modal = () => document.querySelector<HTMLElement>(".ant-modal");
const has = (text: string) => !!document.body.textContent?.includes(text);

const levels = [
  { id: "l-c", name: "مشارکت", scope: "object", permissions: ["browse", "view", "add", "edit", "delete", "start"] },
  { id: "l-a", name: "تأیید", scope: "object", permissions: ["browse", "view", "add", "edit", "delete", "start", "approve", "monitor"] },
  { id: "l-o", name: "فقط تأیید", scope: "object", permissions: ["browse", "view", "approve"] },
  { id: "l-g", name: "حسابرس سامانه", scope: "global", permissions: ["audit_log"] },
];

const rule: SodRule = {
  id: "r1", name: "ثبت و تأیید", enforcement: "block", description: null,
  leftType: "role", leftId: "ro1", leftName: "ثبت پرداخت", rightType: "group", rightId: "g1", rightName: "تأییدکنندگان", exceptions: 2,
};

describe("separation of duties", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    auth.codes.clear();
    document.body.innerHTML = "";
  });

  it("pairs two permission levels on one item and warns when one level holds the other", async () => {
    const calls = fakeApi({
      "GET /admin/sod/rules": () => [],
      "GET /admin/sod/violations": () => [],
      "GET /permission-levels": () => levels,
      "GET /admin/access/securables": () => [{ id: "s1", type: "workspace", title: "فهرست پرداخت‌ها", inherits: false }],
      "POST /admin/sod/rules": () => ({ id: "r9" }),
    });
    auth.codes.add("manage_security");
    const page = await renderRoutes([{ path: "/", element: <Sod /> }], "/");
    await waitFor(() => has("قاعده‌ای تعریف نشده است"), "the rules");
    await click(button(document.body, "قاعدهٔ تازه"));
    await waitFor(() => !!drawer() && !!field(drawer(), "نام قاعده"), "the rule form");
    typeInto(field(drawer(), "نام قاعده")!.querySelector("input")!, "ثبت و تأیید روی فهرست پرداخت");
    await click(radio(drawer(), "دو سطح دسترسی روی یک مورد"));
    await waitFor(() => !!field(drawer(), "سطح اول"), "the level sides");

    await pick(field(drawer(), "مورد")!.querySelector(".ant-select")!, "فهرست پرداخت‌ها");
    const first = field(drawer(), "سطح اول")!.querySelector(".ant-select")!;
    // a global level means something only on the system root
    expect((await open(first)).map((o) => o.textContent)).toEqual(["مشارکت", "تأیید", "فقط تأیید"]);
    await pick(first, "مشارکت");
    await pick(field(drawer(), "سطح دوم")!.querySelector(".ant-select")!, "تأیید");
    await waitFor(() => !!drawer().querySelector(".ant-alert-warning"), "the warning");
    expect(drawer().querySelector(".ant-alert-warning")!.textContent).toContain("«تأیید» همهٔ مجوزهای «مشارکت» را دارد");

    await pick(field(drawer(), "سطح دوم")!.querySelector(".ant-select")!, "فقط تأیید");
    await waitFor(() => !drawer().querySelector(".ant-alert-warning"), "the warning gone");
    await click(button(drawer(), "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the rule saved");
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({
      name: "ثبت و تأیید روی فهرست پرداخت", enforcement: "block", description: null,
      leftType: "level", leftId: "l-c", rightType: "level", rightId: "l-o", securableId: "s1",
    });
    await page.unmount();
  });

  it("edits a rule in place and says which exceptions end when its sides change", async () => {
    const calls = fakeApi({
      "GET /admin/sod/rules": () => [rule, { ...rule, id: "r2", name: "سطح‌ها", leftType: "level", leftId: "l-c", leftName: "مشارکت", rightType: "level",
        rightId: "l-o", rightName: "فقط تأیید", securableId: "s1", securableType: "workspace", securableTitle: "فهرست پرداخت‌ها", exceptions: 0 }],
      "GET /admin/sod/violations": () => [],
      "GET /permission-levels": () => levels,
      "GET /admin/access/securables": () => [],
      "GET /directory/search": () => [{ type: "group", id: "g2", name: "بازبینان پرداخت" }, { type: "group", id: "g1", name: "تأییدکنندگان" }],
      "PUT /admin/sod/rules/r1": () => ({ ok: true }),
    });
    auth.codes.add("manage_security");
    const page = await renderRoutes([{ path: "/", element: <Sod /> }], "/");
    await waitFor(() => !!document.querySelector('tr[data-row-key="r1"]'), "the rules");
    expect(document.querySelector('tr[data-row-key="r1"]')!.textContent).toContain("سمت «ثبت پرداخت» × گروه «تأییدکنندگان»");
    expect(document.querySelector('tr[data-row-key="r2"]')!.textContent).toContain("سطح «مشارکت» × سطح «فقط تأیید» روی فضای کاری «فهرست پرداخت‌ها»");

    // a level rule opens with its item named, though the search has not brought it
    await click(button(document.querySelector('tr[data-row-key="r2"]')!, "ویرایش"));
    await waitFor(() => !!drawer() && !!field(drawer(), "سطح اول"), "the level rule");
    expect(field(drawer(), "مورد")!.textContent).toContain("فضای کاری «فهرست پرداخت‌ها»");
    expect(field(drawer(), "سطح دوم")!.textContent).toContain("فقط تأیید");
    await click(drawer().querySelector<HTMLElement>(".ant-drawer-close")!);
    await waitFor(() => !document.querySelector(".ant-drawer-open"), "the drawer closed");

    await click(button(document.querySelector('tr[data-row-key="r1"]')!, "ویرایش"));
    await waitFor(() => !!drawer() && field(drawer(), "نام قاعده")?.querySelector("input")?.value === "ثبت و تأیید", "the rule");
    expect(field(drawer(), "سوی دوم")!.textContent).toContain("تأییدکنندگان");
    await click(radio(drawer(), "فقط هشدار"));
    expect(drawer().querySelector(".ant-alert-warning")).toBeNull();
    await click(button(drawer(), "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the rule saved");
    expect(calls.find((c) => c.method === "PUT")!.body).toEqual({
      name: "ثبت و تأیید", enforcement: "warn", description: null, leftType: "role", leftId: "ro1", rightType: "group", rightId: "g1",
    });
    await waitFor(() => !document.querySelector(".ant-drawer-open"), "the drawer closed");

    // other sides are another rule: the exceptions accepted under it end, and the form says so before saving
    await click(button(document.querySelector('tr[data-row-key="r1"]')!, "ویرایش"));
    await waitFor(() => !!drawer() && !!field(drawer(), "سوی دوم"), "the rule again");
    await pick(field(drawer(), "سوی دوم")!.querySelector(".ant-select")!, "بازبینان پرداخت");
    await waitFor(() => !!drawer().querySelector(".ant-alert-warning"), "the warning");
    expect(drawer().querySelector(".ant-alert-warning")!.textContent).toContain("۲ استثنای جاری این قاعده لغو می‌شود");
    await click(button(drawer(), "ذخیره"));
    await waitFor(() => calls.filter((c) => c.method === "PUT").length === 2, "the sides saved");
    expect(calls.filter((c) => c.method === "PUT")[1].body).toMatchObject({ leftType: "role", leftId: "ro1", rightType: "group", rightId: "g2" });
    await page.unmount();
  });

  it("accepts a violation as an exception until a date and revokes one", async () => {
    const violations = [{
      rule,
      users: [
        { id: "u1", username: "ali", displayName: "علی پرداخت", status: "active", foundAt: "2026-12-01T10:00:00Z", exception: null },
        {
          id: "u2", username: "sara", displayName: "سارا خزانه", status: "disabled", foundAt: null,
          exception: { id: "e1", reason: "شعبهٔ کوچک", expiresAt: "2027-01-05", createdByName: "مدیر امنیت" },
        },
      ],
    }];
    const calls = fakeApi({
      "GET /admin/sod/rules": () => [rule],
      "GET /admin/sod/violations": () => violations,
      "POST /admin/sod/exceptions": () => ({ id: "e2" }),
      "DELETE /admin/sod/exceptions/e1": () => ({ ok: true }),
    });
    auth.codes.add("manage_security");
    const page = await renderRoutes([{ path: "/", element: <Sod /> }], "/");
    await waitFor(() => !!document.querySelector('tr[data-row-key="r1:u2"]'), "the violations");
    const accepted = document.querySelector('tr[data-row-key="r1:u2"]')!;
    expect(accepted.textContent).toContain("استثنا تا");
    expect(accepted.textContent).toContain("شعبهٔ کوچک · پذیرنده: مدیر امنیت");
    expect(accepted.textContent).toContain("غیرفعال");

    await click(button(document.querySelector('tr[data-row-key="r1:u1"]')!, "پذیرش به‌عنوان استثنا"));
    await waitFor(() => !!modal()?.querySelector("textarea"), "the exception form");
    expect(modal()!.textContent).toContain("«علی پرداخت» هر دو سوی قاعدهٔ «ثبت و تأیید» را دارد.");
    typeInto(modal()!.querySelector("textarea")!, "شعبهٔ کوچک با یک کارمند");
    const until = new Date();
    until.setDate(until.getDate() + 30);
    const jalali = new DateObject({ date: until, calendar: persian, locale: persian_fa }).format("YYYY/MM/DD") as string;
    const input = field(modal()!, "تا تاریخ")!.querySelector("input")!;
    const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
    await act(async () => { input.focus(); });
    for (let i = 1; i <= jalali.length; i++)
      await act(async () => { set.call(input, jalali.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
    await click(button(modal()!, "پذیرش استثنا"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the exception");
    const iso = `${until.getFullYear()}-${String(until.getMonth() + 1).padStart(2, "0")}-${String(until.getDate()).padStart(2, "0")}`;
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({ ruleId: "r1", userId: "u1", reason: "شعبهٔ کوچک با یک کارمند", expiresAt: iso });

    await click(button(document.querySelector('tr[data-row-key="r1:u2"]')!, "لغو استثنا"));
    await waitFor(() => !!document.querySelector(".ant-popconfirm-buttons .ant-btn-primary"), "the confirmation");
    await click(document.querySelector<HTMLElement>(".ant-popconfirm-buttons .ant-btn-primary")!);
    await waitFor(() => calls.some((c) => c.method === "DELETE"), "the revocation");
    expect(calls.find((c) => c.method === "DELETE")!.path).toBe("/admin/sod/exceptions/e1");
    await page.unmount();
  });

  it("offers exceptions up to the last day the server accepts: a year of Tehran days, leap day included", async () => {
    // Tehran is already on the next day at 21:00 UTC; a year from 1 March 2027 holds 29 February 2028
    expect(exceptionDays(Date.UTC(2026, 11, 5, 21, 0))).toEqual({ first: "2026-12-06", last: "2027-12-07" });
    expect(exceptionDays(Date.UTC(2027, 2, 1, 10, 0))).toEqual({ first: "2027-03-01", last: "2028-03-01" });

    const violations = [{ rule, users: [{ id: "u1", username: "ali", displayName: "علی پرداخت", status: "active", foundAt: null, exception: null }] }];
    const calls = fakeApi({
      "GET /admin/sod/rules": () => [rule],
      "GET /admin/sod/violations": () => violations,
      "POST /admin/sod/exceptions": () => ({ id: "e3" }),
    });
    auth.codes.add("manage_security");
    const page = await renderRoutes([{ path: "/", element: <Sod /> }], "/");
    await waitFor(() => !!document.querySelector('tr[data-row-key="r1:u1"]'), "the violations");
    await click(button(document.querySelector('tr[data-row-key="r1:u1"]')!, "پذیرش به‌عنوان استثنا"));
    await waitFor(() => !!modal()?.querySelector("textarea"), "the exception form");
    typeInto(modal()!.querySelector("textarea")!, "تا پایان سال");
    const { last } = exceptionDays();
    const jalali = new DateObject({ date: new Date(last + "T00:00:00"), calendar: persian, locale: persian_fa }).format("YYYY/MM/DD") as string;
    const input = field(modal()!, "تا تاریخ")!.querySelector("input")!;
    const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
    await act(async () => { input.focus(); });
    for (let i = 1; i <= jalali.length; i++)
      await act(async () => { set.call(input, jalali.slice(0, i)); input.dispatchEvent(new Event("input", { bubbles: true })); });
    await click(button(modal()!, "پذیرش استثنا"));
    await waitFor(() => calls.some((c) => c.method === "POST"), "the exception");
    expect(calls.find((c) => c.method === "POST")!.body).toEqual({ ruleId: "r1", userId: "u1", reason: "تا پایان سال", expiresAt: last });
    await page.unmount();
  });

  it("shows rules and violations to those who audit, without changing anything", async () => {
    fakeApi({
      "GET /admin/sod/rules": () => [rule],
      "GET /admin/sod/violations": () => [{ rule, users: [{ id: "u1", username: "ali", displayName: "علی پرداخت", status: "active", foundAt: null, exception: null }] }],
    });
    auth.codes.add("audit_log");
    const page = await renderRoutes([{ path: "/", element: <Sod /> }], "/");
    await waitFor(() => !!document.querySelector('tr[data-row-key="r1:u1"]'), "the violations");
    expect(document.querySelector('tr[data-row-key="r1"]')!.textContent).toContain("۲");
    const texts = [...document.querySelectorAll("button")].map((b) => b.textContent?.trim());
    for (const action of ["قاعدهٔ تازه", "ویرایش", "حذف", "پذیرش به‌عنوان استثنا"]) expect(texts).not.toContain(action);
    expect([...document.querySelectorAll<HTMLAnchorElement>("a")].some((a) => a.getAttribute("href") === "/api/admin/sod/violations/export")).toBe(true);
    await page.unmount();
  });
});
