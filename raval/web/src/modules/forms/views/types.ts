// Layouts of a records list (server: Modules/Forms/Services/ViewStore.cs, RecordQuery.cs, RecordPatch.cs; docs/spec/WORK.md §A).
import type { Condition } from "@/lib/conditions";
import type { RecordItem } from "../api";
import type { BoardWorkflowInfo, TransitionInfo } from "../workflow/model";

export type LayoutKind = "table" | "board" | "calendar" | "timeline";

export const LAYOUT_LABELS: Record<LayoutKind, string> = { table: "جدول", board: "بورد", calendar: "تقویم", timeline: "زمان‌بندی" };

export interface BoardColumnDef {
  /** null = «بدون مقدار» */
  value: string | null;
  label?: string | null;
  /** work-in-progress limit: more cards turn the column red (the move still works) */
  wip?: number | null;
}

export interface BoardOptions {
  /** select / radio / user / orgUnit field, or $status / $owner */
  field: string;
  columns?: BoardColumnDef[] | null;
  hideEmpty?: boolean;
  swimlane?: string | null;
  cardFields?: string[];
  colorField?: string | null;
}

export interface CalendarOptions {
  /** date / datetime field, or $createdAt / $updatedAt */
  start: string;
  end?: string | null;
  titleField?: string | null;
  colorField?: string | null;
}

export interface TimelineOptions {
  start: string;
  end: string;
  groupBy?: string | null;
  titleField?: string | null;
  colorField?: string | null;
}

/** Options of every layout a view keeps (switching the layout keeps the others). */
export interface LayoutOptions {
  board?: BoardOptions | null;
  calendar?: CalendarOptions | null;
  timeline?: TimelineOptions | null;
}

/** What every layout of the page asks the server: the view, the filter, the search box or the RQL text. */
export interface BaseQuery {
  viewId?: string;
  filter?: Condition | null;
  q?: string;
  /** undefined: the view's own RQL text runs; "" none */
  rql?: string;
  sort?: string;
}

/** A record of a board, calendar or timeline: may the person move it (the server decides again) and, on a form with a
 * workflow, the transitions they may take on it now (a move that changes its status must be one of them). */
export type LayoutRecord = RecordItem & { editable?: boolean; transitions?: TransitionInfo[] };

export interface GroupData {
  value: string | null;
  label: string;
  lane?: string | null;
  laneLabel?: string | null;
  count: number;
  records: LayoutRecord[];
  /** the board's own: ids of the cards the server's pages listed for this cell (cards moved in are not among them) */
  listed?: string[];
}

export interface GroupedList {
  groups: GroupData[];
  total: number;
  field: string;
  lane?: string | null;
  /** cards a cell got at most: the request's limit, or fewer when the cells are many */
  limit: number;
  /** cards one answer holds at most (the rest of a cell loads with its own request) */
  cap?: number;
  offset: number;
  /** the form's workflow (null without one): a column or lane of its status field moves cards by transitions */
  workflow?: BoardWorkflowInfo | null;
}

export interface WindowList {
  items: LayoutRecord[];
  total: number;
  pageSize: number;
}

/** PATCH /forms/{id}/records/{rid}: the record as the person may read it now (or readable: false). */
export interface PatchResult {
  id: string;
  readable: boolean;
  version?: number;
  record?: LayoutRecord;
}
