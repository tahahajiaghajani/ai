// The header search box (docs/spec/WORK.md §E): grouped results from GET /api/search, the shortcut, opening a result.
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { useLocation } from "react-router";
import { fakeApi, renderRoutes, typeInto, waitFor, click } from "@/modules/process/testing";
import { GlobalSearch, type SearchAnswer } from "./GlobalSearch";

let page: Awaited<ReturnType<typeof renderRoutes>> | null = null;

afterEach(async () => {
  await page?.unmount();
  page = null;
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

function Where() {
  const loc = useLocation();
  return <div data-testid="where">{loc.pathname}</div>;
}

const shell = [{ path: "*", element: <><GlobalSearch /><Where /></> }];

const answer: SearchAnswer = {
  q: "SX-1405-0001",
  groups: [
    {
      kind: "records", label: "رکوردها", more: true, timedOut: false,
      items: [
        { id: "r1", link: "/forms/f1/records/r1", exact: true, number: "SX-1405-0001", title: "پارسا صنعت ••••0899", formTitle: "درخواست وام", workspaceName: "اعتبارات" },
        { id: "r2", link: "/forms/f2/records/r2", exact: true, number: "SX-1405-0001", title: "پارسا بیمه", formTitle: "خسارت", workspaceName: "اعتبارات" },
      ],
    },
    { kind: "cases", label: "پرونده‌ها", more: false, timedOut: true, items: [] },
    { kind: "documents", label: "اسناد", more: false, timedOut: false, items: [] },
    { kind: "forms", label: "فرم‌ها و فهرست‌ها", more: false, timedOut: false, items: [{ id: "f1", link: "/forms/f1/records", key: "loans", title: "درخواست وام", workspaceName: "اعتبارات" }] },
    { kind: "workspaces", label: "فضاهای کاری", more: false, timedOut: false, items: [] },
  ],
};

const input = () => document.querySelector<HTMLInputElement>("input[aria-label='جستجو در همه‌جا'], .ant-select input")!;
const where = () => document.querySelector("[data-testid=where]")!.textContent;
const optionTexts = () => [...document.querySelectorAll(".ant-select-item-option")].map((o) => o.textContent ?? "");
const groupTexts = () => [...document.querySelectorAll(".ant-select-item-group")].map((o) => o.textContent ?? "");

async function key(target: EventTarget, init: KeyboardEventInit & { keyCode?: number }) {
  const e = new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init });
  if (init.keyCode) {
    Object.defineProperty(e, "keyCode", { get: () => init.keyCode });
    Object.defineProperty(e, "which", { get: () => init.keyCode });
  }
  await act(async () => { target.dispatchEvent(e); });
  return e;
}

