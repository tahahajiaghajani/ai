// The board and the calendar as people use them: columns, counts and WIP limits, which cards move, moves from the
// keyboard sent with the version the person saw, refused moves put back with the form's message, records on their
// Jalali days. Run: npx vitest run src/modules/forms/views
import { act } from "react";
import { createRoot } from "react-dom/client";
import { App as AntApp, ConfigProvider } from "antd";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { FieldComponent } from "@/components/forms/schema";
import { BoardView } from "./BoardView";
import { CalendarView } from "./CalendarView";
import { TimelineView } from "./TimelineView";
import type { GroupData, LayoutRecord } from "./types";

afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
  document.body.innerHTML = "";
});

// ------------------------------------------------------------------------------------------ a page with a fake /api

interface Call { method: string; path: string; body?: any }
type Answer = { status?: number; data: unknown };

function fakeApi(routes: Record<string, (body: any) => Answer | Promise<Answer>>): Call[] {
  const calls: Call[] = [];
  vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
    const url = new URL(input, "http://raval.test");
    const path = url.pathname.replace(/^\/api/, "");
    const method = init?.method ?? "GET";
    const body = typeof init?.body === "string" ? JSON.parse(init.body) : undefined;
    calls.push({ method, path, body });
    const handler = routes[`${method} ${path}`];
    const r = handler ? await handler(body) : { status: 404, data: { status: 404, code: "not_found", title: "پیدا نشد." } };
    const status = r.status ?? 200;
    return { ok: status < 400, status, text: async () => JSON.stringify(r.data) };
  }));
  return calls;
}

