// The board's columns, lanes, WIP limits, moves and colours. Run: npx vitest run src/modules/forms/views
import { describe, expect, it } from "vitest";
import type { FieldComponent } from "@/components/forms/schema";
import type { BoardWorkflowInfo, TransitionInfo } from "../workflow/model";
import {
  appendCards, boardColumns, boardLanes, canMove, cellGroup, chosenMoves, colorOf, columnTargets, fromServer, keyOf, moveCard, moveSet, moveTransition,
  neighbour, nextOffset, NO_VALUE, NO_VALUE_LABEL, PALETTE, STATUS_COLORS,
} from "./board";
import type { GroupData, LayoutRecord } from "./types";

const status: FieldComponent = {
  type: "select", key: "status", label: "وضعیت وام",
  options: [{ value: "new", label: "ثبت‌شده" }, { value: "review", label: "در حال بررسی" }, { value: "approved", label: "تأییدشده" }],
};
const card = (id: string, data: Record<string, unknown> = {}, extra: Partial<LayoutRecord> = {}): LayoutRecord => ({
  id, formId: "f", formVersion: 1, status: "submitted", version: 1, data, createdAt: "2025-12-01T08:00:00Z", updatedAt: "2025-12-01T08:00:00Z",
  uniquePermissions: false, editable: true, ...extra,
});
const g = (value: string | null, count: number, extra: Partial<GroupData> = {}): GroupData =>
  ({ value, label: value ?? NO_VALUE_LABEL, lane: null, laneLabel: null, count, records: [], ...extra });

describe("columns", () => {
  it("default to the field's options plus «بدون مقدار», with the server's counts summed over lanes", () => {
    const groups = [g("new", 2, { lane: "A" }), g("new", 1, { lane: "B" }), g("approved", 4, { lane: "A" }), g(null, 1, { lane: "B" })];
    const cols = boardColumns({ field: "status", fieldDef: status, groups });
    expect(cols.map((c) => [c.label, c.count])).toEqual([["ثبت‌شده", 3], ["در حال بررسی", 0], ["تأییدشده", 4], [NO_VALUE_LABEL, 1]]);
    expect(cols[3].key).toBe(NO_VALUE);
    expect(cols.some((c) => c.over)).toBe(false);
  });

  it("append values the records hold outside the options (a removed option), and hide empty ones on request", () => {
    const cols = boardColumns({ field: "status", fieldDef: status, groups: [g("new", 1), g("lost", 2, { label: "lost" })], hideEmpty: true });
    expect(cols.map((c) => [c.value, c.count, c.extra])).toEqual([["new", 1, false], ["lost", 2, true]]);
  });

  it("follow the view's own columns: order, labels and WIP limits that turn a column red", () => {
    const cols = boardColumns({
      field: "status", fieldDef: status,
      configured: [{ value: "review", wip: 2 }, { value: "new", label: "تازه", wip: 5 }, { value: null, label: "بی‌وضعیت" }],
      groups: [g("new", 1), g("review", 3), g("approved", 9)],
    });
    expect(cols.map((c) => [c.label, c.count, c.wip, c.over])).toEqual([
      ["در حال بررسی", 3, 2, true], ["تازه", 1, 5, false], ["بی‌وضعیت", 0, null, false],
    ]);
  });

  it("are the statuses for $status and the people present for person fields and owners", () => {
    expect(boardColumns({ field: "$status", groups: [g("submitted", 3)] }).map((c) => [c.value, c.label, c.count])).toEqual([
      ["draft", "پیش‌نویس", 0], ["submitted", "ثبت‌شده", 3], ["archived", "بایگانی", 0],
    ]);
    const person: FieldComponent = { type: "user", key: "assignee", label: "مسئول" };
    const people = [g("u2", 1, { label: "مریم" }), g("u1", 2, { label: "احمد" })];
    expect(boardColumns({ field: "assignee", fieldDef: person, groups: people }).map((c) => c.label)).toEqual(["احمد", "مریم", NO_VALUE_LABEL]);
    expect(boardColumns({ field: "$owner", groups: people }).map((c) => c.label)).toEqual(["احمد", "مریم"]); // a record always has an owner
  });
});

describe("lanes", () => {
  it("come in the server's order by label with «بدون مقدار» last, each with its count", () => {
    const lanes = boardLanes([g("new", 1, { lane: null }), g("new", 2, { lane: "B", laneLabel: "ب" }), g("review", 1, { lane: "A", laneLabel: "الف" }), g("review", 4, { lane: "B", laneLabel: "ب" })]);
    expect(lanes.map((l) => [l.label, l.count])).toEqual([["الف", 1], ["ب", 6], [NO_VALUE_LABEL, 1]]);
  });
});

