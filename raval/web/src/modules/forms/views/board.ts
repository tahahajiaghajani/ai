// The board's columns, lanes, colours and moves (pure; the server groups and counts: RecordQuery.Grouped). On a form with
// a workflow, a move that changes the status field is a transition the card offers (docs/spec/WORK.md §G).
import { STATUS_LABELS, type FieldComponent } from "@/components/forms/schema";
import type { BoardWorkflowInfo, StatusInfo, TransitionInfo } from "../workflow/model";
import type { BoardColumnDef, GroupData, LayoutRecord } from "./types";

/** Key of the «بدون مقدار» column and lane (option values never hold a NUL). */
export const NO_VALUE = "\u0000";
export const NO_VALUE_LABEL = "بدون مقدار";
export const keyOf = (value: string | null | undefined): string => value ?? NO_VALUE;
export const valueOfKey = (key: string): string | null => (key === NO_VALUE ? null : key);

const PEOPLE = ["user", "orgUnit"];

/** Columns: a choice, a person or a unit (a move sets it), the status or the owner (server: ViewLayouts.IsBoardField). */
export const isBoardField = (key: string, f?: FieldComponent) =>
  key === "$status" || key === "$owner" || ["select", "radio", ...PEOPLE].includes(f?.type ?? "");

/** Swimlanes and timeline rows: one comparable value per record (server: ViewLayouts.IsLaneField). */
export const isLaneField = (key: string, f?: FieldComponent) =>
  ["$status", "$owner", "$createdBy", "$orgUnit"].includes(key) ||
  (["select", "radio", "checkbox", "switch", "user", "group", "orgUnit", "lookup"].includes(f?.type ?? "") && !f?.multiple);

export const isColorField = (key: string, f?: FieldComponent) => key === "$status" || ["select", "radio"].includes(f?.type ?? "");

/** A card dropped into another lane changes the lane's field too: only form fields a move can set. */
export const laneMovable = (key: string | null | undefined, f?: FieldComponent) =>
  !!key && !key.startsWith("$") && ["select", "radio", "checkbox", "switch", "user", "group", "orgUnit"].includes(f?.type ?? "");

export interface BoardColumn {
  key: string;
  value: string | null;
  label: string;
  wip: number | null;
  /** readable records in the column (every lane) */
  count: number;
  /** more cards than the WIP limit: the column turns red */
  over: boolean;
  /** a value the records hold that is not among the field's options (a removed option, say) */
  extra: boolean;
  /** the workflow's status the column is (a board of the workflow's status field): its category and colour */
  status?: StatusInfo;
}

export interface BoardLane {
  key: string;
  value: string | null;
  label: string;
  count: number;
}

const byLabel = (a: { label: string }, b: { label: string }) => a.label.localeCompare(b.label, "fa");

/**
 * The columns of a board: the view's own columns (in its order, with its labels and WIP limits); else the field's
 * options plus «بدون مقدار»; else (people, units, owners) the values the readable records hold, by name. Counts come
 * from the server's groups summed over lanes. Values the records hold outside the default columns get columns of their
 * own at the end; a view that lists its columns shows only those. The columns of a workflow's status field are its
 * statuses: «بدون مقدار» only while records saved before the workflow are in it (a status is never emptied).
 */
