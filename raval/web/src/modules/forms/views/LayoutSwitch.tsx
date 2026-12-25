// The layout switch of the records page: table, board, calendar or timeline, each with options a saved view keeps
// (server: ViewStore validates them against the form's fields). Old views without a layout are tables.
import { useState, type ReactNode } from "react";
import { Button, Drawer, Form, Grid, Input, InputNumber, Segmented, Select, Space, Switch, Tooltip, Typography } from "antd";
import { CalendarOutlined, DeleteOutlined, FieldTimeOutlined, PlusOutlined, ProjectOutlined, SettingOutlined, TableOutlined } from "@ant-design/icons";
import { STATUS_LABELS, type FieldComponent } from "@/components/forms/schema";
import type { SavedView } from "../api";
import { isBoardField, isColorField, isLaneField, NO_VALUE_LABEL } from "./board";
import { BoardView, type BoardBulk } from "./BoardView";
import { CalendarView } from "./CalendarView";
import { TimelineView } from "./TimelineView";
import {
  LAYOUT_LABELS, type BaseQuery, type BoardColumnDef, type BoardOptions, type CalendarOptions, type LayoutKind, type LayoutOptions, type LayoutRecord,
  type TimelineOptions,
} from "./types";

const SYSTEM_DATES = ["$createdAt", "$updatedAt", "$resolvedAt"];
const isDateField = (key: string, f?: FieldComponent) => SYSTEM_DATES.includes(key) || f?.type === "date" || f?.type === "datetime";
const STATUS_LIKE = /status|state|stage|وضعیت|مرحله/i;
const CARD_TYPES = ["text", "number", "currency", "percent", "date", "datetime", "select", "radio", "user", "orgUnit", "group", "lookup", "email", "mobile", "phone"];

type Options = { board: BoardOptions; calendar: CalendarOptions; timeline: TimelineOptions };

/** First options of a layout for a form: the board's columns are the statuses of the form's workflow (its status field),
 * else a status-like choice; its date fields for the calendar and timeline. */
export function defaultOptions<K extends keyof Options>(layout: K, fields: FieldComponent[], workflowField?: string | null): Options[K] {
  const plain = fields.filter((f) => !f.sensitive);
  const dates = [...plain.filter((f) => isDateField(f.key, f)).map((f) => f.key), ...SYSTEM_DATES];
  if (layout === "board") {
    const choices = plain.filter((f) => ["select", "radio"].includes(f.type) && f.options?.length);
    const field = choices.find((f) => f.key === workflowField)?.key
      ?? choices.find((f) => STATUS_LIKE.test(f.key) || STATUS_LIKE.test(f.label))?.key
      ?? choices[0]?.key ?? plain.find((f) => isBoardField(f.key, f))?.key ?? "$status";
    const cardFields = plain.filter((f) => f.key !== field && CARD_TYPES.includes(f.type)).slice(0, 2).map((f) => f.key);
    return { field, cardFields, columns: null, hideEmpty: false, swimlane: null, colorField: null } as Options[K];
  }
  if (layout === "calendar") return { start: dates[0], end: null, titleField: null, colorField: null } as Options[K];
  return { start: dates[0], end: dates[1], groupBy: null, titleField: null, colorField: null } as Options[K];
}

/** The options a layout runs with: the person's or the view's, else the form's defaults. */
export function layoutOptions(options: LayoutOptions, fields: FieldComponent[], workflowField?: string | null): Options {
  return {
    board: options.board ?? defaultOptions("board", fields, workflowField),
    calendar: options.calendar ?? defaultOptions("calendar", fields),
    timeline: options.timeline ?? defaultOptions("timeline", fields),
  };
}

/** What a saved view keeps of the layouts: the chosen one (with its options) and the options of the others set so far. */
export function layoutDefinition(layout: LayoutKind, options: LayoutOptions, fields: FieldComponent[], workflowField?: string | null) {
  const all = layoutOptions(options, fields, workflowField);
  return {
    layout,
    board: layout === "board" ? all.board : options.board ?? null,
    calendar: layout === "calendar" ? all.calendar : options.calendar ?? null,
    timeline: layout === "timeline" ? all.timeline : options.timeline ?? null,
  };
}

interface Picked {
  /** the view these choices were made on: another view starts from its own definition */
  view?: string;
  layout?: LayoutKind;
  edited: LayoutOptions;
}