describe("moves", () => {
  const from = { column: "new", lane: NO_VALUE };

  it("are allowed to another column; across lanes only when the lane's field can be set", () => {
    expect(canMove({ field: "status", from, to: { column: "review", lane: NO_VALUE }, laneMovable: false })).toBe(true);
    expect(canMove({ field: "status", from, to: from, laneMovable: true })).toBe(false);
    expect(canMove({ field: "status", from, to: { column: "new", lane: "A" }, laneMovable: false })).toBe(false);
    expect(canMove({ field: "status", from, to: { column: "new", lane: "A" }, laneMovable: true })).toBe(true);
    // an owner is never removed; a submitted record never goes back to draft
    expect(canMove({ field: "$owner", from: { column: "u1", lane: NO_VALUE }, to: { column: NO_VALUE, lane: NO_VALUE }, laneMovable: false })).toBe(false);
    expect(canMove({ field: "$status", from: { column: "submitted", lane: NO_VALUE }, to: { column: "draft", lane: NO_VALUE }, laneMovable: false })).toBe(false);
    expect(canMove({ field: "$status", from: { column: "draft", lane: NO_VALUE }, to: { column: "submitted", lane: NO_VALUE }, laneMovable: false })).toBe(true);
  });

  it("set the column's value (null for «بدون مقدار») and, across lanes, the lane's", () => {
    expect(moveSet("status", from, { column: "review", lane: NO_VALUE })).toEqual({ status: "review" });
    expect(moveSet("status", from, { column: NO_VALUE, lane: NO_VALUE })).toEqual({ status: null });
    expect(moveSet("status", { column: "new", lane: "A" }, { column: "new", lane: "B" }, "branch")).toEqual({ branch: "B" });
    expect(moveSet("status", { column: "new", lane: "true" }, { column: "review", lane: "false" }, "urgent")).toEqual({ status: "review", urgent: false });
    expect(moveSet("$owner", { column: "u1", lane: NO_VALUE }, { column: "u2", lane: NO_VALUE })).toEqual({ $owner: "u2" });
  });

  it("move the card at once: it leaves its cell, goes on top of the target and the counts follow", () => {
    const a = card("a", { status: "new" });
    const b = card("b", { status: "review" });
    const groups = [g("new", 3, { records: [a] }), g("review", 1, { records: [b] })];
    const moved = moveCard(groups, a, from, { column: "review", lane: NO_VALUE }, { label: "در حال بررسی" });
    expect(moved.map((x) => [x.value, x.count, x.records.map((r) => r.id)])).toEqual([["new", 2, []], ["review", 2, ["a", "b"]]]);
    // into a cell the board did not have yet (an empty column)
    const fresh = moveCard(groups, a, from, { column: "approved", lane: NO_VALUE }, { label: "تأییدشده" });
    expect(fresh.find((x) => x.value === "approved")).toMatchObject({ count: 1, label: "تأییدشده", lane: null });
    expect(groups[0].records).toHaveLength(1); // the board it came from is untouched (a failed move goes back to it)
  });

  it("go to the neighbouring column from the keyboard, and pages of a column append without duplicates", () => {
    const cols = boardColumns({ field: "status", fieldDef: status, groups: [] });
    expect(neighbour(cols, "new", 1)?.value).toBe("review");
    expect(neighbour(cols, "new", -1)).toBeUndefined();
    expect(neighbour(cols, "approved", 1)?.key).toBe(NO_VALUE);
    const a = card("a");
    const more = appendCards([g("new", 3, { records: [a] })], { column: "new", lane: NO_VALUE }, [card("a"), card("b")]);
    expect(more[0].records.map((r) => r.id)).toEqual(["a", "b"]);
    expect(keyOf(null)).toBe(NO_VALUE);
  });

  it("load a cell's next page from where its own pages left off in the server's order", () => {
    const review = { column: "review", lane: NO_VALUE };
    const [r1, r2, r3, m] = [card("r1"), card("r2"), card("r3"), card("m")];
    let groups = fromServer([g("new", 1, { records: [m] }), g("review", 5, { records: [r1, r2, r3] })]);
    expect(nextOffset(cellGroup(groups, review))).toBe(3);
    // a card moved in takes a place somewhere in the server's order, not among the three loaded: the next page still starts
    // at the fourth record; a card moved out frees its place
    groups = moveCard(groups, m, from, review, { label: "در حال بررسی" });
    expect(nextOffset(cellGroup(groups, review))).toBe(3);
    groups = moveCard(groups, r2, review, from, { label: "ثبت‌شده" });
    expect(nextOffset(cellGroup(groups, review))).toBe(2);
    expect(nextOffset(cellGroup(groups, from))).toBe(0); // r2 was not listed there
    // and back: it takes its old place again
    groups = moveCard(groups, r2, from, review, { label: "در حال بررسی" });
    expect(nextOffset(cellGroup(groups, review))).toBe(3);
    // the next page lists the moved card too: shown once, and from then on counted
    groups = appendCards(groups, review, [card("r4"), m, card("r5")]);
    expect(cellGroup(groups, review)!.records.map((r) => r.id)).toEqual(["r2", "m", "r1", "r3", "r4", "r5"]);
    expect(nextOffset(cellGroup(groups, review))).toBe(6);
  });
});