async function render(node: React.ReactNode) {
  (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
  if (!window.matchMedia)
    (window as any).matchMedia = () => ({ matches: false, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false });
  if (!(globalThis as any).ResizeObserver) (globalThis as any).ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  await act(async () => {
    root.render(
      <ConfigProvider direction="rtl">
        <AntApp>
          <QueryClientProvider client={client}>{node}</QueryClientProvider>
        </AntApp>
      </ConfigProvider>,
    );
  });
  return { div, unmount: () => act(async () => root.unmount()) };
}

async function waitFor(check: () => boolean, what: string, ms = 8000) {
  const until = Date.now() + ms;
  while (!check()) {
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await act(async () => { await new Promise((r) => setTimeout(r, 10)); });
  }
}

async function key(el: Element, k: string) {
  await act(async () => { el.dispatchEvent(new KeyboardEvent("keydown", { key: k, altKey: true, bubbles: true })); });
}

/** Lets fetches answer and React settle. */
async function settle(ms = 50) {
  await act(async () => { await new Promise((r) => setTimeout(r, ms)); });
}

/** An HTML5 drag of a card onto a cell (jsdom has no DragEvent: plain events carrying a dataTransfer). */
async function dragTo(card: Element, target: Element) {
  const data: Record<string, string> = {};
  const transfer = { setData: (t: string, v: string) => { data[t] = v; }, getData: (t: string) => data[t] ?? "", effectAllowed: "all", dropEffect: "none" };
  const fire = async (el: Element, type: string) => {
    const e = new Event(type, { bubbles: true, cancelable: true });
    Object.defineProperty(e, "dataTransfer", { value: transfer });
    await act(async () => { el.dispatchEvent(e); });
  };
  await fire(card, "dragstart");
  await fire(target, "dragenter");
  await fire(target, "dragover");
  await fire(target, "drop");
  await fire(card, "dragend");
}

/** The focused element, named for a failing expectation. */
const focused = (cls: string, text: string) => {
  const a = document.activeElement as HTMLElement | null;
  return a?.classList.contains(cls) && a.textContent!.includes(text) ? `the ${text}` : `<${a?.tagName.toLowerCase()}>`;
};

const record = (id: string, data: Record<string, unknown>, extra: Partial<LayoutRecord> = {}): LayoutRecord => ({
  id, formId: "f1", formVersion: 1, number: `LN-${id}`, title: `وام ${id}`, status: "submitted", version: 2, data,
  createdAt: "2025-11-01T08:00:00Z", updatedAt: "2025-11-01T08:00:00Z", uniquePermissions: false, editable: true, ...extra,
});

const fields: FieldComponent[] = [
  { type: "select", key: "status", label: "وضعیت وام", options: [{ value: "new", label: "ثبت‌شده" }, { value: "review", label: "در حال بررسی" }, { value: "rejected", label: "ردشده" }] },
  { type: "currency", key: "amount", label: "مبلغ" },
  { type: "date", key: "start", label: "آغاز" },
  { type: "date", key: "due", label: "سررسید" },
];

// ------------------------------------------------------------------------------------------ board

describe("the board", () => {
  const groups = (): GroupData[] => [
    { value: "new", label: "ثبت‌شده", lane: null, laneLabel: null, count: 3, records: [record("a", { status: "new", amount: 5000 }), record("b", { status: "new" }, { editable: false })] },
    { value: "review", label: "در حال بررسی", lane: null, laneLabel: null, count: 1, records: [record("c", { status: "review" })] },
  ];
  const options = { field: "status", columns: [{ value: "new", wip: 2 }, { value: "review" }, { value: "rejected" }], cardFields: ["amount"] };

  it("shows the columns with their counts, turns a column over its WIP limit red and lets only editable cards move", async () => {
    const calls = fakeApi({ "POST /forms/f1/records/query": () => ({ data: { groups: groups(), total: 4, field: "status", limit: 20, offset: 0 } }) });
    const page = await render(<BoardView formId="f1" query={{ rql: "amount > 1000" }} options={options} fields={fields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 3, "the cards");
    // the page's query goes along (RQL included) with the board's grouping
    expect(calls[0].body).toMatchObject({ rql: "amount > 1000", group: { field: "status", lane: null, limit: 20 } });
    const heads = [...page.div.querySelectorAll(".rv-col-head")];
    expect(heads.map((h) => h.querySelector(".rv-col-title")!.textContent)).toEqual(["ثبت‌شده", "در حال بررسی", "ردشده"]);
    expect(heads.map((h) => h.querySelector(".ant-tag")!.textContent)).toEqual(["۳ / ۲", "۱", "۰"]);
    expect(heads[0].classList.contains("rv-wip-over")).toBe(true);
    expect(heads[1].classList.contains("rv-wip-over")).toBe(false);
    // every head as tall as one with the small «…» button, which a column with nowhere to move its cards has not
    const tools = heads.map((h) => h.querySelector<HTMLElement>(".rv-col-tools")!.style.minHeight);
    expect(tools[0]).toMatch(/^\d+px$/);
    expect(new Set(tools).size).toBe(1);
    // a column holds more cards than it shows: the rest load on demand
    expect(page.div.textContent).toContain("۱ کارت دیگر");
    // card fields, and who may be dragged
    const cards = [...page.div.querySelectorAll<HTMLElement>(".rv-card")];
    expect(cards[0].textContent).toContain("۵٬۰۰۰ ریال");
    expect(cards.map((c) => c.getAttribute("draggable"))).toEqual(["true", "false", "true"]);
    await page.unmount();
  });

  it("moves a card from the keyboard with the version the person saw, and puts a refused card back with the form's message", async () => {
    const calls = fakeApi({
      "POST /forms/f1/records/query": () => ({ data: { groups: groups(), total: 4, field: "status", limit: 20, offset: 0 } }),
      "PATCH /forms/f1/records/a": (body) => ({ data: { id: "a", readable: true, version: 3, record: record("a", { status: body.set.status, amount: 5000 }, { version: 3 }) } }),
      "PATCH /forms/f1/records/c": () => ({ status: 422, data: { status: 422, code: "validation", title: "اطلاعات واردشده درست نیست.", errors: { rejectReason: ["«دلیل رد» لازم است."] } } }),
    });
    const page = await render(<BoardView formId="f1" query={{}} options={options} fields={fields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 3, "the cards");
    const column = (i: number) => page.div.querySelectorAll(".rv-cell")[i];

    // Alt+← : the next column in a right-to-left page
    await key(page.div.querySelector(".rv-card")!, "ArrowLeft");
    await waitFor(() => calls.some((c) => c.method === "PATCH"), "the move");
    expect(calls.find((c) => c.method === "PATCH")).toMatchObject({ path: "/forms/f1/records/a", body: { set: { status: "review" }, expectedVersion: 2 } });
    await waitFor(() => column(1).textContent!.includes("وام a"), "the card in its new column");
    expect(page.div.querySelectorAll(".rv-col-head .ant-tag")[1].textContent).toBe("۲");

    // a move the server refuses: the card goes back, the person reads why
    const c = [...page.div.querySelectorAll<HTMLElement>(".rv-card")].find((x) => x.textContent!.includes("وام c"))!;
    await key(c, "ArrowLeft");
    await waitFor(() => document.body.textContent!.includes("«دلیل رد» لازم است."), "the form's message");
    await waitFor(() => column(1).textContent!.includes("وام c"), "the card back in place");
    expect(column(2).textContent).not.toContain("وام c");
    await page.unmount();
  });

  it("loads a column's next cards from where the server's order left off, also after a card moved into it", async () => {
    // «در حال بررسی» holds r01…r25 in the server's order; the card m, the oldest record, sorts last there once it has moved
    const review = Array.from({ length: 25 }, (_, i) => record(`r${String(i + 1).padStart(2, "0")}`, { status: "review" }));
    let moved = false;
    const m = () => record("m", { status: moved ? "review" : "new" }, { version: moved ? 3 : 2 });
    fakeApi({
      "POST /forms/f1/records/query": (body) => {
        const all: GroupData[] = [
          ...(moved ? [] : [{ value: "new", label: "ثبت‌شده", lane: null, laneLabel: null, count: 1, records: [m()] }]),
          { value: "review", label: "در حال بررسی", lane: null, laneLabel: null, count: moved ? 26 : 25, records: moved ? [...review, m()] : review },
        ];
        const g = body.group;
        const offset = g.offset ?? 0;
        const asked = g.values ? all.filter((x) => g.values.includes(x.value)) : all;
        return { data: { groups: asked.map((x) => ({ ...x, records: x.records.slice(offset, offset + g.limit) })), total: 26, field: "status", limit: g.limit, offset } };
      },
      "PATCH /forms/f1/records/m": (body) => {
        moved = true;
        return { data: { id: "m", readable: true, version: 3, record: record("m", { status: body.set.status }, { version: 3 }) } };
      },
    });
    const page = await render(<BoardView formId="f1" query={{}} options={{ field: "status", columns: [{ value: "new" }, { value: "review" }] }} fields={fields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 21, "the cards");
    const cell = () => page.div.querySelectorAll(".rv-cell")[1];
    const shown = () => [...cell().querySelectorAll(".rv-card-title")].map((t) => t.textContent!.replace("وام ", ""));
    const more = () => [...cell().querySelectorAll("button")].find((b) => b.textContent!.includes("کارت دیگر"));

    await key(page.div.querySelector(".rv-card")!, "ArrowLeft"); // m → «در حال بررسی», on top
    await waitFor(() => shown().includes("m"), "the moved card");
    await settle();
    for (let i = 0; i < 3 && more(); i++) {
      await act(async () => { more()!.click(); });
      await settle();
    }
    const missing = review.map((r) => r.id).filter((id) => !shown().includes(id));
    expect({ missing, remaining: more()?.textContent ?? "(no button)" }).toEqual({ missing: [], remaining: "(no button)" });
    expect(shown()).toHaveLength(26);
    await page.unmount();
  });

  it("sends a second move made before the first one's answer with the version that answer gave", async () => {
    // the server answers after 150 ms and keeps the record's version as RecordPatch does (409 for a stale one)
    let version = 2;
    const calls = fakeApi({
      "POST /forms/f1/records/query": () => ({ data: { groups: groups(), total: 4, field: "status", limit: 20, offset: 0 } }),
      "PATCH /forms/f1/records/a": async (body) => {
        await new Promise((r) => setTimeout(r, 150));
        if (body.expectedVersion !== version)
          return { status: 409, data: { status: 409, code: "version_conflict", title: "این رکورد را شخص دیگری در این فاصله تغییر داده است.", extra: { version } } };
        version += 1;
        return { data: { id: "a", readable: true, version, record: record("a", { status: body.set.status, amount: 5000 }, { version }) } };
      },
    });
    const page = await render(<BoardView formId="f1" query={{}} options={options} fields={fields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 3, "the cards");
    const cells = () => [...page.div.querySelectorAll(".rv-cell")];
    const cardIn = (i: number) => [...cells()[i].querySelectorAll(".rv-card")].find((x) => x.textContent!.includes("وام a"));
    const patches = () => calls.filter((c) => c.method === "PATCH").map((c) => c.body);

    await dragTo(cardIn(0)!, cells()[1]);
    await waitFor(() => !!cardIn(1), "the card in «در حال بررسی»");
    expect(patches()).toHaveLength(1);
    await dragTo(cardIn(1)!, cells()[2]); // on to «ردشده» before the first answer
    await waitFor(() => !!cardIn(2), "the card in «ردشده»");
    await waitFor(() => patches().length === 2, "the second move");
    await settle(250);
    const message = document.body.textContent!.includes("شخص دیگری") ? "a conflict" : "";
    expect({ first: patches()[0], second: patches()[1], message }).toEqual({
      first: { set: { status: "review" }, expectedVersion: 2 },
      second: { set: { status: "rejected" }, expectedVersion: 3 },
      message: "",
    });
    expect(version).toBe(4);
    expect(cardIn(2)).toBeDefined();
    await page.unmount();
  });

  it("keeps the focus on a card moved from the keyboard, so the next Alt+arrow moves it on", async () => {
    const calls = fakeApi({
      "POST /forms/f1/records/query": () => ({ data: { groups: groups(), total: 4, field: "status", limit: 20, offset: 0 } }),
      "PATCH /forms/f1/records/a": (body) => ({
        data: { id: "a", readable: true, version: body.expectedVersion + 1, record: record("a", { status: body.set.status, amount: 5000 }, { version: body.expectedVersion + 1 }) },
      }),
    });
    const page = await render(<BoardView formId="f1" query={{}} options={options} fields={fields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 3, "the cards");
    const card = page.div.querySelector<HTMLElement>(".rv-card")!;
    card.focus();
    expect(document.activeElement).toBe(card);

    await key(card, "ArrowLeft");
    await waitFor(() => page.div.querySelectorAll(".rv-cell")[1].textContent!.includes("وام a"), "the card in its new column");
    expect(focused("rv-card", "وام a")).toBe("the وام a");
    await settle(); // the server's answer re-renders the card: still focused
    expect(focused("rv-card", "وام a")).toBe("the وام a");

    await key(document.activeElement!, "ArrowLeft");
    await waitFor(() => page.div.querySelectorAll(".rv-cell")[2].textContent!.includes("وام a"), "the card a column further");
    await settle();
    expect(calls.filter((c) => c.method === "PATCH").map((c) => c.body)).toEqual([
      { set: { status: "review" }, expectedVersion: 2 },
      { set: { status: "rejected" }, expectedVersion: 3 },
    ]);
    expect(focused("rv-card", "وام a")).toBe("the وام a");
    await page.unmount();
  });
});

// ------------------------------------------------------------------------------------------ several cards

describe("several cards of the board", () => {
  const groups = (): GroupData[] => [
    { value: "new", label: "ثبت‌شده", lane: null, laneLabel: null, count: 3, records: [record("a", { status: "new" }), record("b", { status: "new" }, { editable: false })] },
    { value: "review", label: "در حال بررسی", lane: null, laneLabel: null, count: 1, records: [record("c", { status: "review" }, { version: 5 })] },
  ];
  const options = { field: "status", columns: [{ value: "new" }, { value: "review" }, { value: "rejected" }] };
  const form = (permissions: string[]) => ({
    id: "f1", key: "loan", title: "وام", kind: "list" as const, status: "published" as const, currentVersion: 1, workspaceId: "w1", securableId: "s1",
    createdAt: "", updatedAt: "", permissions,
  });
  const op = { id: "b1", formId: "f1", action: "set", status: "queued", total: 1, processed: 0, succeeded: 0, unchanged: 0, failed: 0, skipped: 0,
    cancelRequested: false, selection: "ids", changes: [], createdAt: "" };
  const routes = () => ({
    "POST /forms/f1/records/query": () => ({ data: { groups: groups(), total: 4, field: "status", limit: 20, offset: 0 } }),
    "POST /forms/f1/records/bulk": () => ({ data: op }),
  });
  const card = (div: HTMLElement, name: string) => [...div.querySelectorAll<HTMLElement>(".rv-card")].find((x) => x.textContent!.includes(name))!;
  const check = async (div: HTMLElement, name: string) => {
    await act(async () => { card(div, name).querySelector<HTMLInputElement>(".rv-card-check input")!.click(); });
  };
  const menuItem = (text: string) => [...document.querySelectorAll<HTMLElement>(".ant-dropdown-menu-item")].find((i) => i.textContent!.includes(text));
  const bulkMenu = async (div: HTMLElement) => {
    const b = [...div.querySelectorAll("button")].find((x) => x.textContent!.includes("عملیات گروهی"))!;
    await act(async () => { b.click(); });
  };
  const starts = (calls: Call[]) => calls.filter((c) => c.method === "POST" && c.path === "/forms/f1/records/bulk").map((c) => c.body);

  it("moves the chosen cards to a column as one bulk change, with the versions seen, leaving those already there", async () => {
    const calls = fakeApi(routes());
    const started: string[] = [];
    const page = await render(<BoardView formId="f1" query={{ rql: "amount > 10" }} options={options} fields={fields} onOpen={() => {}}
      bulk={{ form: form(["view", "edit"]), onStarted: (o) => started.push(o.id) }} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 3, "the cards");
    await check(page.div, "وام a");
    // Ctrl+click chooses instead of opening the record
    await act(async () => { card(page.div, "وام c").dispatchEvent(new MouseEvent("click", { bubbles: true, ctrlKey: true })); });
    expect(page.div.textContent).toContain("۲ کارت انتخاب شده است.");
    expect(card(page.div, "وام c").classList.contains("rv-chosen")).toBe(true);

    await bulkMenu(page.div);
    await act(async () => { menuItem("در حال بررسی")!.click(); });
    await waitFor(() => starts(calls).length === 1, "the operation");
    expect(starts(calls)[0]).toEqual({ action: "set", records: [{ id: "a", version: 2 }], set: { status: "review" } });
    expect(started).toEqual(["b1"]);
    expect(page.div.querySelectorAll(".rv-chosen")).toHaveLength(0);
    // nothing moved one card at a time
    expect(calls.some((c) => c.method === "PATCH")).toBe(false);
    await page.unmount();
  });

  it("chooses with Space, forgets with Escape, and a chosen card dragged takes the others along", async () => {
    const calls = fakeApi(routes());
    const page = await render(<BoardView formId="f1" query={{}} options={options} fields={fields} onOpen={() => {}}
      bulk={{ form: form(["view", "edit"]), onStarted: () => {} }} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 3, "the cards");
    const space = async (name: string, k = " ") => {
      await act(async () => { card(page.div, name).dispatchEvent(new KeyboardEvent("keydown", { key: k, bubbles: true })); });
    };
    await space("وام a");
    await space("وام c");
    expect(page.div.textContent).toContain("۲ کارت انتخاب شده است.");
    await space("وام c", "Escape");
    expect(page.div.textContent).not.toContain("کارت انتخاب شده است.");

    await space("وام a");
    await space("وام c");
    await dragTo(card(page.div, "وام a"), page.div.querySelectorAll(".rv-cell")[2]);
    await waitFor(() => starts(calls).length === 1, "the operation");
    expect(starts(calls)[0]).toEqual({ action: "set", records: [{ id: "a", version: 2 }, { id: "c", version: 5 }], set: { status: "rejected" } });
    expect(calls.some((c) => c.method === "PATCH")).toBe(false);
    await page.unmount();
  });

  it("moves every card of a column, its next pages too, through the board's own query", async () => {
    const calls = fakeApi(routes());
    const page = await render(<BoardView formId="f1" query={{ viewId: "v1", q: "علی" }} options={options} fields={fields} onOpen={() => {}}
      bulk={{ form: form(["view", "edit"]), onStarted: () => {} }} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 3, "the cards");
    const head = page.div.querySelectorAll<HTMLElement>(".rv-col-head")[0];
    await act(async () => { head.querySelector<HTMLButtonElement>("button")!.click(); });
    // the other columns (a column does not move into itself)
    const targets = [...document.querySelectorAll(".ant-dropdown-menu-item")].map((i) => i.textContent);
    expect(targets).toEqual(["در حال بررسی", "ردشده"]);
    await act(async () => { menuItem("ردشده")!.click(); });
    await waitFor(() => !!document.querySelector(".ant-modal-confirm"), "the confirmation");
    expect(document.querySelector(".ant-modal-confirm")!.textContent).toContain("۳ رکورد");
    await act(async () => { document.querySelector<HTMLButtonElement>(".ant-modal-confirm-btns .ant-btn-primary")!.click(); });
    await waitFor(() => starts(calls).length === 1, "the operation");
    expect(starts(calls)[0]).toEqual({ action: "set", query: { viewId: "v1", q: "علی", group: { field: "status", values: ["new"] } }, set: { status: "rejected" } });
    await page.unmount();
  });

  it("offers no move to a person who may not edit the form's records, and nothing without the records page", async () => {
    fakeApi(routes());
    const page = await render(<BoardView formId="f1" query={{}} options={options} fields={fields} onOpen={() => {}}
      bulk={{ form: form(["view"]), onStarted: () => {} }} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 3, "the cards");
    expect(page.div.querySelector(".rv-col-head button")).toBeNull();
    await check(page.div, "وام c");
    await bulkMenu(page.div);
    expect(menuItem("دنبال کردن")).toBeDefined();
    expect(menuItem("ردشده")).toBeUndefined();
    expect(menuItem("تغییر فیلد")).toBeUndefined();
    await page.unmount();

    fakeApi(routes());
    const plain = await render(<BoardView formId="f1" query={{}} options={options} fields={fields} onOpen={() => {}} />);
    await waitFor(() => plain.div.querySelectorAll(".rv-card").length === 3, "the cards");
    expect(plain.div.querySelector(".rv-card-check")).toBeNull();
    await plain.unmount();
  });
});

// ------------------------------------------------------------------------------------------ a workflow's board

describe("a board of a workflow's statuses", () => {
  const wfFields: FieldComponent[] = [
    { type: "select", key: "state", label: "وضعیت درخواست", options: [
      { value: "registered", label: "ثبت‌شده" }, { value: "review", label: "در بررسی" }, { value: "approved", label: "تأییدشده" }, { value: "rejected", label: "ردشده" },
    ] },
    { type: "textarea", key: "note", label: "یادداشت" },
  ];
  const t = (id: string, label: string, to: string, require: string[] = []) => ({ id, label, to, require });
  const workflow = {
    field: "state", initial: "registered",
    statuses: [
      { value: "registered", label: "ثبت‌شده", category: "todo" as const, color: "blue" }, { value: "review", label: "در بررسی", category: "doing" as const, color: "orange" },
      { value: "approved", label: "تأییدشده", category: "done" as const, color: "green" }, { value: "rejected", label: "ردشده", category: "done" as const, color: "red" },
    ],
    // for this person: whole columns move to these (server: RecordWorkflow.Evaluator.Targets)
    moves: { registered: ["review"], review: ["approved", "rejected", "registered"], approved: ["registered"], rejected: ["registered"] },
  };
  // «وام n» may be sent for review; «وام r» (in review) may be rejected — with a note — or reopened, not approved
  const groups = (): GroupData[] => [
    { value: "registered", label: "ثبت‌شده", lane: null, laneLabel: null, count: 1,
      records: [record("n", { state: "registered" }, { transitions: [t("submit", "ارسال برای بررسی", "review")] })] },
    { value: "review", label: "در بررسی", lane: null, laneLabel: null, count: 1,
      records: [record("r", { state: "review" }, { transitions: [t("reject", "رد", "rejected", ["note"]), t("reopen", "بازگشایی", "registered")] })] },
  ];
  const query = () => ({ data: { groups: groups(), total: 2, field: "state", limit: 20, offset: 0, workflow } });
  /** The server's answer to a move: the record in its new status with the transitions it offers from there. */
  const answer = (id: string, transitions: ReturnType<typeof t>[]) => (body: any) =>
    ({ data: { id, readable: true, version: 3, record: record(id, { ...body.set }, { version: 3, transitions }) } });
  const options = { field: "state" };
  const cells = (div: HTMLElement) => [...div.querySelectorAll<HTMLElement>(".rv-cell")];
  const cardOf = (div: HTMLElement, name: string) => [...div.querySelectorAll<HTMLElement>(".rv-card")].find((x) => x.textContent!.includes(name));
  const patches = (calls: Call[]) => calls.filter((c) => c.method === "PATCH");
  const openMenu = async (el: Element) => { await act(async () => { el.querySelector<HTMLButtonElement>("button")!.click(); }); };
  /** The items of the open dropdown menu (a closed one stays in the page, hidden). */
  const menuItems = () => [...document.querySelectorAll<HTMLElement>(".ant-dropdown:not(.ant-dropdown-hidden) .ant-dropdown-menu-item")];
  const dragEvent = async (el: Element, type: string) => {
    const e = new Event(type, { bubbles: true, cancelable: true });
    Object.defineProperty(e, "dataTransfer", { value: { setData() {}, getData: () => "", effectAllowed: "all", dropEffect: "none" } });
    await act(async () => { el.dispatchEvent(e); });
  };

  it("takes a card only where a transition it offers leads: other cells refuse the drop, nothing is sent", async () => {
    const calls = fakeApi({ "POST /forms/f1/records/query": query, "PATCH /forms/f1/records/n": answer("n", [t("reopen", "بازگشایی", "registered")]) });
    const page = await render(<BoardView formId="f1" query={{}} options={options} fields={wfFields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 2, "the cards");
    // the columns are the statuses, each with its colour (no «بدون مقدار»: a status is never emptied)
    const heads = [...page.div.querySelectorAll<HTMLElement>(".rv-col-head")];
    expect(heads.map((h) => h.querySelector(".rv-col-title")!.textContent)).toEqual(["ثبت‌شده", "در بررسی", "تأییدشده", "ردشده"]);
    expect(heads.every((h) => h.classList.contains("rv-col-status"))).toBe(true);

    // while «وام n» is dragged only «در بررسی» takes it
    await dragEvent(cardOf(page.div, "وام n")!, "dragstart");
    expect(cells(page.div).map((c) => c.classList.contains("rv-nodrop"))).toEqual([true, false, true, true]);
    await dragEvent(cells(page.div)[2], "dragover");
    await dragEvent(cells(page.div)[2], "drop");
    await dragEvent(cardOf(page.div, "وام n")!, "dragend");
    await settle();
    expect(patches(calls)).toHaveLength(0);
    expect(cells(page.div)[0].textContent).toContain("وام n");

    await dragTo(cardOf(page.div, "وام n")!, cells(page.div)[1]);
    await waitFor(() => patches(calls).length === 1, "the move");
    expect(patches(calls)[0]).toMatchObject({ path: "/forms/f1/records/n", body: { set: { state: "review" }, expectedVersion: 2 } });
    await waitFor(() => cells(page.div)[1].textContent!.includes("وام n"), "the card in review");
    await page.unmount();
  });

  it("names the moves of a card's menu by their transitions, and asks for the fields one requires before it is sent", async () => {
    const calls = fakeApi({ "POST /forms/f1/records/query": query, "PATCH /forms/f1/records/r": answer("r", [t("reopen", "بازگشایی", "registered")]) });
    const page = await render(<BoardView formId="f1" query={{}} options={options} fields={wfFields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 2, "the cards");
    await openMenu(cardOf(page.div, "وام r")!.querySelector(".rv-card-menu")!);
    expect(menuItems().map((i) => i.textContent)).toEqual(["ثبت‌شده («بازگشایی»)", "ردشده («رد»)"]);
    await act(async () => { menuItems()[1].click(); });
    await waitFor(() => !!document.querySelector(".ant-modal textarea"), "the dialog");
    expect(document.querySelector(".ant-modal-title")!.textContent).toBe("«رد»");
    expect(patches(calls)).toHaveLength(0);
    const ok = () => [...document.querySelectorAll<HTMLElement>(".ant-modal-footer button")].find((b) => b.textContent!.includes("رد"))!;
    await act(async () => { ok().click(); });
    await waitFor(() => document.body.textContent!.includes("برای «رد»، «یادداشت» را پر کنید."), "the missing note");
    expect(patches(calls)).toHaveLength(0);

    const note = document.querySelector<HTMLTextAreaElement>(".ant-modal textarea")!;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(note, "مدارک ناقص است");
      note.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await act(async () => { ok().click(); });
    await waitFor(() => patches(calls).length === 1, "the move");
    expect(patches(calls)[0].body).toEqual({ set: { note: "مدارک ناقص است", state: "rejected" }, expectedVersion: 2 });
    await waitFor(() => cells(page.div)[3].textContent!.includes("وام r"), "the card in «ردشده»");
    await page.unmount();
  });

  it("moves from the keyboard past the statuses a card may not reach, and offers its next moves once the server has answered", async () => {
    let answered = false;
    const quick = (): GroupData[] => [{ value: "registered", label: "ثبت‌شده", lane: null, laneLabel: null, count: 1,
      records: [record("q", { state: "registered" }, { transitions: [t("fast", "تأیید سریع", "approved")] })] }];
    const calls = fakeApi({
      "POST /forms/f1/records/query": () => ({ data: { groups: quick(), total: 1, field: "state", limit: 20, offset: 0, workflow } }),
      "PATCH /forms/f1/records/q": async (body) => {
        await new Promise((r) => setTimeout(r, 150));
        answered = true;
        return answer("q", [t("reopen", "بازگشایی", "registered")])(body);
      },
    });
    const page = await render(<BoardView formId="f1" query={{}} options={options} fields={wfFields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 1, "the card");
    await key(cardOf(page.div, "وام q")!, "ArrowLeft");
    // «در بررسی» is passed over: no transition of the card leads there
    await waitFor(() => cells(page.div)[2].textContent!.includes("وام q"), "the card in «تأییدشده»");
    expect(patches(calls)[0].body).toEqual({ set: { state: "approved" }, expectedVersion: 2 });
    // until the answer the card offers no further move
    expect(answered).toBe(false);
    expect(cardOf(page.div, "وام q")!.querySelector(".rv-card-menu")).toBeNull();
    await key(cardOf(page.div, "وام q")!, "ArrowLeft");
    await waitFor(() => answered, "the answer");
    await waitFor(() => !!cardOf(page.div, "وام q")!.querySelector(".rv-card-menu"), "the card's next moves");
    expect(patches(calls)).toHaveLength(1);
    await openMenu(cardOf(page.div, "وام q")!.querySelector(".rv-card-menu")!);
    expect(menuItems().map((i) => i.textContent)).toEqual(["ثبت‌شده («بازگشایی»)"]);
    await page.unmount();
  });

  it("moves whole columns to the statuses the server lists, and chosen cards along their own transitions", async () => {
    const form = {
      id: "f1", key: "loan", title: "وام", kind: "list" as const, status: "published" as const, currentVersion: 1, workspaceId: "w1", securableId: "s1",
      createdAt: "", updatedAt: "", permissions: ["view", "edit"],
    };
    const op = { id: "b1", formId: "f1", action: "set", status: "queued", total: 1, processed: 0, succeeded: 0, unchanged: 0, failed: 0, skipped: 0,
      cancelRequested: false, selection: "ids", changes: [], createdAt: "" };
    const calls = fakeApi({ "POST /forms/f1/records/query": query, "POST /forms/f1/records/bulk": () => ({ data: op }) });
    const page = await render(<BoardView formId="f1" query={{}} options={options} fields={wfFields} onOpen={() => {}} bulk={{ form, onStarted: () => {} }} />);
    await waitFor(() => page.div.querySelectorAll(".rv-card").length === 2, "the cards");
    const starts = () => calls.filter((c) => c.method === "POST" && c.path === "/forms/f1/records/bulk").map((c) => c.body);

    // a column's menu: the statuses its records may go to
    const heads = [...page.div.querySelectorAll<HTMLElement>(".rv-col-head")];
    await openMenu(heads[1]);
    expect(menuItems().map((i) => i.textContent)).toEqual(["ثبت‌شده", "تأییدشده", "ردشده"]);
    await act(async () => { menuItems()[1].click(); });
    await waitFor(() => !!document.querySelector(".ant-modal-confirm"), "the confirmation");
    expect(document.querySelector(".ant-modal-confirm")!.textContent).toContain("گذارهای گردش کار");
    await act(async () => { document.querySelector<HTMLButtonElement>(".ant-modal-confirm-btns .ant-btn-primary")!.click(); });
    await waitFor(() => starts().length === 1, "the column's operation");
    expect(starts()[0]).toEqual({ action: "set", query: { group: { field: "state", values: ["review"] } }, set: { state: "approved" } });

    // both cards chosen: the statuses a transition of either leads to, each card only along its own
    for (const name of ["وام n", "وام r"])
      await act(async () => { cardOf(page.div, name)!.querySelector<HTMLInputElement>(".rv-card-check input")!.click(); });
    await act(async () => { [...page.div.querySelectorAll("button")].find((x) => x.textContent!.includes("عملیات گروهی"))!.click(); });
    const moveTo = () => menuItems().filter((i) => i.querySelector(".anticon-swap"));
    expect(moveTo().map((i) => i.textContent)).toEqual(["ثبت‌شده", "در بررسی", "ردشده"]);
    await act(async () => { moveTo()[2].click(); });
    await waitFor(() => starts().length === 2, "the chosen cards' operation");
    expect(starts()[1]).toEqual({ action: "set", records: [{ id: "r", version: 2 }], set: { state: "rejected" } });
    await page.unmount();
  });

  it("opens a new board of a form with a workflow on its statuses", async () => {
    const { defaultOptions } = await import("./LayoutSwitch");
    const fields: FieldComponent[] = [{ type: "select", key: "status", label: "وضعیت", options: [{ value: "a", label: "الف" }] }, ...wfFields];
    expect(defaultOptions("board", fields).field).toBe("status");
    expect(defaultOptions("board", fields, "state").field).toBe("state");
  });
});

// ------------------------------------------------------------------------------------------ the layout picker

describe("the layout picker", () => {
  /** A window this wide, as AntD's breakpoints ask it (matchMedia). */
  const screenWidth = (width: number) => vi.stubGlobal("matchMedia", (media: string) => {
    const min = /min-width:\s*(\d+)px/.exec(media);
    const max = /max-width:\s*(\d+(?:\.\d+)?)px/.exec(media);
    const matches = (!min || width >= Number(min[1])) && (!max || width <= Number(max[1]));
    return { matches, media, onchange: null, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false };
  });

  it("names the layouts beside their icons, and on a phone shows the icons alone with the names for screen readers", async () => {
    const { LayoutBar } = await import("./LayoutSwitch");
    const bar = <LayoutBar layout="board" onLayout={() => {}} options={{}} onOptions={() => {}} fields={fields} />;
    const items = (div: HTMLElement) => [...div.querySelectorAll<HTMLElement>(".ant-segmented-item-label")];

    screenWidth(1440);
    let page = await render(bar);
    expect(items(page.div).map((i) => i.textContent)).toEqual(["جدول", "بورد", "تقویم", "زمان‌بندی"]);
    expect(page.div.querySelector(".ant-segmented .sr-only")).toBeNull();
    await page.unmount();

    // four names run off a phone's width
    screenWidth(390);
    page = await render(bar);
    expect(items(page.div).map((i) => i.querySelector(".sr-only")?.textContent)).toEqual(["جدول", "بورد", "تقویم", "زمان‌بندی"]);
    expect(items(page.div).map((i) => i.title)).toEqual(["جدول", "بورد", "تقویم", "زمان‌بندی"]);
    expect(items(page.div).every((i) => !!i.querySelector(".anticon"))).toBe(true);
    await page.unmount();
  });
});

// ------------------------------------------------------------------------------------------ timeline

describe("the timeline", () => {
  it("draws bars over the Jalali month with today's line, and moves or stretches them from the keyboard", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2025-12-01T08:30:00Z")); // ۱۰ آذر ۱۴۰۴, noon in Tehran
    const calls = fakeApi({
      "POST /forms/f1/records/query": () => ({ data: { items: [record("a", { start: "2025-12-01", due: "2025-12-03" })], total: 1, pageSize: 1000 } }),
      "PATCH /forms/f1/records/a": (body) => ({ data: { id: "a", readable: true, version: 3, record: record("a", { start: "2025-12-01", due: "2025-12-03", ...body.set }, { version: 3 }) } }),
    });
    const page = await render(<TimelineView formId="f1" query={{}} options={{ start: "start", end: "due" }} fields={fields} onOpen={() => {}} />);
    await waitFor(() => !!page.div.querySelector(".rv-bar"), "the bar");
    expect(calls[0].body.window).toEqual({ field: "start", end: "due", from: "2025-11-22", to: "2025-12-21" });
    expect(page.div.textContent).toContain("آذر ۱۴۰۴");
    // three days of 34 px (two pixels of gap), and a today line in the scale and in the row
    expect((page.div.querySelector(".rv-bar") as HTMLElement).style.width).toBe("100px");
    expect(page.div.querySelectorAll(".rv-tl-today").length).toBeGreaterThanOrEqual(2);

    const bar = () => page.div.querySelector(".rv-bar")!;
    await key(bar(), "ArrowLeft"); // a day later, both ends
    await waitFor(() => calls.filter((c) => c.method === "PATCH").length === 1, "the move");
    expect(calls.filter((c) => c.method === "PATCH")[0].body).toEqual({ set: { start: "2025-12-02", due: "2025-12-04" }, expectedVersion: 2 });
    await act(async () => { await new Promise((r) => setTimeout(r, 50)); }); // the answer (version 3) is taken
    await act(async () => { bar().dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowLeft", altKey: true, shiftKey: true, bubbles: true })); });
    await waitFor(() => calls.filter((c) => c.method === "PATCH").length === 2, "the stretch");
    expect(calls.filter((c) => c.method === "PATCH")[1].body).toEqual({ set: { due: "2025-12-05" }, expectedVersion: 3 });
    await page.unmount();
  });

  it("sends a second move of a bar made before the first one's answer after it, with that answer's version", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2025-12-01T08:30:00Z"));
    let version = 2;
    const calls = fakeApi({
      "POST /forms/f1/records/query": () => ({ data: { items: [record("a", { start: "2025-12-01", due: "2025-12-03" })], total: 1, pageSize: 1000 } }),
      "PATCH /forms/f1/records/a": async (body) => {
        await new Promise((r) => setTimeout(r, 150));
        if (body.expectedVersion !== version) return { status: 409, data: { status: 409, code: "version_conflict", title: "تعارض", extra: { version } } };
        version += 1;
        return { data: { id: "a", readable: true, version, record: record("a", body.set, { version }) } };
      },
    });
    const page = await render(<TimelineView formId="f1" query={{}} options={{ start: "start", end: "due" }} fields={fields} onOpen={() => {}} />);
    await waitFor(() => !!page.div.querySelector(".rv-bar"), "the bar");
    await key(page.div.querySelector(".rv-bar")!, "ArrowLeft");
    await key(page.div.querySelector(".rv-bar")!, "ArrowLeft"); // a day more, before the first answer
    await waitFor(() => calls.filter((c) => c.method === "PATCH").length === 2, "the second move");
    await settle(250);
    expect(calls.filter((c) => c.method === "PATCH").map((c) => c.body)).toEqual([
      { set: { start: "2025-12-02", due: "2025-12-04" }, expectedVersion: 2 },
      { set: { start: "2025-12-03", due: "2025-12-05" }, expectedVersion: 3 },
    ]);
    expect(version).toBe(4);
    expect(document.body.textContent).not.toContain("شخص دیگری");
    await page.unmount();
  });
});

// ------------------------------------------------------------------------------------------ calendar

describe("the calendar", () => {
  it("shows records on their Jalali days (Saturday first, Tehran time) and moves them by days from the keyboard", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2025-12-01T08:00:00Z")); // ۱۰ آذر ۱۴۰۴
    const calls = fakeApi({
      "POST /forms/f1/records/query": () => ({ data: { items: [record("a", { start: "2025-12-01", due: "2025-12-03" })], total: 1, pageSize: 500 } }),
      "PATCH /forms/f1/records/a": (body) => ({ data: { id: "a", readable: true, version: 3, record: record("a", body.set, { version: 3 }) } }),
    });
    const page = await render(<CalendarView formId="f1" query={{}} options={{ start: "start", end: "due" }} fields={fields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-event").length > 0, "the record");
    // the window of the month grid: 1 Azar 1404 is a Saturday, the grid ends on Friday 5 Dey
    expect(calls[0].body.window).toEqual({ field: "start", end: "due", from: "2025-11-22", to: "2025-12-26" });
    expect(page.div.textContent).toContain("آذر ۱۴۰۴");
    expect(page.div.querySelector(".rv-cal-head")!.textContent).toBe("شنبه");
    const days = [...page.div.querySelectorAll<HTMLElement>(".rv-day")];
    expect(days).toHaveLength(35);
    const withRecord = days.filter((d) => d.querySelector(".rv-event")).map((d) => d.querySelector(".rv-day-num")!.textContent);
    expect(withRecord).toEqual(["۱۰", "۱۱", "۱۲"]);
    expect(days[9].classList.contains("rv-today")).toBe(true);

    // Alt+← : a day later (right to left); the end moves with the start
    await key(page.div.querySelector(".rv-event")!, "ArrowLeft");
    await waitFor(() => calls.some((c) => c.method === "PATCH"), "the move");
    expect(calls.find((c) => c.method === "PATCH")!.body).toEqual({ set: { start: "2025-12-02", due: "2025-12-04" }, expectedVersion: 2 });
    await waitFor(() => days[12].querySelector(".rv-event") !== null && days[9].querySelector(".rv-event") === null, "the record a day later");
    await page.unmount();
  });

  it("keeps the focus on a record moved from the keyboard", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2025-12-01T08:00:00Z")); // ۱۰ آذر ۱۴۰۴
    const calls = fakeApi({
      "POST /forms/f1/records/query": () => ({ data: { items: [record("a", { start: "2025-12-01" })], total: 1, pageSize: 500 } }),
      "PATCH /forms/f1/records/a": (body) => ({
        data: { id: "a", readable: true, version: body.expectedVersion + 1, record: record("a", body.set, { version: body.expectedVersion + 1 }) },
      }),
    });
    const page = await render(<CalendarView formId="f1" query={{}} options={{ start: "start" }} fields={fields} onOpen={() => {}} />);
    await waitFor(() => page.div.querySelectorAll(".rv-event").length > 0, "the record");
    const days = () => [...page.div.querySelectorAll<HTMLElement>(".rv-day")];
    const chip = page.div.querySelector<HTMLElement>(".rv-event")!;
    chip.focus();
    expect(document.activeElement).toBe(chip);

    await key(chip, "ArrowLeft"); // a day later: the chip is drawn in the next day's cell
    await waitFor(() => days()[10].querySelector(".rv-event") !== null, "the record a day later");
    expect(focused("rv-event", "وام a")).toBe("the وام a");
    await settle();
    expect(focused("rv-event", "وام a")).toBe("the وام a");
    await key(document.activeElement!, "ArrowDown"); // and a week later from there
    await waitFor(() => days()[17].querySelector(".rv-event") !== null, "the record a week later");
    await settle();
    expect(calls.filter((c) => c.method === "PATCH").map((c) => c.body)).toEqual([
      { set: { start: "2025-12-02" }, expectedVersion: 2 },
      { set: { start: "2025-12-09" }, expectedVersion: 3 },
    ]);
    expect(focused("rv-event", "وام a")).toBe("the وام a");
    await page.unmount();
  });

  it("puts an instant of a daylight-saving summer (before 1401) on its Tehran day", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2021-06-25T08:00:00Z")); // ۴ تیر ۱۴۰۰
    // the server's window (Asia/Tehran: +04:30 that summer) holds a meeting at 00:30 on Saturday ۲۹ خرداد, the grid's first day
    const calls = fakeApi({
      "POST /forms/f1/records/query": () => ({ data: { items: [record("a", { meeting: "2021-06-18T20:00:00Z" })], total: 1, pageSize: 500 } }),
    });
    const withMeeting: FieldComponent[] = [...fields, { type: "datetime", key: "meeting", label: "جلسه" }];
    const page = await render(<CalendarView formId="f1" query={{}} options={{ start: "meeting" }} fields={withMeeting} onOpen={() => {}} />);
    await waitFor(() => calls.length > 0, "the month's query");
    expect(calls[0].body.window.from).toBe("2021-06-19");
    await settle();
    const days = [...page.div.querySelectorAll<HTMLElement>(".rv-day")];
    expect(days.filter((d) => d.querySelector(".rv-event")).map((d) => d.querySelector(".rv-day-num")!.textContent)).toEqual(["۲۹"]);
    // the week of today (۲۹ خرداد to ۴ تیر): the chip reads its Tehran time
    const week = [...page.div.querySelectorAll<HTMLElement>(".ant-segmented-item")].find((x) => x.textContent === "هفته")!;
    await act(async () => { week.querySelector("input")!.click(); });
    await settle();
    expect(page.div.querySelector(".rv-event")?.textContent).toContain("۰۰:۳۰");
    await page.unmount();
  });
});
