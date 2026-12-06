// The timeline layout: a Gantt-like strip over Jalali weeks and months (zoom week / month / season), rows grouped by a
// field, a line at now (Tehran time); bars are dragged whole or by an end (pointer events), or moved from the keyboard
// (Alt + ← / →: a day; with Shift, the end only). Server: RecordQuery.Windowed, RecordPatch.
import { Fragment, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import { useQuery } from "@tanstack/react-query";
import { Alert, Button, Empty, Segmented, Space, Spin, Typography } from "antd";
import { LeftOutlined, RightOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import type { FieldComponent } from "@/components/forms/schema";
import { faDigits, faNum } from "@/lib/persian";
import { colorOf, NO_VALUE_LABEL } from "./board";
import { diffDays, jalaliOf, monthTitle, todayIso, weekGrid, weekTitle } from "./dates";
import { dateValue, fieldText, movableDate, recordTitle, shiftSet, spanOf } from "./records";
import { labelOf, useMove } from "./shared";
import { barSpan, DAY_WIDTH, dragDays, dragResult, headerRows, shiftAnchor, timelineRange, todayOffset, ZOOM_LABELS, type Zoom } from "./timeline";
import type { BaseQuery, LayoutRecord, TimelineOptions, WindowList } from "./types";

const SEASONS = ["بهار", "تابستان", "پاییز", "زمستان"];
type Mode = "move" | "start" | "end";

export function TimelineView({ formId, query, options, fields, onOpen }: {
  formId: string;
  query: BaseQuery;
  options: TimelineOptions;
  fields: FieldComponent[];
  onOpen: (r: LayoutRecord) => void;
}) {
  const fieldMap = useMemo(() => new Map(fields.map((f) => [f.key, f])), [fields]);
  const { start, end, groupBy } = options;
  const [zoom, setZoom] = useState<Zoom>("month");
  const [anchor, setAnchor] = useState(() => todayIso());
  const range = timelineRange(zoom, anchor);
  const dw = DAY_WIDTH[zoom];
  const width = range.days * dw;
  const move = useMove(formId);

  const list = useQuery({
    queryKey: ["records", formId, "timeline", query, start, end, range.from, range.to],
    queryFn: () => api.post<WindowList>(`/forms/${formId}/records/query`, { ...query, window: { field: start, end, from: range.from, to: range.to }, pageSize: 1000 }),
    placeholderData: (prev) => prev,
  });
  const [items, setItems] = useState<LayoutRecord[]>([]);
  useLayoutEffect(() => { if (list.data) setItems(list.data.items); }, [list.data]);

  // rows grouped by a field (its values as the person reads them), «بدون مقدار» last
  const sections = useMemo(() => {
    if (!groupBy) return [{ key: "", label: "", records: items }];
    const map = new Map<string, LayoutRecord[]>();
    for (const r of items) {
      const label = fieldText(groupBy, r, fieldMap);
      map.set(label, [...(map.get(label) ?? []), r]);
    }
    return [...map.entries()]
      .map(([label, records]) => ({ key: label, label: label || NO_VALUE_LABEL, records }))
      .sort((a, b) => (!a.key ? 1 : !b.key ? -1 : a.label.localeCompare(b.label, "fa")));
  }, [items, groupBy, fieldMap]);

  const [drag, setDrag] = useState<{ id: string; mode: Mode; x: number; days: number; moved: boolean } | null>(null);
  const swallowClick = useRef(false);
  const can = (r: LayoutRecord) => {
    const s = !!r.editable && movableDate(start, r);
    const e = !!r.editable && movableDate(end, r);
    return { start: s, end: e, move: s && (e || !dateValue(r, end)) };
  };

  const commit = async (r: LayoutRecord, mode: Mode, days: number) => {
    const span = spanOf(r, start, end, fieldMap);
    if (!span || !days) return;
    const next = dragResult(mode, span.start, span.end, days);
    const hasEnd = !!dateValue(r, end);
    const set = shiftSet(r, start, end, diffDays(span.start, next.start), hasEnd || mode === "end" ? diffDays(span.end, next.end) : 0, fieldMap);
    if (Object.keys(set).length === 0) return;
    const before = items;
    setItems(items.map((x) => (x.id === r.id ? { ...x, data: { ...x.data, ...set } } : x)));
    const o = await move(r, set);
    if (o.kind === "refused") { setItems(before); return; }
    // a later move of the bar is on its way (its answer shows), or this one was never sent (an earlier one was refused)
    if (o.kind !== "done" || !o.latest) return;
    const res = o.result;
    if (res.readable && res.record) setItems((xs) => xs.map((x) => (x.id === r.id ? res.record! : x)));
    else setItems((xs) => xs.filter((x) => x.id !== r.id));
  };

  const onPointerDown = (e: PointerEvent<HTMLDivElement>, r: LayoutRecord) => {
    swallowClick.current = false;
    if (e.button !== 0) return;
    const mode = ((e.target as HTMLElement).dataset.handle as Mode | undefined) ?? "move";
    if (!can(r)[mode]) return;
    e.preventDefault();
    e.currentTarget.setPointerCapture(e.pointerId);
    setDrag({ id: r.id, mode, x: e.clientX, days: 0, moved: false });
  };
  const onPointerMove = (e: PointerEvent<HTMLDivElement>, r: LayoutRecord) => {
    if (!drag || drag.id !== r.id) return;
    const dx = e.clientX - drag.x;
    const days = dragDays(dx, dw);
    if (days !== drag.days || (!drag.moved && Math.abs(dx) > 4)) setDrag({ ...drag, days, moved: drag.moved || Math.abs(dx) > 4 });
  };
  const onPointerUp = (r: LayoutRecord) => {
    if (!drag || drag.id !== r.id) return;
    const d = drag;
    setDrag(null);
    if (!d.moved) return;
    swallowClick.current = true;
    void commit(r, d.mode, d.days);
  };
  const onKey = (e: KeyboardEvent, r: LayoutRecord) => {
    if (e.key === "Enter") { onOpen(r); return; }
    if (!e.altKey) return;
    // right to left: later is to the left
    const days = e.key === "ArrowLeft" ? 1 : e.key === "ArrowRight" ? -1 : 0;
    const mode: Mode = e.shiftKey ? "end" : "move";
    if (!days || !can(r)[mode]) return;
    e.preventDefault();
    void commit(r, mode, days);
  };

  const now = todayOffset(range);
  const todayLine = now === null ? null : <div className="rv-tl-today" style={{ insetInlineStart: now * dw }} />;
  const j = jalaliOf(range.from);
  const title = zoom === "week" ? weekTitle(weekGrid(range.from)) : zoom === "month" ? monthTitle(j.jy, j.jm) : `${SEASONS[Math.floor((j.jm - 1) / 3)]} ${faDigits(j.jy)}`;
  const strip = { width, backgroundSize: `${dw}px 100%` };

  const bar = (r: LayoutRecord) => {
    const span = spanOf(r, start, end, fieldMap);
    if (!span) return null;
    const shown = drag?.id === r.id ? dragResult(drag.mode, span.start, span.end, drag.days) : span;
    const b = barSpan(shown.start, shown.end, range);
    if (!b) return null;
    const c = can(r);
    const color = colorOf(options.colorField, options.colorField ? fieldMap.get(options.colorField) : undefined, r);
    const name = recordTitle(r, options.titleField, fieldMap);
    return (
      <div className={`rv-bar${c.move ? " rv-movable" : ""}${drag?.id === r.id ? " rv-dragging" : ""}`}
        style={{ insetInlineStart: b.offset * dw + 1, width: Math.max(b.length * dw - 2, 6), ...(color ? { background: color } : {}) }}
        tabIndex={0} role="button" title={name}
        aria-label={`${name}${c.move ? " — با Alt و پیکان‌ها جابه‌جا می‌شود (با Shift فقط پایان)" : ""}`}
        onPointerDown={(e) => onPointerDown(e, r)}
        onPointerMove={(e) => onPointerMove(e, r)}
        onPointerUp={() => onPointerUp(r)}
        onPointerCancel={() => setDrag(null)}
        onClick={() => { if (swallowClick.current) { swallowClick.current = false; return; } onOpen(r); }}
        onKeyDown={(e) => onKey(e, r)}>
        {c.start && !b.clippedStart && <span className="rv-bar-handle rv-bar-start" data-handle="start" aria-hidden />}
        <span className="rv-bar-text">{name}</span>
        {c.end && !b.clippedEnd && <span className="rv-bar-handle rv-bar-end" data-handle="end" aria-hidden />}
      </div>
    );
  };

  return (
    <div className="rv-timeline">
      <div className="rv-toolbar">
        <Space wrap>
          <Button onClick={() => setAnchor(todayIso())}>امروز</Button>
          <Button icon={<RightOutlined />} aria-label="بازهٔ قبل" onClick={() => setAnchor(shiftAnchor(zoom, anchor, -1))} />
          <Button icon={<LeftOutlined />} aria-label="بازهٔ بعد" onClick={() => setAnchor(shiftAnchor(zoom, anchor, 1))} />
          <Typography.Text strong>{title}</Typography.Text>
          {list.isFetching && <Spin size="small" />}
        </Space>
        <Segmented value={zoom} onChange={(v) => setZoom(v as Zoom)} options={(["week", "month", "quarter"] as Zoom[]).map((z) => ({ value: z, label: ZOOM_LABELS[z] }))} />
      </div>
      {list.error && <Alert type="error" showIcon title={errorMessage(list.error)} style={{ marginBottom: 8 }} />}
      {list.data && list.data.total > list.data.items.length && (
        <Alert type="info" showIcon style={{ marginBottom: 8 }}
          title={`${faNum(list.data.items.length)} رکورد از ${faNum(list.data.total)} رکورد این بازه نشان داده شده است؛ با فیلتر محدودتر کنید.`} />
      )}
      <div className="rv-tl-scroll">
        <div className="rv-tl">
          {headerRows(zoom, range).map((row, i) => (
            <div key={i} className="rv-tl-row rv-tl-scale">
              <div className="rv-tl-label rv-tl-corner">{i === 0 ? labelOf(start, fieldMap) + (end ? " تا " + labelOf(end, fieldMap) : "") : ""}</div>
              <div className="rv-tl-strip" style={{ width }}>
                {row.map((s) => (
                  <div key={s.key} className="rv-tl-seg num" style={{ insetInlineStart: s.start * dw, width: s.span * dw }} title={s.label}>{s.label}</div>
                ))}
                {i === 1 && todayLine}
              </div>
            </div>
          ))}
          {items.length === 0 && !list.isFetching && <Empty className="rv-tl-empty" description="رکوردی در این بازه نیست." />}
          {sections.map((sec) => (
            <Fragment key={sec.key}>
              {groupBy && (
                <div className="rv-tl-row rv-tl-section">
                  <div className="rv-tl-label">{sec.label} <span className="muted num">({faNum(sec.records.length)})</span></div>
                  <div className="rv-tl-strip" style={{ width }}>{todayLine}</div>
                </div>
              )}
              {sec.records.map((r) => (
                <div key={r.id} className="rv-tl-row">
                  <div className="rv-tl-label rv-tl-name" onClick={() => onOpen(r)} title={recordTitle(r, options.titleField, fieldMap)}>
                    {recordTitle(r, options.titleField, fieldMap)}
                    {r.number && <bdi dir="ltr" className="muted num"> {r.number}</bdi>}
                  </div>
                  <div className="rv-tl-strip rv-tl-days" style={strip}>
                    {todayLine}
                    {bar(r)}
                  </div>
                </div>
              ))}
            </Fragment>
          ))}
        </div>
      </div>
    </div>
  );
}