/** The page's layout: the chosen view's (old views are tables) until the person picks another; options likewise. */
export function useLayout(view?: SavedView) {
  const [state, setState] = useState<Picked>({ edited: {} });
  const here = (s: Picked): Picked => (s.view === view?.id ? s : { view: view?.id, edited: {} });
  const mine = here(state);
  const def = view?.definition;
  const layout: LayoutKind = mine.layout ?? def?.layout ?? "table";
  const options: LayoutOptions = {
    board: mine.edited.board ?? def?.board ?? null,
    calendar: mine.edited.calendar ?? def?.calendar ?? null,
    timeline: mine.edited.timeline ?? def?.timeline ?? null,
  };
  return {
    layout,
    options,
    setLayout: (l: LayoutKind) => setState((s) => ({ ...here(s), layout: l })),
    setOptions: (o: LayoutOptions) => setState((s) => ({ ...here(s), edited: { ...here(s).edited, ...o } })),
  };
}

const LAYOUT_ICONS: Record<LayoutKind, ReactNode> = {
  table: <TableOutlined />, board: <ProjectOutlined />, calendar: <CalendarOutlined />, timeline: <FieldTimeOutlined />,
};

/** The layout picker and the settings of the chosen layout. */
export function LayoutBar({ layout, onLayout, options, onOptions, fields, workflowField, disabled }: {
  layout: LayoutKind;
  onLayout: (l: LayoutKind) => void;
  options: LayoutOptions;
  onOptions: (o: LayoutOptions) => void;
  fields: FieldComponent[];
  /** the status field of the form's workflow (the board's default columns) */
  workflowField?: string | null;
  disabled?: boolean;
}) {
  const [open, setOpen] = useState(false);
  // a phone: the layouts' icons alone, their names in tooltips (the four names run off its width)
  const iconsOnly = Grid.useBreakpoint().xs === true;
  return (
    <>
      <Segmented value={layout} disabled={disabled} onChange={(v) => onLayout(v as LayoutKind)}
        options={(Object.keys(LAYOUT_LABELS) as LayoutKind[]).map((l) => ({
          value: l, icon: LAYOUT_ICONS[l], title: LAYOUT_LABELS[l],
          label: iconsOnly ? <span className="sr-only">{LAYOUT_LABELS[l]}</span> : LAYOUT_LABELS[l],
        }))} />
      {layout !== "table" && !disabled && (
        <Tooltip title={`تنظیم ${LAYOUT_LABELS[layout]}`}>
          <Button icon={<SettingOutlined />} aria-label={`تنظیم ${LAYOUT_LABELS[layout]}`} onClick={() => setOpen(true)} />
        </Tooltip>
      )}
      {layout !== "table" && (
        <Drawer title={`تنظیم ${LAYOUT_LABELS[layout]}`} open={open} onClose={() => setOpen(false)} size="large">
          <LayoutSettings layout={layout} options={layoutOptions(options, fields, workflowField)} onChange={onOptions} fields={fields} />
          <Typography.Paragraph type="secondary" style={{ marginTop: 12 }}>
            برای نگه داشتن این تنظیمات، نما را ذخیره کنید.
          </Typography.Paragraph>
        </Drawer>
      )}
    </>
  );
}

/** The chosen layout over the page's query (view, filter, search or RQL); the table stays on the page itself. */
export function LayoutBody({ layout, options, formId, query, fields, workflowField, onOpen, bulk }: {
  layout: LayoutKind;
  options: LayoutOptions;
  formId: string;
  query: BaseQuery;
  fields: FieldComponent[];
  /** the status field of the form's workflow (the board's default columns) */
  workflowField?: string | null;
  onOpen: (r: LayoutRecord) => void;
  /** bulk changes of several cards (the board) */
  bulk?: BoardBulk;
}) {
  const o = layoutOptions(options, fields, workflowField);
  if (layout === "board") return <BoardView formId={formId} query={query} options={o.board} fields={fields} onOpen={onOpen} bulk={bulk} />;
  if (layout === "calendar") return <CalendarView formId={formId} query={query} options={o.calendar} fields={fields} onOpen={onOpen} />;
  if (layout === "timeline") return <TimelineView formId={formId} query={query} options={o.timeline} fields={fields} onOpen={onOpen} />;
  return null;
}

// ------------------------------------------------------------------------------------------ settings

