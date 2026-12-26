// The record's activity stream: history, comments, links, automation runs and the steps of its case — each read from its
// own (security-trimmed) endpoint — merged into one list by time. Pure functions (stream.test.ts).
import type { RunItem } from "@/modules/automation/api";
import type { TimelineEntry } from "@/modules/process/api";
import type { CommentItem, HistoryEntry, LinkItem } from "./api";

export type ActivityKind = "comment" | "history" | "link" | "automation" | "process";

/** In this order on the filter; also the order of two items at the same moment. */
export const ACTIVITY_KINDS: { key: ActivityKind; label: string }[] = [
  { key: "comment", label: "نظرها" },
  { key: "history", label: "تغییرها" },
  { key: "link", label: "پیوندها" },
  { key: "automation", label: "اتوماسیون" },
  { key: "process", label: "مراحل پرونده" },
];

export interface ActivityItem {
  /** unique in the stream: kind and id of the source item (and the event of a link) */
  key: string;
  kind: ActivityKind;
  /** ISO time the stream is sorted by */
  at: string;
  actor?: string | null;
  comment?: CommentItem;
  history?: HistoryEntry;
  link?: LinkItem;
  linkEvent?: "added" | "removed";
  run?: RunItem;
  step?: TimelineEntry;
}

export const commentKey = (commentId: string) => `comment:${commentId}`;

export const commentActivities = (items?: CommentItem[] | null): ActivityItem[] =>
  (items ?? []).map((c) => ({ key: commentKey(c.id), kind: "comment", at: c.createdAt, actor: c.authorName, comment: c }));

export const historyActivities = (items?: HistoryEntry[] | null): ActivityItem[] =>
  (items ?? []).map((h) => ({ key: `history:${h.id}`, kind: "history", at: h.changedAt, actor: h.changedByName, history: h }));

/** A link is two events: added, and (when taken away) removed. */
export const linkActivities = (items?: LinkItem[] | null): ActivityItem[] =>
  (items ?? []).flatMap((l): ActivityItem[] => [
    { key: `link:${l.id}:added`, kind: "link", at: l.createdAt, actor: l.createdByName, link: l, linkEvent: "added" },
    ...(l.removedAt ? [{ key: `link:${l.id}:removed`, kind: "link" as const, at: l.removedAt, actor: l.removedByName, link: l, linkEvent: "removed" as const }] : []),
  ]);

export const runActivities = (items?: RunItem[] | null): ActivityItem[] =>
  (items ?? []).map((r) => ({ key: `automation:${r.id}`, kind: "automation", at: r.createdAt, actor: r.actorName, run: r }));

export const processActivities = (items?: TimelineEntry[] | null): ActivityItem[] =>
  (items ?? []).map((e) => ({ key: `process:${e.type}:${e.key}`, kind: "process", at: e.at, actor: e.actorName, step: e }));

const time = (at: string) => {
  const t = Date.parse(at);
  return Number.isFinite(t) ? t : 0;
};
const rank = (k: ActivityKind) => ACTIVITY_KINDS.findIndex((x) => x.key === k);

/**
 * One list, newest first; items at the same moment keep the order of {@link ACTIVITY_KINDS} and then of their keys, so
 * the stream never jumps between renders. An item that comes twice (the same key) is kept once.
 */
export function mergeActivity(...lists: (ActivityItem[] | null | undefined)[]): ActivityItem[] {
  const seen = new Set<string>();
  const all: ActivityItem[] = [];
  for (const list of lists)
    for (const item of list ?? []) {
      if (seen.has(item.key)) continue;
      seen.add(item.key);
      all.push(item);
    }
  return all.sort((a, b) => time(b.at) - time(a.at) || rank(a.kind) - rank(b.kind) || (a.key < b.key ? -1 : a.key > b.key ? 1 : 0));
}

/** The kinds chosen on the filter (none chosen: everything). */
export const filterActivity = (items: ActivityItem[], kinds: readonly ActivityKind[]): ActivityItem[] =>
  kinds.length === 0 ? items : items.filter((i) => kinds.includes(i.kind));

export function countByKind(items: ActivityItem[]): Record<ActivityKind, number> {
  const out: Record<ActivityKind, number> = { comment: 0, history: 0, link: 0, automation: 0, process: 0 };
  for (const i of items) out[i.kind]++;
  return out;
}
