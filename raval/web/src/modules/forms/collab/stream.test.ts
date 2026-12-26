// The record's activity stream: each source becomes stream items, merged by time, filterable by kind.
// Run: npx vitest run src/modules/forms/collab
import { describe, expect, it } from "vitest";
import type { RunItem } from "@/modules/automation/api";
import type { TimelineEntry } from "@/modules/process/api";
import type { CommentItem, HistoryEntry, LinkItem } from "./api";
import {
  commentActivities, commentKey, countByKind, filterActivity, historyActivities, linkActivities, mergeActivity, processActivities, runActivities,
} from "./stream";

const comment = (id: string, at: string, authorName = "علی"): CommentItem => ({ id, authorId: "u1", authorName, body: "نظر " + id, createdAt: at, mine: false });
const history = (id: number, at: string, action: HistoryEntry["action"] = "update"): HistoryEntry =>
  ({ id, version: id, action, changes: {}, changedByName: "مریم", changedAt: at });
const link = (id: string, at: string, removedAt?: string): LinkItem => ({
  id, kind: "blocks", label: "مسدودکنندهٔ", createdAt: at, createdByName: "رضا", removedAt: removedAt ?? null, removedByName: removedAt ? "سارا" : null,
  confidential: true, record: null, canRemove: false, // a confidential link is never the person's to take away
});
const run = (id: string, at: string): RunItem =>
  ({ id, ruleId: "r1", ruleName: "قاعده", trigger: "record.updated", depth: 1, status: "ok", actions: [], createdAt: at, actorName: "مریم" });
const step = (key: string, at: string, type: TimelineEntry["type"] = "activity"): TimelineEntry => ({ type, key, at, nodeName: "بررسی", actorName: "کارتابل" });

describe("sources to stream items", () => {
  it("gives every item a kind, a time, an actor and a key unique across kinds", () => {
    const items = [
      ...commentActivities([comment("c1", "2026-11-01T08:00:00Z")]),
      ...historyActivities([history(7, "2026-11-01T08:00:00Z")]),
      ...runActivities([run("x1", "2026-11-01T08:00:00Z")]),
      ...processActivities([step("1", "2026-11-01T08:00:00Z"), step("1", "2026-11-01T08:00:00Z", "comment")]),
    ];
    expect(items.map((i) => i.key)).toEqual(["comment:c1", "history:7", "automation:x1", "process:activity:1", "process:comment:1"]);
    expect(items.map((i) => i.actor)).toEqual(["علی", "مریم", "مریم", "کارتابل", "کارتابل"]);
    expect(commentKey("c1")).toBe("comment:c1");
  });

  it("makes a link two events once it was taken away", () => {
    const items = linkActivities([link("l1", "2026-11-01T08:00:00Z"), link("l2", "2026-11-01T09:00:00Z", "2026-11-02T10:00:00Z")]);
    expect(items.map((i) => [i.key, i.linkEvent, i.at, i.actor])).toEqual([
      ["link:l1:added", "added", "2026-11-01T08:00:00Z", "رضا"],
      ["link:l2:added", "added", "2026-11-01T09:00:00Z", "رضا"],
      ["link:l2:removed", "removed", "2026-11-02T10:00:00Z", "سارا"],
    ]);
  });

  it("takes missing sources as empty (a source the person may not read)", () => {
    expect(commentActivities(undefined)).toEqual([]);
    expect(historyActivities(null)).toEqual([]);
    expect(processActivities(undefined)).toEqual([]);
    expect(mergeActivity(undefined, null, [])).toEqual([]);
  });
});

describe("merging", () => {
  const stream = mergeActivity(
    commentActivities([comment("c1", "2026-11-01T08:00:00Z"), comment("c2", "2026-11-03T08:00:00.500Z")]),
    historyActivities([history(1, "2026-11-01T07:59:00Z", "create"), history(2, "2026-11-03T08:00:00.500Z")]),
    linkActivities([link("l1", "2026-11-02T08:00:00Z", "2026-11-04T08:00:00Z")]),
    runActivities([run("x1", "2026-11-03T08:00:00.200Z")]),
    processActivities([step("9", "2026-11-01T07:59:30Z")]),
  );

  it("puts everything newest first", () => {
    expect(stream.map((i) => i.key)).toEqual([
      "link:l1:removed", "comment:c2", "history:2", "automation:x1", "link:l1:added", "comment:c1", "process:activity:9", "history:1",
    ]);
  });

  it("orders items of the same moment by kind, the same way every time", () => {
    const at = "2026-11-05T10:00:00Z";
    const a = mergeActivity(runActivities([run("x", at)]), historyActivities([history(5, at)]), commentActivities([comment("c", at)]));
    const b = mergeActivity(commentActivities([comment("c", at)]), runActivities([run("x", at)]), historyActivities([history(5, at)]));
    expect(a.map((i) => i.key)).toEqual(["comment:c", "history:5", "automation:x"]);
    expect(b).toEqual(a);
  });

  it("keeps an item that comes twice once", () => {
    const twice = mergeActivity(commentActivities([comment("c1", "2026-11-01T08:00:00Z")]), commentActivities([comment("c1", "2026-11-01T08:00:00Z")]));
    expect(twice).toHaveLength(1);
  });

  it("puts items without a readable time last instead of failing", () => {
    const odd = mergeActivity(commentActivities([comment("c0", "نامعلوم")]), commentActivities([comment("c1", "2026-11-01T08:00:00Z")]));
    expect(odd.map((i) => i.key)).toEqual(["comment:c1", "comment:c0"]);
  });

  it("filters by kind (nothing chosen: everything) and counts each kind", () => {
    expect(filterActivity(stream, [])).toBe(stream);
    expect(filterActivity(stream, ["comment"]).map((i) => i.key)).toEqual(["comment:c2", "comment:c1"]);
    expect(filterActivity(stream, ["link", "process"]).map((i) => i.key)).toEqual(["link:l1:removed", "link:l1:added", "process:activity:9"]);
    expect(countByKind(stream)).toEqual({ comment: 2, history: 2, link: 2, automation: 1, process: 1 });
  });
});