describe("GlobalSearch", () => {
  it("shows the results grouped by kind and opens the first, an exact number, with Enter", async () => {
    const calls = fakeApi({ "GET /search": () => answer });
    page = await renderRoutes(shell, "/");
    await act(async () => { input().focus(); });
    await act(async () => typeInto(input(), "SX-1405-0001"));
    await waitFor(() => optionTexts().length > 0, "the results");
    expect(calls.filter((c) => c.path === "/search").map((c) => c.query.get("q"))).toEqual(["SX-1405-0001"]);
    // the groups with something to show, in the server's order; a group cut short says so
    expect(groupTexts()).toEqual(["رکوردهابیشتر هم هست؛ دقیق‌تر بنویسید", "پرونده‌ها", "فرم‌ها و فهرست‌ها"]);
    const texts = optionTexts();
    expect(texts[0]).toContain("پارسا صنعت ••••0899");
    expect(texts[0]).toContain("درخواست وام · اعتبارات");
    expect(texts.some((t) => t.includes("به‌موقع پاسخ نداد"))).toBe(true);
    // the number stays left to right
    expect(document.querySelector(".ant-select-item-option .ltr")?.textContent).toBe("SX-1405-0001");
    await key(input(), { key: "Enter", code: "Enter", keyCode: 13 });
    await waitFor(() => where() === "/forms/f1/records/r1", "the record page");
    expect(input().value).toBe("");
  });

  // one record per number: the answer to each text names its own record
  const numbered: Record<string, { id: string; title: string }> = {
    "1405-00001": { id: "r1", title: "پرونده یک" },
    "1405-00002": { id: "r2", title: "پرونده دو" },
  };
  const byNumber = (q: string): SearchAnswer => ({
    q,
    groups: [{
      kind: "records", label: "رکوردها", more: false, timedOut: false,
      items: numbered[q] ? [{ id: numbered[q].id, link: `/forms/f1/records/${numbered[q].id}`, exact: true, number: q, title: numbered[q].title }] : [],
    }],
  });

  it("opens with Enter a result of the text in the box only, also when Enter comes before its results", async () => {
    const calls = fakeApi({ "GET /search": (_b, query) => byNumber(query.get("q")!) });
    page = await renderRoutes(shell, "/");
    await act(async () => { input().focus(); });
    await act(async () => typeInto(input(), "1405-00001"));
    await waitFor(() => optionTexts().some((t) => t.includes("پرونده یک")), "the first number's result");
    // the next number and Enter at once (a scanner, a quick typist): the results of the number before are not offered
    await act(async () => typeInto(input(), "1405-00002"));
    expect(optionTexts()).toEqual([]);
    await key(input(), { key: "Enter", code: "Enter", keyCode: 13 });
    // the text is searched at once and its first result opens when it comes
    await waitFor(() => where() === "/forms/f1/records/r2", "the next number's record");
    expect(calls.filter((c) => c.path === "/search").map((c) => c.query.get("q"))).toEqual(["1405-00001", "1405-00002"]);
    expect(input().value).toBe("");
  });

  it("opens nothing for an Enter whose text changed before its results came", async () => {
    let release = () => {};
    const held = new Promise<void>((r) => { release = r; });
    const calls = fakeApi({
      "GET /search": async (_b, query) => {
        if (query.get("q") === "1405-00001") await held;
        return byNumber(query.get("q")!);
      },
    });
    page = await renderRoutes(shell, "/");
    await act(async () => { input().focus(); });
    await act(async () => typeInto(input(), "1405-00001"));
    await key(input(), { key: "Enter", code: "Enter", keyCode: 13 });
    await waitFor(() => calls.some((c) => c.query.get("q") === "1405-00001"), "the search of the text");
    // the person goes on typing: the Enter was for the text before
    await act(async () => typeInto(input(), "1405-0000"));
    await act(async () => { release(); await new Promise((r) => setTimeout(r, 400)); });
    expect(where()).toBe("/");
    expect(input().value).toBe("1405-0000");
  });

  it("opens a result chosen with the mouse", async () => {
    fakeApi({ "GET /search": () => answer });
    page = await renderRoutes(shell, "/");
    await act(async () => { input().focus(); });
    await act(async () => typeInto(input(), "وام"));
    await waitFor(() => optionTexts().some((t) => t.includes("درخواست وام") && !t.includes("پارسا")), "the forms group");
    const form = [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.textContent?.startsWith("درخواست وام"))!;
    await click(form);
    await waitFor(() => where() === "/forms/f1/records", "the form's records");
  });

  it("puts the cursor in the box with Ctrl+K or «/», and searches nothing shorter than two letters", async () => {
    const calls = fakeApi({ "GET /search": () => answer });
    page = await renderRoutes(shell, "/");
    expect(document.activeElement).not.toBe(input());
    const ctrlK = await key(document.body, { key: "ن", code: "KeyK", ctrlKey: true });
    expect(ctrlK.defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(input());
    await act(async () => { input().blur(); });
    await key(document.body, { key: "/", code: "Slash" });
    expect(document.activeElement).toBe(input());
    // «/» typed inside a text box is a letter, not the shortcut
    const other = document.createElement("input");
    document.body.appendChild(other);
    await act(async () => { other.focus(); });
    const slash = await key(other, { key: "/", code: "Slash" });
    expect(slash.defaultPrevented).toBe(false);
    expect(document.activeElement).toBe(other);
    // one letter: no request
    await act(async () => { input().focus(); });
    await act(async () => typeInto(input(), "پ"));
    await act(async () => { await new Promise((r) => setTimeout(r, 400)); });
    expect(calls.filter((c) => c.path === "/search")).toEqual([]);
  });

  it("finds a case and its record by the one number they share", async () => {
    // the record a case made carries the case's number (RecordStore.NumberFor): both answer to it, and both show it
    const shared: SearchAnswer = {
      q: "RK-1405-0005",
      groups: [
        { kind: "records", label: "رکوردها", more: false, timedOut: false,
          items: [{ id: "r5", link: "/forms/f9/records/r5", exact: true, number: "RK-1405-0005", title: "تأخیر تأمین‌کننده", formTitle: "ثبت ریسک", workspaceName: "دفتر مدیریت پروژه" }] },
        { kind: "cases", label: "پرونده‌ها", more: false, timedOut: false,
          items: [{ id: "i5", link: "/instances/i5", exact: true, number: "RK-1405-0005", title: "تأخیر تأمین‌کننده", processName: "ثبت ریسک" }] },
      ],
    };
    fakeApi({ "GET /search": () => shared });
    page = await renderRoutes(shell, "/");
    await act(async () => { input().focus(); });
    await act(async () => typeInto(input(), "RK-1405-0005"));
    await waitFor(() => optionTexts().length === 2, "the record and the case");
    expect(groupTexts()).toEqual(["رکوردها", "پرونده‌ها"]);
    expect([...document.querySelectorAll(".ant-select-item-option .ltr")].map((n) => n.textContent)).toEqual(["RK-1405-0005", "RK-1405-0005"]);
    await key(input(), { key: "Enter", code: "Enter", keyCode: 13 });
    await waitFor(() => where() === "/forms/f9/records/r5", "the record page");
  });

  it("says when nothing is found", async () => {
    fakeApi({ "GET /search": () => ({ q: "هیچ", groups: answer.groups.map((g) => ({ ...g, items: [], more: false, timedOut: false })) }) });
    page = await renderRoutes(shell, "/");
    await act(async () => { input().focus(); });
    await act(async () => typeInto(input(), "هیچ"));
    await waitFor(() => document.body.textContent?.includes("چیزی پیدا نشد.") === true, "the empty answer");
    expect(optionTexts()).toEqual([]);
  });
});
