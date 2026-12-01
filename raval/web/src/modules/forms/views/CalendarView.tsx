// The calendar layout: Jalali month and week grids (Saturday first, Tehran time) with records on the days they cover;
// a record moves to another day by drag and drop, or from the keyboard (Alt + arrows: a day, or a week up and down).
// Server: RecordQuery.Windowed (the window of the grid), RecordPatch.
import { useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { useQuery } from "@tanstack/react-query";
import { Alert, Button, Popover, Segmented, Space, Spin, Typography } from "antd";
import { LeftOutlined, RightOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import type { FieldComponent } from "@/components/forms/schema";
import { MONTHS } from "@/lib/jalali";
import { faDigits, faNum } from "@/lib/persian";
import { colorOf } from "./board";
import {
  addDays, addMonths, dayTitle, diffDays, isoOfJalali, jalaliOf, monthGrid, monthTitle, tehranMinutes, todayIso, weekGrid, weekTitle, WEEKDAYS,
  type GridDay,
} from "./dates";
import { dateKind, dateValue, movableDate, placeOnDays, recordTitle, shiftSet, spanOf, type Span } from "./records";
import { useKeepFocus, useMove } from "./shared";
import type { BaseQuery, CalendarOptions, LayoutRecord, WindowList } from "./types";

type Mode = "month" | "week";
const IN_A_DAY = 3;
/** Alt + arrow: a day (right to left, the next day is on the left) or a week (a row down). */
const KEY_DAYS: Record<string, number> = { ArrowLeft: 1, ArrowRight: -1, ArrowDown: 7, ArrowUp: -7 };

const timeText = (value: string | null) => {
  if (!value) return "";
  const m = tehranMinutes(value);
  return faDigits(`${String(Math.floor(m / 60)).padStart(2, "0")}:${String(m % 60).padStart(2, "0")}`);
};

export function CalendarView({ formId, query, options, fields, onOpen }: {
  formId: string;
  query: BaseQuery;
  options: CalendarOptions;
  fields: FieldComponent[];
  onOpen: (r: LayoutRecord) => void;
}) {
  const fieldMap = useMemo(() => new Map(fields.map((f) => [f.key, f])), [fields]);
  const { start, end } = options;
  const [mode, setMode] = useState<Mode>("month");
  const [anchor, setAnchor] = useState(() => todayIso());
  const today = todayIso();
  const j = jalaliOf(anchor);
  const weeks: GridDay[][] = mode === "month" ? monthGrid(j.jy, j.jm, today) : [weekGrid(anchor, today)];
  const from = weeks[0][0].iso;
  const to = weeks[weeks.length - 1][6].iso;
  const move = useMove(formId);

  const list = useQuery({
    queryKey: ["records", formId, "calendar", query, start, end ?? null, from, to],
    queryFn: () => api.post<WindowList>(`/forms/${formId}/records/query`, { ...query, window: { field: start, end: end || undefined, from, to }, pageSize: 500 }),
    placeholderData: (prev) => prev,
  });
  const [items, setItems] = useState<LayoutRecord[]>([]);
  useLayoutEffect(() => { if (list.data) setItems(list.data.items); }, [list.data]);
  const byDay = useMemo(() => {
    const placed = items.map((record) => ({ record, span: spanOf(record, start, end, fieldMap) })).filter((x): x is { record: LayoutRecord; span: Span } => !!x.span);
    return placeOnDays(placed, from, to);
  }, [items, start, end, fieldMap, from, to]);

  const [drag, setDrag] = useState<{ record: LayoutRecord; day: string } | null>(null);
  const [over, setOver] = useState<string | null>(null);
  const movable = (r: LayoutRecord) => !!r.editable && movableDate(start, r);
  const root = useRef<HTMLDivElement>(null);
  const keepFocus = useKeepFocus(root);

  /** A record moved by whole days: its start, and its end with it. One moved from the keyboard keeps the focus on the day
   * it is drawn on now, so the next Alt+arrow moves it on. */
  const doMove = async (r: LayoutRecord, days: number, fromKeyboard = false) => {
    if (!days || !movable(r)) return;
    const set = shiftSet(r, start, end, days, days, fieldMap);
    if (Object.keys(set).length === 0) return;
    const follow = () => { if (fromKeyboard) keepFocus(r.id); };
    const before = items;
    follow();
    setItems(items.map((x) => (x.id === r.id ? { ...x, data: { ...x.data, ...set } } : x)));
    const o = await move(r, set);
    if (o.kind === "refused") { follow(); setItems(before); return; }
    // a later move of the record is on its way (its answer shows), or this one was never sent (an earlier one was refused)
    if (o.kind !== "done" || !o.latest) return;
    const res = o.result;
    follow();
    if (res.readable && res.record) setItems((xs) => xs.map((x) => (x.id === r.id ? res.record! : x)));
    else setItems((xs) => xs.filter((x) => x.id !== r.id));
  };

  const step = (n: 1 | -1) => {
    if (mode === "week") return setAnchor(addDays(anchor, 7 * n));
    const m = addMonths(j.jy, j.jm, n);
    setAnchor(isoOfJalali(m.jy, m.jm, 1));
  };

  const onKey = (e: KeyboardEvent, r: LayoutRecord) => {
    if (e.key === "Enter") { onOpen(r); return; }
    if (!e.altKey || !movable(r)) return;
    const days = KEY_DAYS[e.key];
    if (!days) return;
    e.preventDefault();
    void doMove(r, days, true);
  };

  const chip = (r: LayoutRecord, day: string) => {
    const color = colorOf(options.colorField, options.colorField ? fieldMap.get(options.colorField) : undefined, r);
    const time = mode === "week" && dateKind(start, fieldMap.get(start)) === "datetime" ? timeText(dateValue(r, start)) : "";
    const title = recordTitle(r, options.titleField, fieldMap);
    return (
      <div key={r.id} data-id={r.id} className={`rv-event${movable(r) ? " rv-movable" : ""}${drag?.record.id === r.id ? " rv-dragging" : ""}`}
        style={color ? { borderInlineStartColor: color } : undefined} title={title}
        draggable={movable(r)} tabIndex={0} role="button"
        aria-label={`${title}${movable(r) ? " — با Alt و پیکان‌ها جابه‌جا می‌شود" : ""}`}
        onDragStart={(e) => { e.dataTransfer.setData("text/plain", r.id); e.dataTransfer.effectAllowed = "move"; setDrag({ record: r, day }); }}
        onDragEnd={() => { setDrag(null); setOver(null); }}
        onClick={() => onOpen(r)}
        onKeyDown={(e) => onKey(e, r)}>
        {time && <span className="num">{time} </span>}{title}
      </div>
    );
  };

  const dayCell = (d: GridDay) => {
    const all = byDay.get(d.iso) ?? [];
    const shown = mode === "month" ? all.slice(0, IN_A_DAY) : all;
    const rest = all.length - shown.length;
    return (
      <div key={d.iso} className={`rv-day${mode === "week" ? " rv-day-week" : ""}${d.inMonth ? "" : " rv-out"}${d.today ? " rv-today" : ""}${d.weekday === 6 ? " rv-friday" : ""}${over === d.iso ? " rv-drop" : ""}`}
        onDragOver={(e) => {
          if (!drag) return;
          e.preventDefault();
          e.dataTransfer.dropEffect = "move";
          if (over !== d.iso) setOver(d.iso);
        }}
        onDragLeave={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setOver((o) => (o === d.iso ? null : o)); }}
        onDrop={(e) => {
          e.preventDefault();
          const g = drag;
          setDrag(null);
          setOver(null);
          if (g) void doMove(g.record, diffDays(g.day, d.iso));
        }}>
        <div className="rv-day-num num">{mode === "week" ? dayTitle(d.iso) : faDigits(d.jd)}{mode === "month" && d.jd === 1 ? ` ${MONTHS[d.jm - 1]}` : ""}</div>
        {shown.map((r) => chip(r, d.iso))}
        {rest > 0 && (
          <Popover trigger="click" title={dayTitle(d.iso)} content={<div className="rv-day-more">{all.map((r) => chip(r, d.iso))}</div>}>
            <Button size="small" type="link" className="rv-more">{faNum(rest)} مورد دیگر</Button>
          </Popover>
        )}
      </div>
    );
  };

  return (
    <div className="rv-calendar" ref={root}>
      <div className="rv-toolbar">
        <Space wrap>
          <Button onClick={() => setAnchor(todayIso())}>امروز</Button>
          <Button icon={<RightOutlined />} aria-label={mode === "month" ? "ماه قبل" : "هفتهٔ قبل"} onClick={() => step(-1)} />
          <Button icon={<LeftOutlined />} aria-label={mode === "month" ? "ماه بعد" : "هفتهٔ بعد"} onClick={() => step(1)} />
          <Typography.Text strong>{mode === "month" ? monthTitle(j.jy, j.jm) : weekTitle(weeks[0])}</Typography.Text>
          {list.isFetching && <Spin size="small" />}
        </Space>
        <Segmented value={mode} onChange={(v) => setMode(v as Mode)} options={[{ value: "month", label: "ماه" }, { value: "week", label: "هفته" }]} />
      </div>
      {list.error && <Alert type="error" showIcon title={errorMessage(list.error)} style={{ marginBottom: 8 }} />}
      {list.data && list.data.total > list.data.items.length && (
        <Alert type="info" showIcon style={{ marginBottom: 8 }}
          title={`${faNum(list.data.items.length)} رکورد از ${faNum(list.data.total)} رکورد این بازه نشان داده شده است؛ با فیلتر محدودتر کنید.`} />
      )}
      <div className="rv-cal-grid">
        {WEEKDAYS.map((w, i) => <div key={w} className={`rv-cal-head${i === 6 ? " rv-friday" : ""}`}>{w}</div>)}
        {weeks.flat().map(dayCell)}
      </div>
    </div>
  );
}