describe("colours", () => {
  it("follow the option's place or the status, and never a masked value", () => {
    expect(colorOf("status", status, card("a", { status: "review" }))).toBe(PALETTE[1]);
    expect(colorOf("$status", undefined, card("a", {}, { status: "draft" }))).toBe(STATUS_COLORS.draft);
    expect(colorOf("status", status, card("a", { status: "••••" }, { masked: ["status"] }))).toBeUndefined();
    expect(colorOf("status", status, card("a", {}))).toBeUndefined();
    expect(colorOf(null, status, card("a", { status: "new" }))).toBeUndefined();
  });
});

// ------------------------------------------------------------------------------------------ a workflow's statuses

describe("a workflow's statuses", () => {
  // registered → review → approved | rejected; back to registered from anywhere (server: WorkflowTests.Schema)
  const flow: BoardWorkflowInfo = {
    field: "state", initial: "registered",
    statuses: [
      { value: "registered", label: "ثبت‌شده", category: "todo", color: "blue" }, { value: "review", label: "در بررسی", category: "doing", color: "orange" },
      { value: "approved", label: "تأییدشده", category: "done", color: "green" }, { value: "rejected", label: "ردشده", category: "done", color: "red" },
    ],
    moves: { registered: ["review"], review: ["approved", "rejected", "registered"], approved: ["registered"], rejected: ["registered"] },
  };
  const state: FieldComponent = { type: "select", key: "state", label: "وضعیت", options: flow.statuses.map((s) => ({ value: s.value, label: s.label })) };
  const t = (to: string, label: string, require: string[] = []): TransitionInfo => ({ id: to, label, to, require });
  // a card in review that the person may approve or send back, not reject
  const inReview = card("a", { state: "review" }, { transitions: [t("approved", "تأیید"), t("registered", "بازگشایی")] });
  const review = { column: "review", lane: NO_VALUE };
  const to = (column: string, lane = NO_VALUE) => ({ column, lane });

  it("are the columns, with their colours; «بدون مقدار» only while records saved before the workflow are in it", () => {
    const cols = boardColumns({ field: "state", fieldDef: state, groups: [g("review", 2)], statuses: flow.statuses });
    expect(cols.map((c) => [c.label, c.status?.category, c.status?.color])).toEqual([
      ["ثبت‌شده", "todo", "blue"], ["در بررسی", "doing", "orange"], ["تأییدشده", "done", "green"], ["ردشده", "done", "red"],
    ]);
    const legacy = boardColumns({ field: "state", fieldDef: state, groups: [g(null, 1)], statuses: flow.statuses });
    expect(legacy.map((c) => c.key)).toEqual(["registered", "review", "approved", "rejected", NO_VALUE]);
    expect(legacy[4].status).toBeUndefined();
  });

  it("let a card go only where a transition it offers leads, never to an empty status", () => {
    const axes = { field: "state", flow };
    expect(moveTransition(inReview, axes, review, to("approved"))).toEqual(t("approved", "تأیید"));
    expect(moveTransition(inReview, axes, review, to("rejected"))).toBeNull();
    expect(canMove({ field: "state", from: review, to: to("approved"), laneMovable: false, card: inReview, flow })).toBe(true);
    expect(canMove({ field: "state", from: review, to: to("rejected"), laneMovable: false, card: inReview, flow })).toBe(false);
    expect(canMove({ field: "state", from: review, to: to(NO_VALUE), laneMovable: false, card: inReview, flow })).toBe(false);
    // a card that offers nothing (the person may not edit it, or a move of it awaits the server's answer) stays
    expect(canMove({ field: "state", from: review, to: to("approved"), laneMovable: false, card: { ...inReview, transitions: [] }, flow })).toBe(false);
    // a record saved before the workflow reads as the initial status: given it, it takes no transition
    const legacy = card("b", {}, { transitions: [t("review", "ارسال")] });
    expect(moveTransition(legacy, axes, to(NO_VALUE), to("registered"))).toBeUndefined();
    expect(moveTransition(legacy, axes, to(NO_VALUE), to("review"))).toEqual(t("review", "ارسال"));
    expect(moveTransition(legacy, axes, to(NO_VALUE), to("approved"))).toBeNull();
    // a value that is no status (a column for a removed option) takes no card
    expect(moveTransition(inReview, axes, review, to("lost"))).toBeNull();
  });

  it("apply to lanes of the status field, and to nothing when the board is of another field", () => {
    const lanes = { field: "branch", laneField: "state", flow };
    expect(moveTransition(inReview, lanes, { column: "A", lane: "review" }, { column: "A", lane: "approved" })).toEqual(t("approved", "تأیید"));
    expect(canMove({ field: "branch", from: { column: "A", lane: "review" }, to: { column: "A", lane: "rejected" }, laneMovable: true, card: inReview, laneField: "state", flow })).toBe(false);
    // across columns of the other field the status stays: any column
    expect(canMove({ field: "branch", from: { column: "A", lane: "review" }, to: { column: "B", lane: "review" }, laneMovable: true, card: inReview, laneField: "state", flow })).toBe(true);
    expect(moveTransition(inReview, { field: "branch", flow }, to("A"), to("B"))).toBeUndefined();
    expect(moveTransition(inReview, { field: "state", flow: null }, review, to("rejected"))).toBeUndefined();
  });

  it("take the keyboard past the columns a card may not go to", () => {
    const cols = boardColumns({ field: "state", fieldDef: state, groups: [], statuses: flow.statuses });
    const ok = (c: { key: string }) => canMove({ field: "state", from: review, to: to(c.key), laneMovable: false, card: inReview, flow });
    // right to left: the next column is the left one; «تأییدشده» is next, «ردشده» beyond it is not offered
    expect(neighbour(cols, "review", 1, ok)?.key).toBe("approved");
    expect(neighbour(cols, "review", -1, ok)?.key).toBe("registered");
    const onlyBack = { ...inReview, transitions: [t("registered", "بازگشایی")] };
    expect(neighbour(cols, "review", 1, (c) => canMove({ field: "state", from: review, to: to(c.key), laneMovable: false, card: onlyBack, flow }))).toBeUndefined();
    const fromNew = card("c", { state: "registered" }, { transitions: [t("approved", "تأیید سریع")] });
    expect(neighbour(cols, "registered", 1, (c) => canMove({ field: "state", from: to("registered"), to: to(c.key), laneMovable: false, card: fromNew, flow }))?.key).toBe("approved");
  });

  it("move chosen cards each along its own transitions, and whole columns to the statuses the server lists", () => {
    const other = card("b", { state: "review" }, { transitions: [t("rejected", "رد", ["note"]), t("registered", "بازگشایی")] });
    const chosen = [{ card: inReview, cell: review }, { card: other, cell: review }];
    expect(chosenMoves(chosen, "state", "approved", flow).map((c) => c.id)).toEqual(["a"]);
    expect(chosenMoves(chosen, "state", "rejected", flow).map((c) => c.id)).toEqual(["b"]);
    expect(chosenMoves(chosen, "state", "registered", flow).map((c) => c.id)).toEqual(["a", "b"]);
    const cols = boardColumns({ field: "state", fieldDef: state, groups: [g(null, 1)], statuses: flow.statuses });
    expect(columnTargets(cols, "state", "review", flow).map((c) => c.key)).toEqual(["registered", "approved", "rejected"]);
    expect(columnTargets(cols, "state", "approved", flow).map((c) => c.key)).toEqual(["registered"]);
    // records without a status move as the initial status does
    expect(columnTargets(cols, "state", NO_VALUE, flow).map((c) => c.key)).toEqual(["review"]);
    // someone who may change no status: nothing
    expect(columnTargets(cols, "state", "review", { ...flow, moves: { review: [] } })).toEqual([]);
    // a board of another field: every other column
    expect(columnTargets(cols, "branch", "review", flow).map((c) => c.key)).toEqual(["registered", "approved", "rejected", NO_VALUE]);
  });
});
