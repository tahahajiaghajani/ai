// The board (Kanban) layout: columns by a field with counts and WIP limits, swimlanes, cards moved by drag and drop
// (HTML5) or from the keyboard (Alt+← / Alt+→, or the card's «انتقال به» menu). Server: RecordQuery.Grouped, RecordPatch.
import { Fragment, useLayoutEffect, useMemo, useRef, useState, type DragEvent, type KeyboardEvent } from "react";
import { useQuery } from "@tanstack/react-query";
import { Alert, Button, Dropdown, Empty, Spin, Tag, Tooltip } from "antd";
import { MoreOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import type { FieldComponent } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";
import {
  appendCards, boardColumns, boardLanes, canMove, cellGroup, colorOf, fromServer, laneMovable, moveCard, moveSet, neighbour, nextOffset, NO_VALUE,
  replaceCard, valueOfKey, type BoardColumn, type BoardLane, type Cell,
} from "./board";
import { CardBody, useKeepFocus, useMove } from "./shared";
import type { BaseQuery, BoardOptions, GroupData, GroupedList, LayoutRecord } from "./types";

const PAGE = 20;
const cellKey = (c: Cell) => `${c.column}|${c.lane}`;

export function BoardView({ formId, query, options, fields, onOpen }: {
  formId: string;
  query: BaseQuery;
  options: BoardOptions;
  fields: FieldComponent[];
  onOpen: (r: LayoutRecord) => void;
}) {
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
  useLayoutEffect(() => { if (list.data) setGroups(fromServer(list.data.groups)); }, [list.data]);
  const [drag, setDrag] = useState<{ card: LayoutRecord; from: Cell } | null>(null);
  const [over, setOver] = useState<string | null>(null);
  const [loading, setLoading] = useState<string | null>(null);
  const root = useRef<HTMLDivElement>(null);
  const keepFocus = useKeepFocus(root);

  const columns = boardColumns({ field, fieldDef, configured: options.columns, groups, hideEmpty: options.hideEmpty });
  const lanes: BoardLane[] = lane ? boardLanes(groups) : [{ key: NO_VALUE, value: null, label: "", count: list.data?.total ?? 0 }];
  if (lane && lanes.length === 0) lanes.push({ key: NO_VALUE, value: null, label: "", count: 0 });

  /** A move: shown at once, then the server's answer (or the card back where it was). One moved from the keyboard or its
   * menu keeps the focus wherever it is drawn, so the next Alt+arrow moves it on. */
  const doMove = async (card: LayoutRecord, from: Cell, to: Cell, via: "drag" | "key" | "menu" = "drag") => {
    if (!card.editable || !canMove({ field, from, to, laneMovable: acrossLanes })) return;
    const follow = (first = false) => { if (via !== "drag") keepFocus(card.id, first && via === "menu"); };
    const before = groups;
    const column = columns.find((c) => c.key === to.column);
    follow(true);
    setGroups(moveCard(groups, card, from, to, { label: column?.label ?? "", laneLabel: lanes.find((l) => l.key === to.lane)?.label }));
    const o = await move(card, moveSet(field, from, to, lane));
    if (o.kind === "refused") { follow(); setGroups(before); return; }
    // a later move of the card is on its way (its answer shows), or this one was never sent (an earlier one was refused)
    if (o.kind !== "done" || !o.latest) return;
    const r = o.result;
    follow();
    if (r.readable && r.record) setGroups((gs) => replaceCard(gs, r.record!));
    else setGroups((gs) => gs.map((g) => ({ ...g, count: g.records.some((x) => x.id === card.id) ? g.count - 1 : g.count, records: g.records.filter((x) => x.id !== card.id) })));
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
    if (!e.altKey || !card.editable) return;
    // right to left: the next column is on the left
    const step = e.key === "ArrowLeft" ? 1 : e.key === "ArrowRight" ? -1 : 0;
    if (!step) return;
    e.preventDefault();
    const next = neighbour(columns, cell.column, step as 1 | -1);
    if (next) void doMove(card, cell, { column: next.key, lane: cell.lane }, "key");
  };

  const renderCard = (card: LayoutRecord, cell: Cell) => {
    const color = colorOf(options.colorField, options.colorField ? fieldMap.get(options.colorField) : undefined, card);
    const targets = columns.filter((c) => canMove({ field, from: cell, to: { column: c.key, lane: cell.lane }, laneMovable: acrossLanes }));
    return (
      <div key={card.id} data-id={card.id} className={`rv-card${drag?.card.id === card.id ? " rv-dragging" : ""}${card.editable ? " rv-movable" : ""}`}
        style={color ? { borderInlineStartColor: color } : undefined}
        draggable={!!card.editable} tabIndex={0} role="button"
        aria-label={`${card.title ?? card.number ?? ""}${card.editable ? " — با Alt و پیکان‌های چپ و راست جابه‌جا می‌شود" : ""}`}
        onDragStart={(e: DragEvent) => {
          e.dataTransfer.setData("text/plain", card.id);
          e.dataTransfer.effectAllowed = "move";
          setDrag({ card, from: cell });
        }}
        onDragEnd={() => { setDrag(null); setOver(null); }}
        onClick={() => onOpen(card)}
        onKeyDown={(e) => onKey(e, card, cell)}>
        {card.editable && targets.length > 0 && (
          <span className="rv-card-menu" onClick={(e) => e.stopPropagation()}>
            <Dropdown trigger={["click"]} menu={{
              items: [{ key: "to", type: "group", label: "انتقال به", children: targets.map((c) => ({ key: c.key, label: c.label })) }],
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
    const allowed = !!drag && canMove({ field, from: drag.from, to: cell, laneMovable: acrossLanes });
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
          if (d && allowed) void doMove(d.card, d.from, cell);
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
  return (
    <div className="rv-board-scroll" ref={root}>
      <div className="rv-board" style={{ gridTemplateColumns: `repeat(${columns.length}, minmax(240px, 280px))` }}>
        {columns.map((c) => (
          <div key={c.key} className={`rv-col-head${c.over ? " rv-wip-over" : ""}`}>
            <span className="rv-col-title">{c.label}</span>
            <Tooltip title={c.wip ? (c.over ? "بیش از سقف کار در جریان" : "سقف کار در جریان") : "تعداد رکوردها"}>
              <Tag color={c.over ? "red" : undefined} className="num">{faNum(c.count)}{c.wip ? ` / ${faNum(c.wip)}` : ""}</Tag>
            </Tooltip>
          </div>
        ))}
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
  );
}
