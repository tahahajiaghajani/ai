import { useState } from "react";
import { Alert, Button, Drawer, Empty, Form, Input, InputNumber, List, Popconfirm, Select, Space, Spin, Switch, Tag, Typography, message } from "antd";
import { BellOutlined, ClockCircleOutlined, DeleteOutlined, EditOutlined, SaveOutlined, SendOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate, useParams, useSearchParams } from "react-router";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, RequestAccessButton, refusedSecurable } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { formatJalali } from "@/lib/jalali";
import { faDigits } from "@/lib/persian";
import { reportsApi, type QuerySpec, type ReportOutput, type Schedule, type Visual } from "./api";
import { AlertsDrawer, byCategories, hasPeriod } from "./Alerts";
import { Builder } from "./Builder";
import { useCatalog } from "./ReportsPage";
import { ReportView } from "./ReportView";
import { realignVisual, visualToSave } from "./visual";

const WEEKDAYS = ["شنبه", "یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه"];
const STATUS: Record<string, { label: string; color: string }> = { ok: { label: "ارسال شد", color: "green" }, failed: { label: "ناموفق", color: "red" }, skipped: { label: "رد شد", color: "default" } };

/** The file (Excel or PDF) a scheduled delivery sent the person (the notification links to the report or dashboard with ?file=). */
export function DeliveredFile({ file }: { file: string | null }) {
  if (!file) return null;
  return (
    <Alert className="no-print" type="success" showIcon style={{ marginBottom: 12 }} title="فایل ارسال‌شده برای شما آماده است."
      action={<a href={api.fileUrl(file, true)}><Button size="small" type="primary">دریافت</Button></a>} />
  );
}

/** Deliveries of a report or dashboard: every recipient gets an Excel file computed under their own access, by email too
 * with the totals and narrative of their result and, when chosen and allowed, the file attached. */