export function boardColumns(opts: {
  field: string;
  fieldDef?: FieldComponent;
  configured?: BoardColumnDef[] | null;
  groups: GroupData[];
  hideEmpty?: boolean;
  /** the workflow's statuses, when the field is its status field */
  statuses?: StatusInfo[] | null;
}): BoardColumn[] {
  const { field, fieldDef, configured, groups } = opts;
  const counts = new Map<string, number>();
  const labels = new Map<string, string>();
  for (const g of groups) {
    const k = keyOf(g.value);
    counts.set(k, (counts.get(k) ?? 0) + g.count);
    if (!labels.has(k) && g.label) labels.set(k, g.label);
  }
  const optionLabel = (value: string | null) =>
    value === null ? NO_VALUE_LABEL
      : field === "$status" ? STATUS_LABELS[value] ?? value
      : fieldDef?.options?.find((o) => o.value === value)?.label ?? labels.get(value) ?? value;

  let base: { value: string | null; label: string; wip?: number | null }[];
  if (configured?.length) base = configured.map((c) => ({ value: c.value ?? null, label: c.label || optionLabel(c.value ?? null), wip: c.wip }));
  else if (field === "$status") base = Object.entries(STATUS_LABELS).map(([value, label]) => ({ value, label }));
  else if (fieldDef?.options?.length && !fieldDef.optionsSource)
    base = [...fieldDef.options.map((o) => ({ value: o.value, label: o.label })), { value: null, label: NO_VALUE_LABEL }];
  else {
    const present = [...counts.keys()].filter((k) => k !== NO_VALUE).map((k) => ({ value: k as string | null, label: labels.get(k) ?? k })).sort(byLabel);
    // an owner is never removed; a person or a unit field may be emptied
    base = field === "$owner" && !counts.has(NO_VALUE) ? present : [...present, { value: null, label: NO_VALUE_LABEL }];
  }
  const column = (b: { value: string | null; label: string; wip?: number | null }, extra: boolean): BoardColumn => {
    const key = keyOf(b.value);
    const count = counts.get(key) ?? 0;
    const wip = typeof b.wip === "number" && b.wip > 0 ? b.wip : null;
    const status = opts.statuses?.find((s) => s.value === b.value);
    return { key, value: b.value, label: b.label, wip, count, over: wip !== null && count > wip, extra, ...(status ? { status } : {}) };
  };
  let columns = base.map((b) => column(b, false));
  if (!configured?.length)
    for (const [k, n] of counts)
      if (n > 0 && !columns.some((c) => c.key === k)) columns.push(column({ value: valueOfKey(k), label: labels.get(k) ?? k }, true));
  if (opts.statuses) columns = columns.filter((c) => c.key !== NO_VALUE || c.count > 0);
  return opts.hideEmpty ? columns.filter((c) => c.count > 0) : columns;
}

/** Swimlanes in the server's order (by value, «بدون مقدار» last), each with its readable records. */
export function boardLanes(groups: GroupData[]): BoardLane[] {
  const lanes = new Map<string, BoardLane>();
  for (const g of groups) {
    const key = keyOf(g.lane ?? null);
    const lane = lanes.get(key) ?? { key, value: g.lane ?? null, label: g.lane == null ? NO_VALUE_LABEL : g.laneLabel || g.lane, count: 0 };
    lane.count += g.count;
    lanes.set(key, lane);
  }
  return [...lanes.values()].sort((a, b) => (a.value === null ? 1 : b.value === null ? -1 : a.label.localeCompare(b.label, "fa")));
}

export interface Cell {
  column: string;
  lane: string;
}

export const sameCell = (a: Cell, b: Cell) => a.column === b.column && a.lane === b.lane;
export const groupCell = (g: GroupData): Cell => ({ column: keyOf(g.value), lane: keyOf(g.lane ?? null) });

/** The cards of a cell (server order), or [] for an empty one. */
export const cellGroup = (groups: GroupData[], cell: Cell) => groups.find((g) => sameCell(groupCell(g), cell));

/** The board's columns and lanes: their fields, and the form's workflow (null without one). */
export interface BoardAxes {
  field: string;
  laneField?: string | null;
  flow?: BoardWorkflowInfo | null;
}

/**
 * The transition a move of a card takes, when its column (or lane) is the workflow's status field: one the card offers
 * to the target status (the server's list for the person; the server decides again — RecordWorkflow.Check). null: the
 * move changes the status along no transition the card offers (or empties it, or to a value that is no status) — the
 * board refuses it. undefined: the move leaves the status as it is, or gives a record saved without a status (one that
 * reads as the initial status) the initial status, which takes no transition.
 */
