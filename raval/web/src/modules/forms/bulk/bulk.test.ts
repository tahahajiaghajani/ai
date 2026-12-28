// What the records page and the board send for a bulk change, and how they read an operation back.
// Run: npx vitest run src/modules/forms/bulk
import { afterEach, describe, expect, it, vi } from "vitest";
import { chosenMoves, columnTargets, keepChosen, NO_VALUE, type BoardColumn } from "../views/board";
import type { GroupData, LayoutRecord } from "../views/types";
import { actionText, bulkBody, exportSelection, firstFilter, offerAll, outcomeText, percent, pickRows, tableSelection } from "./bulk";

afterEach(() => vi.unstubAllGlobals());

const rows = [{ id: "a", version: 3 }, { id: "b", version: 1 }, { id: "c", version: 7 }];

describe("the table's choice", () => {
  it("keeps the version each row was chosen with, also when its page is no longer shown", () => {
    let picked = pickRows(new Map(), ["a", "b"], rows);
    expect([...picked]).toEqual([["a", 3], ["b", 1]]);
    // page 2: the rows of page 1 stay chosen with their versions (AntD keeps their keys), a row of this page joins
    picked = pickRows(picked, ["a", "b", "d"], [{ id: "d", version: 2 }]);
    expect([...picked]).toEqual([["a", 3], ["b", 1], ["d", 2]]);
    // a row taken out
    expect([...pickRows(picked, ["b", "d"], [])]).toEqual([["b", 1], ["d", 2]]);
  });

  it("acts on the rows chosen one by one or on every record the query matches", () => {
    const query = { viewId: "v1", rql: "amount > 5" };
    expect(tableSelection(new Map(), false, query, 120)).toBeNull();
    expect(tableSelection(new Map([["a", 3]]), false, query, 120)).toEqual({ kind: "ids", records: [{ id: "a", version: 3 }] });
    expect(tableSelection(new Map([["a", 3]]), true, query, 120)).toEqual({ kind: "query", query, count: 120 });
  });

  it("offers every matching record once the whole page is chosen and the list has more", () => {
    const all = new Map(rows.map((r) => [r.id, r.version]));
    expect(offerAll(all, false, rows, 120)).toBe(true);
    expect(offerAll(all, false, rows, 3)).toBe(false);                 // the page is the whole list
    expect(offerAll(new Map([["a", 3]]), false, rows, 120)).toBe(false);
    expect(offerAll(all, true, rows, 120)).toBe(false);               // already chosen
  });
});

describe("the request", () => {
  it("sends the records one by one with the versions seen, or the query, and the change", () => {
    expect(bulkBody({ kind: "ids", records: [{ id: "a", version: 3 }] }, "set", { set: { branch: "B" } }))
      .toEqual({ action: "set", records: [{ id: "a", version: 3 }], set: { branch: "B" } });
    expect(bulkBody({ kind: "query", query: { q: "علی" }, count: 9 }, "comment", { comment: "بررسی شد" }))
      .toEqual({ action: "comment", query: { q: "علی" }, comment: "بررسی شد" });
    expect(bulkBody({ kind: "query", query: {}, count: 9 }, "watch")).toEqual({ action: "watch", query: {} });
  });
});

describe("the export of the chosen records", () => {
  it("asks for the chosen rows within the page's query (its view's columns), or for everything the query matches", async () => {
    const bodies: any[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init: RequestInit) => {
      bodies.push({ url, method: init.method, csrf: (init.headers as Record<string, string>)["X-Raval-Request"], body: JSON.parse(String(init.body)) });
      return { ok: true, status: 200, headers: new Headers({ "Content-Disposition": 'attachment; filename="loan.csv"' }), blob: async () => new Blob(["x"]) };
    }));
    const saved = { create: URL.createObjectURL, revoke: URL.revokeObjectURL };
    URL.createObjectURL = () => "blob:x";
    URL.revokeObjectURL = () => {};
    try {
      await exportSelection("f1", { kind: "ids", records: [{ id: "a", version: 3 }, { id: "b", version: 1 }] }, { viewId: "v1", sort: "amount:desc" }, "csv");
      await exportSelection("f1", { kind: "query", query: { rql: "amount > 5" }, count: 40 }, { viewId: "v1" }, "xlsx");
    } finally {
      URL.createObjectURL = saved.create;
      URL.revokeObjectURL = saved.revoke;
    }
    expect(bodies).toEqual([
      { url: "/api/forms/f1/records/export", method: "POST", csrf: "1", body: { format: "csv", query: { viewId: "v1", sort: "amount:desc" }, ids: ["a", "b"] } },
      { url: "/api/forms/f1/records/export", method: "POST", csrf: "1", body: { format: "xlsx", query: { rql: "amount > 5" } } },
    ]);
  });
});