export function SchedulesDrawer({ open, onClose, reportId, dashboardId }: { open: boolean; onClose: () => void; reportId?: string; dashboardId?: string }) {
  const qc = useQueryClient();
  const key = ["schedules", reportId ?? dashboardId];
  const list = useQuery({
    queryKey: key,
    queryFn: () => (reportId ? reportsApi.schedules(reportId) : reportsApi.dashboardSchedules(dashboardId!)),
    enabled: open,
  });
  const [editing, setEditing] = useState<Schedule | "new" | null>(null);
  const [form] = Form.useForm();
  const every = Form.useWatch("every", form);
  const refresh = () => qc.invalidateQueries({ queryKey: key });
  const save = async (v: any) => {
    const body = {
      title: v.title || null,
      format: v.format ?? "xlsx",
      enabled: v.enabled,
      attach: !!v.attach,
      schedule: { every: v.every, at: v.at, weekday: v.weekday, jalaliDay: v.jalaliDay },
      recipients: (v.recipients ?? []).map((p: Principal) => ({ type: p.type, id: p.id, name: p.name })),
    };
    try {
      if (editing === "new") {
        if (reportId) await reportsApi.addSchedule(reportId, body);
        else await reportsApi.addDashboardSchedule(dashboardId!, body);
      } else if (editing) await reportsApi.updateSchedule(editing.id, body);
      message.success("زمان‌بندی ذخیره شد.");
      setEditing(null);
      refresh();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const startEdit = (s: Schedule | "new") => {
    setEditing(s);
    form.setFieldsValue(s === "new"
      ? { every: "week", at: "08:00", weekday: 0, jalaliDay: 1, format: "xlsx", enabled: true, attach: false, recipients: [], title: "" }
      : { ...s.schedule, format: s.format ?? "xlsx", enabled: s.enabled, attach: !!s.attach, title: s.title,
          recipients: s.recipients.map((r) => ({ type: r.type, id: r.id, name: r.name ?? r.id })) });
  };
  return (
    <Drawer title="ارسال زمان‌بندی‌شده" open={open} onClose={onClose} size="large" destroyOnHidden>
      {editing ? (
        <Form form={form} layout="vertical" onFinish={save}>
          <Form.Item name="title" label="عنوان (اختیاری)"><Input /></Form.Item>
          <Form.Item name="format" label="فایل ارسالی">
            <Select style={{ width: 120 }} options={[{ value: "xlsx", label: "اکسل" }, { value: "pdf", label: "PDF" }]} />
          </Form.Item>
          <Space wrap>
            <Form.Item name="every" label="هر" rules={[{ required: true }]}>
              <Select style={{ width: 120 }} options={[{ value: "day", label: "روز" }, { value: "week", label: "هفته" }, { value: "month", label: "ماه" }]} />
            </Form.Item>
            {every === "week" && (
              <Form.Item name="weekday" label="روز هفته"><Select style={{ width: 130 }} options={WEEKDAYS.map((w, i) => ({ value: i, label: w }))} /></Form.Item>
            )}
            {every === "month" && (
              <Form.Item name="jalaliDay" label="روز ماه" tooltip="در ماه‌های کوتاه‌تر، آخرین روز ماه"><InputNumber min={1} max={31} /></Form.Item>
            )}
            <Form.Item name="at" label="ساعت" rules={[{ required: true, pattern: /^([01]?\d|2[0-3]):[0-5]\d$/, message: "مثلاً 07:30" }]}>
              <Input className="ltr" style={{ width: 100 }} placeholder="07:30" />
            </Form.Item>
          </Space>
          <Form.Item name="recipients" label="گیرندگان" rules={[{ required: true, message: "دست‌کم یک گیرنده" }]}
            extra="هر گیرنده فقط داده‌هایی را می‌گیرد که خودش اجازهٔ دیدن آن را دارد.">
            <PrincipalPicker types={["user", "group", "org_unit"]} multiple />
          </Form.Item>
          <Space size="large">
            <Form.Item name="attach" label="پیوست فایل به ایمیل" valuePropName="checked"
              tooltip="اگر سیاست سامانه اجازه دهد؛ وگرنه ایمیل فقط پیوند فایل را دارد. متن ایمیل جمع‌ها و شرح نتیجهٔ هر گیرنده را دارد.">
              <Switch />
            </Form.Item>
            <Form.Item name="enabled" label="فعال" valuePropName="checked"><Switch /></Form.Item>
          </Space>
          <Space>
            <Button type="primary" htmlType="submit">ذخیره</Button>
            <Button onClick={() => setEditing(null)}>انصراف</Button>
          </Space>
        </Form>
      ) : (
        <>
          <Button type="primary" icon={<ClockCircleOutlined />} onClick={() => startEdit("new")} style={{ marginBottom: 12 }}>زمان‌بندی تازه</Button>
          <List
            loading={list.isLoading}
            dataSource={list.data ?? []}
            locale={{ emptyText: <Empty description="زمان‌بندی‌ای نیست" /> }}
            renderItem={(s) => (
              <List.Item
                actions={[
                  <Button key="e" size="small" icon={<EditOutlined />} onClick={() => startEdit(s)} />,
                  <Button key="r" size="small" icon={<SendOutlined />} onClick={async () => { await reportsApi.runSchedule(s.id); message.success("ارسال در صف قرار گرفت."); }}>اکنون</Button>,
                  <Popconfirm key="d" title="این زمان‌بندی حذف شود؟" onConfirm={async () => { await reportsApi.removeSchedule(s.id); refresh(); }}>
                    <Button size="small" danger icon={<DeleteOutlined />} />
                  </Popconfirm>,
                ]}
              >
                <List.Item.Meta
                  title={<Space>{s.title ?? s.when}{!s.enabled && <Tag>غیرفعال</Tag>}{s.attach && <Tag>پیوست ایمیل</Tag>}{s.lastStatus && <Tag color={STATUS[s.lastStatus]?.color}>{STATUS[s.lastStatus]?.label ?? s.lastStatus}</Tag>}</Space>}
                  description={
                    <>
                      <div>{s.when} · {s.format === "pdf" ? "PDF" : "اکسل"} · {s.recipients.map((r) => r.name ?? r.id).join("، ")}</div>
                      {s.nextRunAt && <div className="muted">ارسال بعدی: {formatJalali(s.nextRunAt, true)}</div>}
                      {s.lastError && <Typography.Text type="danger" style={{ fontSize: 12 }}>{s.lastError}</Typography.Text>}
                    </>
                  }
                />
              </List.Item>
            )}
          />
        </>
      )}
    </Drawer>
  );
}

export function ReportPage() {
  const { id } = useParams();
  const [params] = useSearchParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const catalog = useCatalog();
  const report = useQuery({ queryKey: ["report", id], queryFn: () => reportsApi.get(id!) });
  const run = useQuery({ queryKey: ["report-run", id], queryFn: () => reportsApi.run(id!), enabled: !!report.data });
  const [editing, setEditing] = useState(false);
  const [preview, setPreview] = useState<ReportOutput | null>(null);
  // the visual as changed here, of the measures shown (the preview's, else the report's)
  const [visual, setVisual] = useState<Visual | null>(null);
  const [title, setTitle] = useState<string | null>(null);
  const [perm, setPerm] = useState(false);
  const [schedules, setSchedules] = useState(false);
  const [alerts, setAlerts] = useState(false);
  const [busy, setBusy] = useState(false);
  const file = params.get("file");

  if (report.isLoading) return <div className="page"><Spin /></div>;
  if (!report.data) return <div className="page">{refusedSecurable(report.error) ? <AccessDenied error={report.error} /> : <Alert type="error" title={errorMessage(report.error)} />}</div>;
  const r = report.data;
  const manage = r.permissions.includes("manage_reports");
  const output = preview ?? run.data;
  const dirty = !!preview || !!visual || (title !== null && title !== r.title);
  // the values' colours come with the run: those of the values in the viewer's own result (the server's Visuals.ForResult)
  const saved: Visual = run.data?.extra?.visual?.categoryColors ? { ...r.visual, categoryColors: run.data.extra.visual.categoryColors } : r.visual;
  const shown = visual ?? saved;

  const runSpec = async (spec: QuerySpec) => {
    setBusy(true);
    try {
      const next = await reportsApi.query(spec);
      // its goals, series and measure chosen follow their measures to the preview's columns (and go with a measure removed)
      const from = preview?.spec ?? r.spec;
      setVisual((v) => realignVisual(v ?? saved, from, next.spec));
      setPreview(next);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  const save = async () => {
    try {
      await reportsApi.update(r.id, { title: title ?? r.title, description: r.description, spec: preview?.spec ?? r.spec, visual: visualToSave(shown, saved) });
      message.success("گزارش ذخیره شد.");
      setPreview(null);
      setVisual(null);
      setEditing(false);
      qc.invalidateQueries({ queryKey: ["report", id] });
      qc.invalidateQueries({ queryKey: ["report-run", id] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  return (
    <div className="page">
      <PageHeader
        title={editing ? <Input value={title ?? r.title} onChange={(e) => setTitle(e.target.value)} style={{ maxWidth: 480 }} /> : r.title}
        subtitle={r.understood}
        actions={
          <span className="no-print">
            <Space wrap>
              {manage && dirty && <Button type="primary" icon={<SaveOutlined />} onClick={save}>ذخیرهٔ تغییرات</Button>}
              {manage && <Button icon={<EditOutlined />} onClick={() => setEditing((e) => !e)}>{editing ? "پایان ویرایش" : "ویرایش"}</Button>}
              {manage && <Button icon={<ClockCircleOutlined />} onClick={() => setSchedules(true)}>ارسال زمان‌بندی‌شده</Button>}
              {run.data && <Button icon={<BellOutlined />} onClick={() => setAlerts(true)}>هشدار</Button>}
              {r.permissions.includes("manage_permissions") ? <PermissionsButton item="report" onClick={() => setPerm(true)} /> : <RequestAccessButton securableId={r.securableId} compact />}
              {manage && (
                <Popconfirm title="این گزارش حذف شود؟" onConfirm={async () => { await reportsApi.remove(r.id); nav("/reports?tab=saved"); }}>
                  <Button danger icon={<DeleteOutlined />} />
                </Popconfirm>
              )}
            </Space>
          </span>
        }
      />
      <DeliveredFile file={file} />
      {r.description && <Typography.Paragraph type="secondary">{r.description}</Typography.Paragraph>}
      {editing && catalog.data && (
        <div style={{ marginBottom: 16 }}>
          <Builder catalog={catalog.data} spec={preview?.spec ?? r.spec} onRun={runSpec} running={busy} />
        </div>
      )}
      <Spin spinning={run.isFetching || busy}>
        {run.error && <Alert type="error" title={errorMessage(run.error)} />}
        {output && (
          <ReportView output={output} title={title ?? r.title} visual={shown} reportId={preview ? undefined : r.id}
            onVisualChange={manage ? (v) => setVisual(v) : undefined} />
        )}
      </Spin>
      <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginTop: 12 }}>
        ساخته‌شده {formatJalali(r.createdAt)} · آخرین تغییر {formatJalali(r.updatedAt, true)}
        {r.prompt && <> · پرسش: «{faDigits(r.prompt)}»</>}
        {" · "}<Link to="/reports?tab=saved">همهٔ گزارش‌ها</Link>
      </Typography.Paragraph>
      <PermissionsPanel securableId={r.securableId} open={perm} onClose={() => setPerm(false)} title={`دسترسی‌های «${r.title}»`} />
      <SchedulesDrawer open={schedules} onClose={() => setSchedules(false)} reportId={r.id} />
      {run.data && (
        // of the report as saved (an alert is checked on the saved report, not on a preview)
        <AlertsDrawer open={alerts} onClose={() => setAlerts(false)} reportId={r.id} manage={manage} canExport={run.data.canExport}
          measures={run.data.result.columns.filter((c) => c.role === "measure")}
          hasPeriod={hasPeriod(r.spec)} byCategories={byCategories(r.spec)} compare={r.spec.compare} />
      )}
    </div>
  );
}