export function moveTransition(card: LayoutRecord, axes: BoardAxes, from: Cell, to: Cell): TransitionInfo | null | undefined {
  const flow = axes.flow;
  if (!flow) return undefined;
  const [a, b] = flow.field === axes.field ? [from.column, to.column] : flow.field === axes.laneField ? [from.lane, to.lane] : [];
  if (a === undefined || b === undefined || a === b) return undefined;
  const known = (k: string) => k !== NO_VALUE && flow.statuses.some((s) => s.value === k);
  if (!known(b)) return null;
  if (!known(a) && b === flow.initial) return undefined;
  return card.transitions?.find((t) => t.to === b) ?? null;
}

/** Whether a card may be dropped there: not where it is, across lanes only when the lane field can be set, never on a
 * missing owner, a submitted record never back to draft, and with a workflow a status only along a transition the card
 * offers (the server refuses the same moves). Without the card only the moves of every card are decided. */
export function canMove(opts: { field: string; from: Cell; to: Cell; laneMovable: boolean; card?: LayoutRecord; laneField?: string | null; flow?: BoardWorkflowInfo | null }): boolean {
  const { field, from, to } = opts;
  if (sameCell(from, to)) return false;
  if (from.lane !== to.lane && !opts.laneMovable) return false;
  if (field === "$owner" && to.column === NO_VALUE) return false;
  if (field === "$status" && to.column === "draft" && from.column !== "draft") return false;
  if (opts.card && moveTransition(opts.card, opts, from, to) === null) return false;
  return true;
}

/** The PATCH «set» of a move: the column's value (people and units by id; null empties the field) and, across lanes, the lane's. */
export function moveSet(field: string, from: Cell, to: Cell, laneField?: string | null): Record<string, unknown> {
  const set: Record<string, unknown> = {};
  if (from.column !== to.column) set[field] = valueOfKey(to.column);
  if (laneField && from.lane !== to.lane) {
    const v = valueOfKey(to.lane);
    set[laneField] = v === "true" ? true : v === "false" ? false : v;
  }
  return set;
}

/** The nearest column a card may go to on that side of its own (keyboard moves; columns it may not go to are passed
 * over). In a right-to-left page «next» is the column to the left. */
export function neighbour(columns: BoardColumn[], key: string, step: 1 | -1, ok: (c: BoardColumn) => boolean = () => true): BoardColumn | undefined {
  const i = columns.findIndex((c) => c.key === key);
  if (i < 0) return undefined;
  for (let j = i + step; j >= 0 && j < columns.length; j += step) if (ok(columns[j])) return columns[j];
  return undefined;
}

/** The board after a move, before the server answers: the card leaves its cell and goes on top of the target's, counts follow
 * (the cells keep the cards their pages listed: see nextOffset). */
export function moveCard(groups: GroupData[], card: LayoutRecord, from: Cell, to: Cell, target: { label: string; laneLabel?: string | null }): GroupData[] {
  const out = groups.map((g) => ({ ...g, records: g.records.filter((r) => r.id !== card.id) }));
  const source = cellGroup(out, from);
  if (source) source.count = Math.max(0, source.count - 1);
  let dest = cellGroup(out, to);
  if (!dest) {
    dest = { value: valueOfKey(to.column), label: target.label, lane: valueOfKey(to.lane), laneLabel: target.laneLabel ?? null, count: 0, records: [], listed: [] };
    out.push(dest);
  }
  dest.count += 1;
  dest.records = [card, ...dest.records];
  return out;
}

/** The card replaced by the server's answer (new version, values as the person may read them). */
export const replaceCard = (groups: GroupData[], card: LayoutRecord): GroupData[] =>
  groups.map((g) => ({ ...g, records: g.records.map((r) => (r.id === card.id ? card : r)) }));

/** The groups of a server answer as the board keeps them: each cell remembers which cards its pages listed. */
export const fromServer = (groups: GroupData[]): GroupData[] => groups.map((g) => ({ ...g, listed: g.records.map((r) => r.id) }));