const SYSTEM_CHOICES: Record<string, string> = {
  $status: "وضعیت", $owner: "مالک", $createdBy: "ثبت‌کننده", $orgUnit: "واحد ثبت‌کننده", $createdAt: "تاریخ ثبت", $updatedAt: "آخرین تغییر", $resolvedAt: "تاریخ انجام", $title: "عنوان", $number: "شماره",
};

function choices(fields: FieldComponent[], fits: (key: string, f?: FieldComponent) => boolean, system: string[] = []) {
  return [
    ...fields.filter((f) => fits(f.key, f)).map((f) => ({ value: f.key, label: f.sensitive ? `${f.label} (حساس)` : f.label })),
    ...system.filter((k) => fits(k)).map((k) => ({ value: k, label: `${SYSTEM_CHOICES[k]} (سامانه)` })),
  ];
}

function LayoutSettings({ layout, options, onChange, fields }: { layout: LayoutKind; options: Options; onChange: (o: LayoutOptions) => void; fields: FieldComponent[] }) {
  const fieldMap = new Map(fields.map((f) => [f.key, f]));
  const titleChoices = choices(fields, (_k, f) => !f || CARD_TYPES.includes(f.type), ["$title", "$number"]);
  const colorChoices = choices(fields, isColorField, ["$status"]);
  if (layout === "board") {
    const b = options.board;
    const set = (patch: Partial<BoardOptions>) => onChange({ board: { ...b, ...patch } });
    const f = fieldMap.get(b.field);
    const fixed = b.field === "$status"
      ? Object.entries(STATUS_LABELS).map(([value, label]) => ({ value, label }))
      : f?.options && !f.optionsSource ? f.options : null;
    return (
      <Form layout="vertical">
        <Form.Item label="ستون‌ها بر اساس">
          <Select value={b.field} onChange={(field) => set({ field, columns: null, swimlane: b.swimlane === field ? null : b.swimlane })}
            options={choices(fields, isBoardField, ["$status", "$owner"])} />
        </Form.Item>
        <Form.Item label="ردیف‌ها (اختیاری)">
          <Select allowClear value={b.swimlane ?? undefined} onChange={(swimlane) => set({ swimlane: swimlane ?? null })}
            options={choices(fields, (k, x) => k !== b.field && isLaneField(k, x), ["$status", "$owner", "$createdBy", "$orgUnit"])} />
        </Form.Item>
        <Form.Item label="فیلدهای روی کارت (تا ۸ فیلد)">
          <Select mode="multiple" maxCount={8} value={b.cardFields ?? []} onChange={(cardFields) => set({ cardFields })}
            options={choices(fields, (k, x) => k !== b.field && (!x || CARD_TYPES.includes(x.type)), ["$owner", "$createdBy", "$createdAt", "$updatedAt"])} />
        </Form.Item>
        <Form.Item label="رنگ کارت بر اساس (اختیاری)">
          <Select allowClear value={b.colorField ?? undefined} onChange={(colorField) => set({ colorField: colorField ?? null })} options={colorChoices} />
        </Form.Item>
        <Form.Item label="ستون‌های خالی پنهان شوند">
          <Switch checked={!!b.hideEmpty} onChange={(hideEmpty) => set({ hideEmpty })} />
        </Form.Item>
        {fixed ? (
          <ColumnsEditor columns={b.columns ?? null} values={[...fixed.map((o) => ({ value: o.value as string | null, label: o.label })), ...(b.field === "$status" ? [] : [{ value: null, label: NO_VALUE_LABEL }])]}
            onChange={(columns) => set({ columns })} />
        ) : (
          <Typography.Paragraph type="secondary">ستون‌ها از مقدارهای رکوردها ساخته می‌شوند (افراد یا واحدها).</Typography.Paragraph>
        )}
      </Form>
    );
  }
  const dateChoices = choices(fields, isDateField, SYSTEM_DATES);
  if (layout === "calendar") {
    const c = options.calendar;
    const set = (patch: Partial<CalendarOptions>) => onChange({ calendar: { ...c, ...patch } });
    return (
      <Form layout="vertical">
        <Form.Item label="تاریخ رکورد در تقویم"><Select value={c.start} onChange={(start) => set({ start, end: c.end === start ? null : c.end })} options={dateChoices} /></Form.Item>
        <Form.Item label="تاریخ پایان (اختیاری؛ رکورد در همهٔ روزهای بازه دیده می‌شود)">
          <Select allowClear value={c.end ?? undefined} onChange={(end) => set({ end: end ?? null })} options={dateChoices.filter((o) => o.value !== c.start)} />
        </Form.Item>
        <Form.Item label="عنوان (اختیاری)"><Select allowClear value={c.titleField ?? undefined} onChange={(t) => set({ titleField: t ?? null })} options={titleChoices} /></Form.Item>
        <Form.Item label="رنگ بر اساس (اختیاری)"><Select allowClear value={c.colorField ?? undefined} onChange={(v) => set({ colorField: v ?? null })} options={colorChoices} /></Form.Item>
      </Form>
    );
  }
  const t = options.timeline;
  const set = (patch: Partial<TimelineOptions>) => onChange({ timeline: { ...t, ...patch } });
  return (
    <Form layout="vertical">
      <Form.Item label="آغاز"><Select value={t.start} onChange={(start) => set({ start })} options={dateChoices.filter((o) => o.value !== t.end)} /></Form.Item>
      <Form.Item label="پایان"><Select value={t.end} onChange={(end) => set({ end })} options={dateChoices.filter((o) => o.value !== t.start)} /></Form.Item>
      <Form.Item label="گروه‌بندی ردیف‌ها (اختیاری)">
        <Select allowClear value={t.groupBy ?? undefined} onChange={(g) => set({ groupBy: g ?? null })} options={choices(fields, isLaneField, ["$status", "$owner", "$createdBy"])} />
      </Form.Item>
      <Form.Item label="عنوان (اختیاری)"><Select allowClear value={t.titleField ?? undefined} onChange={(v) => set({ titleField: v ?? null })} options={titleChoices} /></Form.Item>
      <Form.Item label="رنگ بر اساس (اختیاری)"><Select allowClear value={t.colorField ?? undefined} onChange={(v) => set({ colorField: v ?? null })} options={colorChoices} /></Form.Item>
    </Form>
  );
}

