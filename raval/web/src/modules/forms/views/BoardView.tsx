// The board (Kanban) layout: columns by a field with counts and WIP limits, swimlanes, cards moved by drag and drop
// (HTML5) or from the keyboard (Alt+← / Alt+→, or the card's «انتقال به» menu). Several cards — chosen with their
// checkbox, Ctrl/⌘+click or Space — or a whole column move as one bulk change (the records page follows it). On a form
// with a workflow, columns (or lanes) of its status field are its statuses and a move is a transition: a card goes only
// where a transition it offers leads, and one with a screen or empty required fields shows them first
// (docs/spec/WORK.md §G).
// Server: RecordQuery.Grouped, RecordPatch, BulkOps, RecordWorkflow.
import { Fragment, useLayoutEffect, useMemo, useRef, useState, type DragEvent, type KeyboardEvent, type MouseEvent } from "react";
import { useQuery } from "@tanstack/react-query";
import { Alert, App, Button, Checkbox, Dropdown, Empty, Space, Spin, Tag, Tooltip, theme } from "antd";
import { MoreOutlined, SwapOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import type { FieldComponent } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";
import { can, type FormSummary } from "../api";
import { bulkBody, startBulk, type BulkOp, type BulkSelection } from "../bulk/bulk";
import { BulkMenu } from "../bulk/BulkMenu";
import { CATEGORY_LABELS, colorHex, screenOf, type TransitionInfo } from "../workflow/model";
import { TransitionScreen } from "../workflow/TransitionScreen";
import {
  appendCards, boardColumns, boardLanes, canMove, cellGroup, chosenMoves, colorOf, columnTargets, fromServer, keepChosen, laneMovable, moveCard, moveSet,
  moveTransition, neighbour, nextOffset, NO_VALUE, replaceCard, valueOfKey, type BoardAxes, type BoardColumn, type BoardLane, type Cell,
} from "./board";
import { CardBody, useKeepFocus, useMove } from "./shared";
import type { BaseQuery, BoardOptions, GroupData, GroupedList, LayoutRecord } from "./types";

const PAGE = 20;
const cellKey = (c: Cell) => `${c.column}|${c.lane}`;
type Via = "drag" | "key" | "menu";

/** Bulk changes on the board (the records page gives them): the form's rights and where a started operation goes. */
export interface BoardBulk {
  form: FormSummary;
  onStarted: (op: BulkOp) => void;
}

export function BoardView({ formId, query, options, fields, onOpen, bulk }: {
  formId: string;
  query: BaseQuery;
  options: BoardOptions;
  fields: FieldComponent[];
  onOpen: (r: LayoutRecord) => void;
  bulk?: BoardBulk;
}) {
  const { token } = theme.useToken();
  const fieldMap = useMemo(() => new Map(fields.map((f) => [f.key, f])), [fields]);
  const field = options.field;
  const lane = options.swimlane || null;
  const fieldDef = fieldMap.get(field);
  const laneDef = lane ? fieldMap.get(lane) : undefined;
  const acrossLanes = laneMovable(lane, laneDef);
  const move = useMove(formId);

  const list = useQuery({
    queryKey: ["records", formId, "board", query, field, lane],
    queryFn: () => api.post<GroupedList>(`/forms/${formId}/records/query`, { ...query, group: { field, lane, limit: PAGE } }),
    placeholderData: (prev) => prev,
  });
  // the board as shown: the server's groups, the next pages of columns and moves not yet answered
  const [groups, setGroups] = useState<GroupData[]>([]);
  // cards chosen for a bulk change (ids; the board says where they are now), kept while the board shows them
  const [chosenIds, setChosenIds] = useState<Set<string>>(() => new Set());
  useLayoutEffect(() => {
    if (!list.data) return;
    const next = fromServer(list.data.groups);
    setGroups(next);
    setChosenIds((ids) => (ids.size ? new Set(keepChosen(ids, next).keys()) : ids));
  }, [list.data]);
  const [drag, setDrag] = useState<{ card: LayoutRecord; from: Cell } | null>(null);
  const [over, setOver] = useState<string | null>(null);
  const [loading, setLoading] = useState<string | null>(null);
  // a move whose transition shows a screen (its fields, the required ones the card leaves empty) before it is made
  const [asking, setAsking] = useState<{ card: LayoutRecord; from: Cell; to: Cell; via: Via; t: TransitionInfo; fields: FieldComponent[] } | null>(null);
  const root = useRef<HTMLDivElement>(null);
  const keepFocus = useKeepFocus(root);
  const { message, modal } = App.useApp();

  // the form's workflow: a move along its status field (the columns or the lanes) is a transition
  const flow = list.data?.workflow ?? null;
  const axes: BoardAxes = { field, laneField: lane, flow };
  const flowColumns = flow?.field === field;
  const may = (card: LayoutRecord, from: Cell, to: Cell) => canMove({ field, from, to, laneMovable: acrossLanes, card, laneField: lane, flow });
  const columns = boardColumns({ field, fieldDef, configured: options.columns, groups, hideEmpty: options.hideEmpty, statuses: flowColumns ? flow.statuses : null });
  const lanes: BoardLane[] = lane ? boardLanes(groups) : [{ key: NO_VALUE, value: null, label: "", count: list.data?.total ?? 0 }];
  if (lane && lanes.length === 0) lanes.push({ key: NO_VALUE, value: null, label: "", count: 0 });

  /** A move: shown at once, then the server's answer (or the card back where it was). One moved from the keyboard or its
   * menu keeps the focus wherever it is drawn, so the next Alt+arrow moves it on. A transition with a screen, or whose
   * required fields the card leaves empty, shows them first; their values go with the move (extra). */
  const doMove = async (card: LayoutRecord, from: Cell, to: Cell, via: Via = "drag", extra?: Record<string, unknown>) => {
    if (!card.editable || !may(card, from, to)) return;
    const t = moveTransition(card, axes, from, to);
    if (t && !extra) {
      const fields = screenOf(t, card.data, (k) => fieldMap.get(k));
      if (fields.length) { setAsking({ card, from, to, via, t, fields }); return; }
    }
    const follow = (first = false) => { if (via !== "drag") keepFocus(card.id, first && via === "menu"); };
    const before = groups;
    const column = columns.find((c) => c.key === to.column);
    // a card whose status changes offers its next transitions once the server has answered
    const restatus = !!flow && ((flowColumns && from.column !== to.column) || (flow.field === lane && from.lane !== to.lane));
    follow(true);
    setGroups(moveCard(groups, restatus ? { ...card, transitions: [] } : card, from, to,
      { label: column?.label ?? "", laneLabel: lanes.find((l) => l.key === to.lane)?.label }));
    const o = await move(card, { ...extra, ...moveSet(field, from, to, lane) });
    if (o.kind === "refused") { follow(); setGroups(before); return; }
    // a later move of the card is on its way (its answer shows), or this one was never sent (an earlier one was refused)
    if (o.kind !== "done" || !o.latest) return;
    const r = o.result;
    follow();
    if (r.readable && r.record) setGroups((gs) => replaceCard(gs, r.record!));
    else setGroups((gs) => gs.map((g) => ({ ...g, count: g.records.some((x) => x.id === card.id) ? g.count - 1 : g.count, records: g.records.filter((x) => x.id !== card.id) })));
  };

  // ------------------------------------------------------------------ several cards at once (bulk changes)
  const chosen = keepChosen(chosenIds, groups);
  const mayMove = !!bulk && can(bulk.form, field === "$owner" ? "manage_lists" : "edit");
  const toggle = (card: LayoutRecord) => setChosenIds((ids) => {
    const next = new Set(ids);
    if (!next.delete(card.id)) next.add(card.id);
    return next;
  });
  const clearChosen = () => setChosenIds(new Set());
  const started = (op: BulkOp) => { clearChosen(); bulk?.onStarted(op); };
  /** The transition's screen is filled: the move is made with its values (the card as the board shows it now). */
  const submitAsked = async (values: Record<string, unknown>) => {
    const a = asking;
    setAsking(null);
    const now = a && cellGroup(groups, a.from)?.records.find((r) => r.id === a.card.id);
    if (a && now) await doMove(now, a.from, a.to, a.via, values);
    return null;
  };

  /** The chosen cards to a column, each in its own lane, as one bulk change (cards already there stay as they are, and
   * with a workflow those no transition takes there). */
  const moveChosen = async (column: string) => {
    const cards = chosenMoves(chosen.values(), field, column, flow);
    if (cards.length === 0) { message.info("کارت‌های انتخاب‌شده در همین ستون‌اند یا به آن منتقل نمی‌شوند."); return; }
    try {
      started(await startBulk(formId, bulkBody({ kind: "ids", records: cards.map((c) => ({ id: c.id, version: c.version })) }, "set",
        { set: { [field]: valueOfKey(column) } })));
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  /** Every card of a column (all its pages, every lane: the board's own query) to another column. */
  const moveColumn = (from: BoardColumn, to: BoardColumn) => {
    modal.confirm({
      title: `همهٔ کارت‌های «${from.label}» به «${to.label}» منتقل شوند؟`,
      content: `${faNum(from.count)} رکورد، هر کدام جداگانه با بررسی دسترسی و قواعد فرم${flowColumns ? " و گذارهای گردش کار آن" : ""}.`,
      okText: "انتقال",
      cancelText: "انصراف",
      onOk: async () => {
        try {
          const selection: BulkSelection = { kind: "query", query: { ...query, group: { field, values: [from.value] } }, count: from.count };
          bulk?.onStarted(await startBulk(formId, bulkBody(selection, "set", { set: { [field]: to.value } })));
        } catch (e) {
          message.error(errorMessage(e));
        }
      },
    });
  };

  /** The next page of a cell, from where the cell's own pages left off in the server's order. */
  const loadMore = async (cell: Cell, offset: number) => {
    setLoading(cellKey(cell));
    try {
      const r = await api.post<GroupedList>(`/forms/${formId}/records/query`, {
        ...query,
        group: { field, lane, limit: PAGE, offset, values: [valueOfKey(cell.column)], lanes: lane ? [valueOfKey(cell.lane)] : undefined },
      });
      if (r.groups[0]) setGroups((gs) => appendCards(gs, cell, r.groups[0].records));
    } finally {
      setLoading(null);
    }
  };

  if (list.error) return <Alert type="error" showIcon title={errorMessage(list.error)} />;
  if (!list.data) return <div className="rv-loading"><Spin /></div>;

  const onKey = (e: KeyboardEvent, card: LayoutRecord, cell: Cell) => {
    if (e.target !== e.currentTarget) return; // keys of the card's menu button are its own
    if (e.key === "Enter") { onOpen(card); return; }
    if (bulk && e.key === " ") { e.preventDefault(); toggle(card); return; }
    if (bulk && e.key === "Escape" && chosenIds.size) { clearChosen(); return; }
    if (!e.altKey || !card.editable) return;
    // right to left: the next column is on the left
    const step = e.key === "ArrowLeft" ? 1 : e.key === "ArrowRight" ? -1 : 0;
    if (!step) return;
    e.preventDefault();
    const next = neighbour(columns, cell.column, step as 1 | -1, (c) => may(card, cell, { column: c.key, lane: cell.lane }));
    if (next) void doMove(card, cell, { column: next.key, lane: cell.lane }, "key");
  };

  const renderCard = (card: LayoutRecord, cell: Cell) => {
    const color = colorOf(options.colorField, options.colorField ? fieldMap.get(options.colorField) : undefined, card);
    const targets = columns.filter((c) => may(card, cell, { column: c.key, lane: cell.lane }));
    // a move along the workflow is named by its transition
    const targetLabel = (c: BoardColumn) => {
      const t = moveTransition(card, axes, cell, { column: c.key, lane: cell.lane });
      return t && t.label !== c.label ? `${c.label} («${t.label}»)` : c.label;
    };
    const isChosen = chosenIds.has(card.id);
    return (
      <div key={card.id} data-id={card.id}
        className={`rv-card${drag?.card.id === card.id ? " rv-dragging" : ""}${card.editable ? " rv-movable" : ""}${bulk ? " rv-selectable" : ""}${isChosen ? " rv-chosen" : ""}`}
        style={color ? { borderInlineStartColor: color } : undefined}
        draggable={!!card.editable} tabIndex={0} role="button"
        aria-label={`${card.title ?? card.number ?? ""}${card.editable ? " — با Alt و پیکان‌های چپ و راست جابه‌جا می‌شود" : ""}${bulk ? " — با فاصله انتخاب می‌شود" : ""}`}
        onDragStart={(e: DragEvent) => {
          e.dataTransfer.setData("text/plain", card.id);
          e.dataTransfer.effectAllowed = "move";
          setDrag({ card, from: cell });
        }}
        onDragEnd={() => { setDrag(null); setOver(null); }}
        onClick={(e: MouseEvent) => { if (bulk && (e.ctrlKey || e.metaKey)) toggle(card); else onOpen(card); }}
        onKeyDown={(e) => onKey(e, card, cell)}>
        {bulk && (
          <span className="rv-card-check" onClick={(e) => e.stopPropagation()}>
            <Checkbox checked={isChosen} onChange={() => toggle(card)} aria-label={`انتخاب «${card.title ?? card.number ?? ""}»`} />
          </span>
        )}
        {card.editable && targets.length > 0 && (
          <span className="rv-card-menu" onClick={(e) => e.stopPropagation()}>
            <Dropdown trigger={["click"]} menu={{
              items: [{ key: "to", type: "group", label: "انتقال به", children: targets.map((c) => ({ key: c.key, label: targetLabel(c) })) }],
              onClick: ({ key }) => void doMove(card, cell, { column: key, lane: cell.lane }, "menu"),
            }}>
              <Button size="small" type="text" icon={<MoreOutlined />} aria-label="انتقال به ستون دیگر" />
            </Dropdown>
          </span>
        )}
        <CardBody record={card} cardFields={options.cardFields} fields={fieldMap} />
      </div>
    );
  };

  const renderCell = (column: BoardColumn, l: BoardLane) => {
    const cell: Cell = { column: column.key, lane: l.key };
    const key = cellKey(cell);
    const group = cellGroup(groups, cell);
    const cards = group?.records ?? [];
    const allowed = !!drag && may(drag.card, drag.from, cell);
    return (
      <div key={key} className={`rv-cell${column.over ? " rv-wip-over" : ""}${over === key ? " rv-drop" : ""}${drag && !allowed ? " rv-nodrop" : ""}`}
        onDragOver={(e) => {
          if (!allowed) return;
          e.preventDefault();
          e.dataTransfer.dropEffect = "move";
          if (over !== key) setOver(key);
        }}
        onDragLeave={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setOver((o) => (o === key ? null : o)); }}
        onDrop={(e) => {
          e.preventDefault();
          const d = drag;
          setDrag(null);
          setOver(null);
          if (!d || !allowed) return;
          // a chosen card takes the other chosen cards along (each to the column, in its own lane)
          if (mayMove && chosenIds.has(d.card.id) && chosen.size > 1) void moveChosen(cell.column);
          else void doMove(d.card, d.from, cell);
        }}>
        {cards.map((c) => renderCard(c, cell))}
        {group && cards.length < group.count && (
          <Button block size="small" type="dashed" loading={loading === key} onClick={() => loadMore(cell, nextOffset(group))}>
            {faNum(group.count - cards.length)} کارت دیگر
          </Button>
        )}
      </div>
    );
  };

  if (columns.length === 0) return <Empty description="ستونی برای نشان دادن نیست." />;
  const selection: BulkSelection = { kind: "ids", records: [...chosen.values()].map(({ card }) => ({ id: card.id, version: card.version })) };
  return (
    <>
    {bulk && chosen.size > 0 && (
      <Alert type="info" style={{ marginBottom: 8 }}
        title={<Space wrap><span>{faNum(chosen.size)} کارت انتخاب شده است.</span><Button type="link" size="small" onClick={clearChosen}>لغو انتخاب</Button></Space>}
        action={<BulkMenu form={bulk.form} fields={fields} selection={selection} query={query} onStarted={started}
          extra={mayMove ? [{ key: "move", type: "group", label: "انتقال به", children: columns
            // with a workflow: the statuses a transition of some chosen card leads to
            .filter((c) => !flowColumns || chosenMoves(chosen.values(), field, c.key, flow).length > 0)
            .map((c) => ({ key: `move:${c.key}`, icon: <SwapOutlined />, label: c.label, onClick: () => void moveChosen(c.key) })) }] : undefined} />} />
    )}
    <div className={`rv-board-scroll${chosen.size ? " rv-choosing" : ""}`} ref={root}>
      <div className="rv-board" style={{ gridTemplateColumns: `repeat(${columns.length}, minmax(240px, 280px))` }}>
        {columns.map((c) => {
          const to = mayMove && c.count > 0 ? columnTargets(columns, field, c.key, flow) : [];
          return (
            <div key={c.key} className={`rv-col-head${c.over ? " rv-wip-over" : ""}${c.status ? " rv-col-status" : ""}`}
              style={c.status ? { borderBlockStartColor: colorHex(c.status.color) } : undefined}>
              {c.status
                ? <Tooltip title={CATEGORY_LABELS[c.status.category]}><span className="rv-col-title">{c.label}</span></Tooltip>
                : <span className="rv-col-title">{c.label}</span>}
              {/* as tall as the small «…» button, which a column with nowhere to move its cards has not: the heads line up */}
              <span className="rv-col-tools" style={{ minHeight: token.controlHeightSM }}>
                <Tooltip title={c.wip ? (c.over ? "بیش از سقف کار در جریان" : "سقف کار در جریان") : "تعداد رکوردها"}>
                  <Tag color={c.over ? "red" : undefined} className="num">{faNum(c.count)}{c.wip ? ` / ${faNum(c.wip)}` : ""}</Tag>
                </Tooltip>
                {to.length > 0 && (
                  <Dropdown trigger={["click"]} menu={{
                    items: [{ key: "all", type: "group", label: "انتقال همهٔ کارت‌ها به", children: to.map((t) => ({ key: t.key, label: t.label, onClick: () => moveColumn(c, t) })) }],
                  }}>
                    <Button size="small" type="text" icon={<MoreOutlined />} aria-label={`انتقال همهٔ کارت‌های «${c.label}»`} />
                  </Dropdown>
                )}
              </span>
            </div>
          );
        })}
        {lanes.map((l) => (
          <Fragment key={l.key}>
            {lane && (
              <div className="rv-lane-head" style={{ gridColumn: "1 / -1" }}>
                {l.label} <span className="muted num">({faNum(l.count)})</span>
              </div>
            )}
            {columns.map((c) => renderCell(c, l))}
          </Fragment>
        ))}
      </div>
    </div>
    <TransitionScreen open={!!asking} title={asking?.t.label ?? ""} fields={asking?.fields ?? []} required={asking?.t.require ?? []}
      initial={asking?.card.data ?? {}} formId={formId} version={asking?.card.formVersion} onCancel={() => setAsking(null)} onSubmit={submitAsked} />
    </>
  );
}