/**
 * Where the next page of a cell starts in the server's order: the cards it shows that its own pages listed. A card moved
 * in has a place somewhere in that order, usually past the loaded ones (counting it would skip a record there); a card
 * moved out no longer takes a place. A card a page lists again is shown once (appendCards).
 */
export function nextOffset(g: GroupData | undefined): number {
  if (!g) return 0;
  const listed = new Set(g.listed ?? g.records.map((r) => r.id));
  return g.records.filter((r) => listed.has(r.id)).length;
}

/** Cards appended to a cell (the next page of one column), each card once. */
export function appendCards(groups: GroupData[], cell: Cell, cards: LayoutRecord[]): GroupData[] {
  return groups.map((g) => {
    if (!sameCell(groupCell(g), cell)) return g;
    const have = new Set(g.records.map((r) => r.id));
    return {
      ...g,
      records: [...g.records, ...cards.filter((c) => !have.has(c.id))],
      listed: [...(g.listed ?? g.records.map((r) => r.id)), ...cards.map((c) => c.id)],
    };
  });
}

// ------------------------------------------------------------------------------------------ several cards (bulk changes)

/** A card chosen on the board, and the cell it is in. */
export interface Chosen {
  card: LayoutRecord;
  cell: Cell;
}

/** The chosen cards (by id) as the board shows them now — their versions and cells; cards it does not show are left out. */
export function keepChosen(ids: ReadonlySet<string>, groups: GroupData[]): Map<string, Chosen> {
  const next = new Map<string, Chosen>();
  if (ids.size === 0) return next;
  for (const g of groups) for (const r of g.records) if (ids.has(r.id) && !next.has(r.id)) next.set(r.id, { card: r, cell: groupCell(g) });
  return next;
}

/** The chosen cards a move to a column changes, each in its own lane: not those already there, nor those the column does
 * not take (a submitted record back to draft, a record without an owner, a status no transition of the card leads to). */
export function chosenMoves(chosen: Iterable<Chosen>, field: string, column: string, flow?: BoardWorkflowInfo | null): LayoutRecord[] {
  const out: LayoutRecord[] = [];
  for (const { card, cell } of chosen)
    if (canMove({ field, from: cell, to: { column, lane: cell.lane }, laneMovable: false, card, flow })) out.push(card);
  return out;
}

/** The columns a whole column's cards may move to (in every lane). The cards of a workflow's status go to the statuses
 * the server lists for the person (moves; a column without a status is the initial one's); each record is decided again. */
export function columnTargets(columns: BoardColumn[], field: string, from: string, flow?: BoardWorkflowInfo | null): BoardColumn[] {
  const all = columns.filter((c) => canMove({ field, from: { column: from, lane: NO_VALUE }, to: { column: c.key, lane: NO_VALUE }, laneMovable: false }));
  if (!flow || flow.field !== field) return all;
  const status = flow.statuses.some((s) => s.value === from) ? from : flow.initial ?? "";
  const reach = flow.moves?.[status] ?? [];
  return all.filter((c) => reach.includes(c.key));
}

// ------------------------------------------------------------------------------------------ colours

export const PALETTE = ["#1677ff", "#52c41a", "#fa8c16", "#eb2f96", "#722ed1", "#13c2c2", "#faad14", "#2f54eb", "#a0d911", "#f5222d"];
export const STATUS_COLORS: Record<string, string> = { draft: "#8c8c8c", submitted: "#1677ff", archived: "#722ed1" };

/** The colour of a card or bar by a choice field (its option's place in the palette) or the status; a masked or missing
 * value colours nothing. */
export function colorOf(colorField: string | null | undefined, f: FieldComponent | undefined, r: LayoutRecord): string | undefined {
  if (!colorField) return undefined;
  if (colorField === "$status") return STATUS_COLORS[r.status];
  if (r.masked?.includes(colorField)) return undefined;
  const v = r.data?.[colorField];
  if (v === null || v === undefined || v === "") return undefined;
  const i = f?.options?.findIndex((o) => o.value === String(v)) ?? -1;
  return i >= 0 ? PALETTE[i % PALETTE.length] : undefined;
}