/** A board's own columns: which values, in what order, their labels and work-in-progress limits (empty = every option). */
function ColumnsEditor({ columns, values, onChange }: {
  columns: BoardColumnDef[] | null;
  values: { value: string | null; label: string }[];
  onChange: (c: BoardColumnDef[] | null) => void;
}) {
  const list = columns ?? values.map((v) => ({ value: v.value, label: null, wip: null }));
  const key = (v: string | null) => v ?? "";
  const set = (next: BoardColumnDef[]) => onChange(next.length ? next : null);
  const unused = values.filter((v) => !list.some((c) => c.value === v.value));
  return (
    <Form.Item label="ستون‌ها، ترتیب و سقف کار در جریان">
      <Space orientation="vertical" style={{ width: "100%" }}>
        {list.map((c, i) => (
          <Space key={key(c.value)} wrap>
            <Typography.Text style={{ minWidth: 110, display: "inline-block" }}>{values.find((v) => v.value === c.value)?.label ?? c.value}</Typography.Text>
            <Input placeholder="برچسب دیگر" style={{ width: 140 }} value={c.label ?? ""} onChange={(e) => set(list.map((x, j) => (j === i ? { ...x, label: e.target.value || null } : x)))} />
            <InputNumber placeholder="سقف" min={1} style={{ width: 90 }} value={c.wip ?? undefined}
              onChange={(wip) => set(list.map((x, j) => (j === i ? { ...x, wip: typeof wip === "number" ? wip : null } : x)))} />
            <Button size="small" disabled={i === 0} onClick={() => set(list.map((x, j) => (j === i - 1 ? list[i] : j === i ? list[i - 1] : x)))} aria-label="جلوتر">↑</Button>
            <Button size="small" icon={<DeleteOutlined />} aria-label="حذف ستون" onClick={() => set(list.filter((_, j) => j !== i))} />
          </Space>
        ))}
        {unused.length > 0 && (
          <Select<string> placeholder={<><PlusOutlined /> افزودن ستون</>} style={{ width: 220 }} value={null as any}
            onChange={(v) => set([...list, { value: v === "" ? null : v, label: null, wip: null }])}
            options={unused.map((v) => ({ value: key(v.value), label: v.label }))} />
        )}
        {columns && <Button type="link" onClick={() => onChange(null)}>بازگشت به همهٔ گزینه‌ها</Button>}
      </Space>
    </Form.Item>
  );
}