describe("an operation as the page shows it", () => {
  const op = { action: "set" as const, changes: [{ key: "status", label: "وضعیت", value: "تأییدشده" }], processed: 30, total: 120, succeeded: 27, unchanged: 1, failed: 2, skipped: 0 };

  it("says what it does and how it ended, in Persian", () => {
    expect(actionText(op)).toBe("تغییر «وضعیت» به «تأییدشده»");
    expect(actionText({ action: "delete", changes: [] })).toBe("حذف");
    expect(outcomeText(op)).toBe("۲۷ رکورد انجام شد، ۱ بدون تغییر، ۲ ناموفق.");
    expect(outcomeText({ succeeded: 1200, unchanged: 0, failed: 0, skipped: 3 })).toBe("۱٬۲۰۰ رکورد انجام شد، ۳ انجام نشد.");
    expect(percent(op)).toBe(25);
    expect(percent({ processed: 0, total: 0 })).toBe(0);
  });

  it("opens its report on what failed, else on what was not done", () => {
    expect(firstFilter({ failed: 2, skipped: 5 })).toBe("failed");
    expect(firstFilter({ failed: 0, skipped: 5 })).toBe("skipped");
    expect(firstFilter({ failed: 0, skipped: 0 })).toBe("all");
  });
});

// ------------------------------------------------------------------------------------------ the board

const card = (id: string, status: string, version = 2): LayoutRecord => ({
  id, formId: "f1", formVersion: 1, status: "submitted", version, data: { status }, createdAt: "", updatedAt: "", uniquePermissions: false, editable: true,
});
const column = (key: string): BoardColumn => ({ key, value: key === NO_VALUE ? null : key, label: key, wip: null, count: 1, over: false, extra: false });

describe("several cards of the board", () => {
  const groups: GroupData[] = [
    { value: "new", label: "تازه", lane: "A", count: 2, records: [card("a", "new"), card("b", "new")] },
    { value: "review", label: "بررسی", lane: "B", count: 1, records: [card("c", "review", 5)] },
  ];

  it("follows the chosen cards where the board now shows them and forgets the ones it does not", () => {
    const chosen = keepChosen(new Set(["a", "c", "gone"]), groups);
    expect([...chosen.keys()]).toEqual(["a", "c"]);
    expect(chosen.get("c")).toEqual({ card: groups[1].records[0], cell: { column: "review", lane: "B" } });
  });

  it("moves the chosen cards each in its own lane, leaving those already in the column", () => {
    const chosen = keepChosen(new Set(["a", "c"]), groups);
    expect(chosenMoves(chosen.values(), "status", "review").map((c) => c.id)).toEqual(["a"]);
    expect(chosenMoves(chosen.values(), "status", "done").map((c) => c.id)).toEqual(["a", "c"]);
  });

  it("never sends a submitted record back to draft nor leaves a record without an owner", () => {
    const status = keepChosen(new Set(["x"]), [{ value: "submitted", label: "", count: 1, records: [card("x", "")] }]);
    expect(chosenMoves(status.values(), "$status", "draft")).toEqual([]);
    const columns = [column("draft"), column("submitted"), column("archived")];
    expect(columnTargets(columns, "$status", "submitted").map((c) => c.key)).toEqual(["archived"]);
    expect(columnTargets(columns, "$status", "draft").map((c) => c.key)).toEqual(["submitted", "archived"]);
    expect(columnTargets([column("u1"), column("u2"), column(NO_VALUE)], "$owner", "u1").map((c) => c.key)).toEqual(["u2"]);
  });
});
