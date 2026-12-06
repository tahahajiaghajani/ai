// «هشدار داده» of a saved report (server: Modules/Reports/Alerts.cs): tell people when a measure crosses a value or changes
// sharply against the previous period. Checked as each recipient — their own rows and masks —, at most once per cooldown.
// Anyone who opens the report sets one for themself; telling others needs «مدیریت گزارش».
import { useState } from "react";
import { Alert, Button, Drawer, Empty, Form, Input, InputNumber, List, Popconfirm, Segmented, Select, Space, Switch, Tag, Typography, message } from "antd";
import { BellOutlined, DeleteOutlined, EditOutlined, SyncOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { errorMessage } from "@/app/api";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { formatJalali } from "@/lib/jalali";
import { reportsApi, type AlertCondition, type AlertInput, type AlertOp, type ReportAlert, type ResultColumn } from "./api";
import { fmt } from "./format";
import { figureText, percent } from "./infographic";

/** Grouped by time (a trend), not by categories: «هر ردیف» is not offered (the server's Buckets.Continuous). */
const TIME_BUCKETS = ["day", "week", "jalali_month", "jalali_quarter", "jalali_year"];
export const byCategories = (spec: { dimensions: { bucket?: string | null }[] }) =>
  spec.dimensions.length > 0 && !spec.dimensions.some((d) => !!d.bucket && TIME_BUCKETS.includes(d.bucket));

/** The report has a period to compare with (a change needs one): a time range that is not «همهٔ زمان‌ها». */
export const hasPeriod = (spec: { timeRange?: { preset?: string | null; last?: number | null; from?: string | null; to?: string | null; jalaliYear?: number | null } | null }) => {
  const t = spec.timeRange;
  return !!t && t.preset !== "all" && !!(t.preset || t.last || t.from || t.to || t.jalaliYear);
};

export const ALERT_OPS: { value: AlertOp; label: string }[] = [
  { value: "gt", label: "بیشتر از" },
  { value: "gte", label: "برابر یا بیشتر از" },
  { value: "lt", label: "کمتر از" },
  { value: "lte", label: "برابر یا کمتر از" },
  { value: "rise", label: "افزایش دست‌کم (٪)" },
  { value: "fall", label: "کاهش دست‌کم (٪)" },
];
const EVERY = [{ value: 15, label: "هر ۱۵ دقیقه" }, { value: 60, label: "هر ساعت" }, { value: 240, label: "هر ۴ ساعت" }, { value: 1440, label: "روزی یک بار" }];
const COOLDOWN = [{ value: 60, label: "یک ساعت" }, { value: 240, label: "چهار ساعت" }, { value: 1440, label: "یک روز" }, { value: 10080, label: "یک هفته" }];
const STATUS: Record<string, { label: string; color: string }> = {
  fired: { label: "هشدار داده شد", color: "red" }, ok: { label: "بررسی شد", color: "green" }, failed: { label: "ناموفق", color: "orange" }, skipped: { label: "بررسی نشد", color: "default" },
};

const isChange = (op: AlertOp) => op === "rise" || op === "fall";
/** A change, or a value of a percentage measure, is typed in percent (۳۰) and kept as its ratio (0.3). */
export const alertFactor = (op: AlertOp, m?: ResultColumn) => (isChange(op) || m?.format === "percent" ? 100 : 1);
const times = (v: number, k: number) => Math.round(v * k * 1e9) / 1e9;

/**
 * The condition as people read it, as the alert the server sends says it (AlertRule.Describe, its values as Fmt.Value writes
 * them: `figureText`; both checked against server/tests/Raval.Tests/Reports/alert-cases.json): «تعداد بیشتر از ۲۰»,
 * «مبلغ دست‌کم ۳۰٪ کاهش نسبت به دورهٔ قبل» — a change against the year before on a report compared with it (`compare`, the
 * report's: previous_year).
 */
export function describeAlert(c: AlertCondition, m?: ResultColumn, compare?: string | null): string {
  const label = m?.label ?? "سنجه";
  const value = figureText(c.value, m?.format, m?.unit);
  const pct = percent(c.value);
  const against = compare === "previous_year" ? "سال قبل" : "دورهٔ قبل";
  const text = {
    gt: `${label} بیشتر از ${value}`,
    gte: `${label} ${value} یا بیشتر`,
    lt: `${label} کمتر از ${value}`,
    lte: `${label} ${value} یا کمتر`,
    rise: `${label} دست‌کم ${pct} افزایش نسبت به ${against}`,
    fall: `${label} دست‌کم ${pct} کاهش نسبت به ${against}`,
  }[c.op] ?? label;
  return c.on === "any" ? `${text} (در هر ردیف)` : text;
}

interface FormValues {
  title?: string;
  measure: string;
  on: "total" | "any";
  op: AlertOp;
  value: number | null;
  everyMinutes: number;
  cooldownMinutes: number;
  enabled: boolean;
  recipients?: Principal[];
}

/**
 * What the form sends: the value in the measure's own unit (a percentage or a change as its ratio). Recipients only from whoever
 * may name them (`named`: the form shows them; an empty list = oneself); without them a new alert goes to oneself and a changed
 * one keeps whom it goes to, so those a manager added stay (the server's AlertStore.Update).
 */
export function alertInput(v: FormValues, measures: ResultColumn[], named = false): AlertInput {
  const m = measures.find((x) => x.key === v.measure);
  const recipients = (v.recipients ?? []).flatMap((p) => (p.id ? [{ type: p.type, id: p.id, name: p.name }] : []));
  return {
    title: v.title?.trim() || null, measure: v.measure, op: v.op, on: v.on, value: times(v.value ?? 0, 1 / alertFactor(v.op, m)),
    everyMinutes: v.everyMinutes, cooldownMinutes: v.cooldownMinutes, enabled: v.enabled, ...(named ? { recipients } : {}),
  };
}

/** Whom an alert goes to besides the person who set it (a manager may add people to anyone's alert). */
const others = (a: ReportAlert) => a.recipients.filter((r) => !(r.type === "user" && r.id === a.createdBy));
const names = (a: ReportAlert) => a.recipients.map((r) => r.name ?? r.id).join("، ");

function formValues(a: ReportAlert | null, measures: ResultColumn[]): FormValues {
  if (!a) return { measure: measures[0]?.key ?? "m0", on: "total", op: "gt", value: null, everyMinutes: 60, cooldownMinutes: 1440, enabled: true, recipients: [] };
  const m = measures.find((x) => x.key === a.condition.measure);
  return {
    title: a.title ?? "", measure: a.condition.measure, on: a.condition.on, op: a.condition.op, value: times(a.condition.value, alertFactor(a.condition.op, m)),
    everyMinutes: a.everyMinutes, cooldownMinutes: a.cooldownMinutes, enabled: a.enabled,
    recipients: a.recipients.map((r) => ({ type: r.type, id: r.id, name: r.name ?? r.id }) as Principal),
  };
}

/**
 * The alerts of a report: the person's own (all of them for whoever manages the report), each with what its last check found
 * for them. `measures` are the report's (from its result); `hasPeriod`: the report has a time range (a change needs one);
 * `byCategories`: grouped by categories, not by time («هر ردیف»); `canExport`: the person may take the report's data off the
 * screen (its result's `canExport`) — else an alert tells them that it holds, without its numbers (the server's AlertRule.Plain);
 * `compare`: the period the saved report compares with (its spec's), which a change is against.
 */
export function AlertsDrawer({ open, onClose, reportId, measures, hasPeriod, byCategories, manage, canExport, compare }: {
  open: boolean;
  onClose: () => void;
  reportId: string;
  measures: ResultColumn[];
  hasPeriod: boolean;
  byCategories: boolean;
  manage: boolean;
  canExport: boolean;
  compare?: string | null;
}) {
  const qc = useQueryClient();
  const key = ["report-alerts", reportId];
  const list = useQuery({ queryKey: key, queryFn: () => reportsApi.alerts(reportId), enabled: open });
  const [editing, setEditing] = useState<ReportAlert | "new" | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [form] = Form.useForm<FormValues>();
  const op = Form.useWatch("op", form) ?? "gt";
  const measureKey = Form.useWatch("measure", form);
  const measure = measures.find((m) => m.key === measureKey);
  const refresh = () => qc.invalidateQueries({ queryKey: key });
  const numeric = measures.filter((m) => m.type !== "date");

  const start = (a: ReportAlert | "new") => {
    setError(null);
    setEditing(a);
  };
  const save = async (v: FormValues) => {
    try {
      const body = alertInput(v, numeric, manage);
      if (editing === "new") await reportsApi.addAlert(reportId, body);
      else if (editing) await reportsApi.updateAlert(editing.id, body);
      message.success("هشدار ذخیره شد.");
      setEditing(null);
      refresh();
    } catch (e) {
      setError(errorMessage(e));
    }
  };
  const act = async (work: () => Promise<unknown>, done: string) => {
    try {
      await work();
      message.success(done);
      refresh();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  return (
    <Drawer title="هشدار داده" open={open} onClose={onClose} size="large" destroyOnHidden>
      {numeric.length === 0 ? (
        <Empty description="این گزارش سنجهٔ عددی ندارد" />
      ) : editing ? (
        <Form form={form} key={editing === "new" ? "new" : editing.id} layout="vertical" initialValues={formValues(editing === "new" ? null : editing, numeric)}
          onFinish={save} onValuesChange={() => setError(null)}>
          {error && <Alert type="error" showIcon title={error} style={{ marginBottom: 12 }} />}
          <Form.Item name="title" label="عنوان (اختیاری)"><Input maxLength={200} /></Form.Item>
          <Form.Item name="measure" label="سنجه" hidden={numeric.length < 2}>
            <Select aria-label="سنجه" options={numeric.map((m) => ({ value: m.key, label: m.label }))} />
          </Form.Item>
          {byCategories && (
            <Form.Item name="on" label="روی">
              <Segmented options={[{ value: "total", label: "جمع کل" }, { value: "any", label: "هر ردیف" }]} />
            </Form.Item>
          )}
          <Space wrap align="start">
            <Form.Item name="op" label="وقتی" rules={[{ required: true }]}>
              <Select aria-label="شرط" style={{ width: 190 }}
                options={ALERT_OPS.map((o) => ({ ...o, disabled: isChange(o.value) && !hasPeriod, title: o.label }))} />
            </Form.Item>
            <Form.Item name="value" label="مقدار" rules={[{ required: true, message: "مقدار را وارد کنید" }]}>
              <InputNumber aria-label="مقدار" style={{ width: 160 }} min={isChange(op) ? 0 : undefined}
                suffix={alertFactor(op, measure) === 100 ? "٪" : measure?.unit ?? undefined} />
            </Form.Item>
          </Space>
          {!hasPeriod && <Typography.Paragraph type="secondary" style={{ fontSize: 12 }}>هشدار تغییر برای گزارشی است که بازهٔ زمانی دارد.</Typography.Paragraph>}
          {!canExport && (
            <Typography.Paragraph type="secondary" style={{ fontSize: 12 }}>
              دسترسی «خروجی و چاپ» این گزارش را ندارید: هشدار بدون عدد به شما می‌رسد؛ عدد را در خود گزارش ببینید.
            </Typography.Paragraph>
          )}
          <Space wrap>
            <Form.Item name="everyMinutes" label="بررسی"><Select aria-label="بررسی" style={{ width: 150 }} options={EVERY} /></Form.Item>
            <Form.Item name="cooldownMinutes" label="هشدار دوباره به هر نفر، دست‌کم پس از"><Select aria-label="فاصله" style={{ width: 150 }} options={COOLDOWN} /></Form.Item>
          </Space>
          {manage ? (
            <Form.Item name="recipients" label="گیرندگان" extra="خالی: فقط خودتان. هر گیرنده فقط عددی را می‌بیند که خودش اجازهٔ دیدن داده‌هایش را دارد، و بی دسترسی «خروجی و چاپ» هشدار را بدون عدد می‌گیرد.">
              <PrincipalPicker types={["user", "group", "org_unit"]} multiple />
            </Form.Item>
          ) : editing !== "new" && others(editing).length > 0 && (
            <Typography.Paragraph type="secondary" style={{ fontSize: 12 }}>گیرندگان: {names(editing)} (مدیر گزارش تعیین می‌کند)</Typography.Paragraph>
          )}
          <Form.Item name="enabled" label="فعال" valuePropName="checked"><Switch /></Form.Item>
          <Space>
            <Button type="primary" htmlType="submit">ذخیره</Button>
            <Button onClick={() => setEditing(null)}>انصراف</Button>
          </Space>
        </Form>
      ) : (
        <>
          <Button type="primary" icon={<BellOutlined />} onClick={() => start("new")} style={{ marginBottom: 12 }}>هشدار تازه</Button>
          <List
            loading={list.isLoading}
            dataSource={list.data ?? []}
            locale={{ emptyText: <Empty description="هشداری نیست" /> }}
            renderItem={(a) => {
              const m = measures.find((x) => x.key === a.condition.measure);
              const status = a.lastStatus ? STATUS[a.lastStatus] : undefined;
              return (
                <List.Item
                  className="rpt-alert"
                  actions={[
                    <Button key="e" size="small" icon={<EditOutlined />} aria-label="ویرایش" onClick={() => start(a)} />,
                    <Button key="c" size="small" icon={<SyncOutlined />} disabled={!a.enabled}
                      onClick={() => act(() => reportsApi.checkAlert(a.id), "بررسی در صف قرار گرفت.")}>اکنون</Button>,
                    <Popconfirm key="d" title="این هشدار حذف شود؟" onConfirm={() => act(() => reportsApi.removeAlert(a.id), "هشدار حذف شد.")}>
                      <Button size="small" danger icon={<DeleteOutlined />} aria-label="حذف" />
                    </Popconfirm>,
                  ]}
                >
                  <List.Item.Meta
                    title={
                      <Space wrap>
                        {a.title ?? describeAlert(a.condition, m, compare)}
                        {!a.enabled && <Tag>غیرفعال</Tag>}
                        {status && <Tag color={status.color}>{status.label}</Tag>}
                        {a.firing && <Tag color="red">برقرار برای شما</Tag>}
                      </Space>
                    }
                    description={
                      <>
                        <div>{a.title ? `${describeAlert(a.condition, m, compare)} · ` : ""}{a.every}</div>
                        {(manage || others(a).length > 0) && (
                          <div className="muted">گیرندگان: {names(a)}{manage && a.createdByName ? ` · گذاشتهٔ ${a.createdByName}` : ""}</div>
                        )}
                        {a.lastValue !== null && a.lastValue !== undefined && m && <div className="muted">آخرین مقدار برای شما: {fmt(a.lastValue, m.format, m.unit)}</div>}
                        {a.lastCheckedAt && <div className="muted">آخرین بررسی: {formatJalali(a.lastCheckedAt, true)}</div>}
                        {a.lastError && <Typography.Text type="danger" style={{ fontSize: 12 }}>{a.lastError}</Typography.Text>}
                      </>
                    }
                  />
                </List.Item>
              );
            }}
          />
        </>
      )}
    </Drawer>
  );
}
