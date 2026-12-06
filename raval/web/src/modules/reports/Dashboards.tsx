import { useEffect, useMemo, useRef, useState } from "react";
import { Alert, Button, Card, Col, Drawer, Empty, Form, Input, Modal, Popconfirm, Row, Segmented, Select, Space, Spin, Tag, Typography, message } from "antd";
import {
  ArrowDownOutlined, ArrowUpOutlined, ClockCircleOutlined, DeleteOutlined, EditOutlined, FileExcelOutlined, FileImageOutlined, LockOutlined,
  PlusOutlined, PrinterOutlined, SaveOutlined,
} from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate, useParams, useSearchParams } from "react-router";
import { errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, RequestAccessButton, refusedSecurable } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { reportsApi, saveBlob, type Dashboard, type DashboardInput, type TimeRange, type Widget, type WidgetRun } from "./api";
import { CHART_NAMES, PRESETS } from "./format";
import { KpiTiles, ReportChart } from "./charts/ReportChart";
import { fittingTypes } from "./charts/options";
import { snapshotPng } from "./charts/snapshot";
import { NarrativeBox, NOT_PRINTED, ReportView } from "./ReportView";
import type { DrillPoint } from "./drill";
import { imageAfter, printAfter, usePrintLog } from "./print";
import { DeliveredFile, SchedulesDrawer } from "./ReportPage";
import { useReportWorkspaces } from "./ReportsPage";

const THEMES = [
  { value: "blue", label: "آبی" },
  { value: "green", label: "سبز" },
  { value: "violet", label: "بنفش" },
  { value: "orange", label: "نارنجی" },
  { value: "gray", label: "خاکستری (چاپ)" },
];
const SPANS = [{ value: 6, label: "یک‌چهارم" }, { value: 8, label: "یک‌سوم" }, { value: 12, label: "نیمه" }, { value: 16, label: "دوسوم" }, { value: 24, label: "تمام عرض" }];
const WIDGET_TYPES = [{ value: "report", label: "نمودار" }, { value: "kpi", label: "کارت عدد" }, { value: "narrative", label: "نمودار با شرح" }, { value: "text", label: "متن" }];

export function NewDashboard({ open, onClose, workspaceId }: { open: boolean; onClose: () => void; workspaceId?: string }) {
  const workspaces = useReportWorkspaces();
  const nav = useNavigate();
  const save = async (v: any) => {
    try {
      const r = await reportsApi.createDashboard({ ...v, layout: [], filters: [{ type: "time", value: { preset: "this_year" } }, { field: "@unit", op: "eq", label: "واحد" }] });
      onClose();
      nav(`/dashboards/${r.id}?edit=1`);
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <Modal title="داشبورد تازه" open={open} onCancel={onClose} footer={null} destroyOnHidden>
      {workspaces.length === 0 ? <Alert type="info" showIcon title="در هیچ فضای کاری دسترسی «ساخت گزارش» ندارید." /> : (
        <Form layout="vertical" onFinish={save} initialValues={{ kind: "dashboard", workspaceId: workspaceId ?? workspaces[0]?.id }}>
          <Form.Item name="title" label="عنوان" rules={[{ required: true, max: 200 }]}><Input /></Form.Item>
          <Form.Item name="workspaceId" label="فضای کاری" rules={[{ required: true }]}><Select options={workspaces.map((w) => ({ value: w.id, label: w.name }))} /></Form.Item>
          <Form.Item name="kind" label="نوع"><Segmented options={[{ value: "dashboard", label: "داشبورد" }, { value: "infographic", label: "اینفوگرافیک" }]} /></Form.Item>
          <Button type="primary" htmlType="submit" block>ساخت</Button>
        </Form>
      )}
    </Modal>
  );
}

export function DashboardList({ workspaceId, compact }: { workspaceId?: string; compact?: boolean }) {
  const list = useQuery({ queryKey: ["dashboards", workspaceId ?? "all"], queryFn: () => reportsApi.dashboards(workspaceId) });
  const nav = useNavigate();
  const [open, setOpen] = useState(false);
  const canCreate = useReportWorkspaces().length > 0;
  const body = list.isLoading ? <Spin /> : (list.data ?? []).length === 0 ? <Empty description="داشبوردی نیست" /> : (
    <Row gutter={[16, 16]}>
      {list.data!.map((d) => (
        <Col key={d.id} xs={24} sm={12} lg={8}>
          <Card hoverable onClick={() => nav(`/dashboards/${d.id}`)}>
            <Card.Meta title={d.title} description={<Space size={4} wrap>
              <Tag color={d.kind === "infographic" ? "purple" : "blue"}>{d.kind === "infographic" ? "اینفوگرافیک" : "داشبورد"}</Tag>
              <span className="muted">{faNum(d.widgets)} بخش · {formatJalali(d.updatedAt)}</span>
            </Space>} />
          </Card>
        </Col>
      ))}
    </Row>
  );
  if (compact) return <>{canCreate && <Button size="small" icon={<PlusOutlined />} onClick={() => setOpen(true)} style={{ marginBottom: 12 }}>داشبورد تازه</Button>}{body}<NewDashboard open={open} onClose={() => setOpen(false)} workspaceId={workspaceId} /></>;
  return (
    <div className="page">
      <PageHeader title="داشبوردها" actions={canCreate && <Button type="primary" icon={<PlusOutlined />} onClick={() => setOpen(true)}>داشبورد تازه</Button>} />
      {body}
      <NewDashboard open={open} onClose={() => setOpen(false)} workspaceId={workspaceId} />
    </div>
  );
}

/** One widget. Its data leaves the screen (image, print) only as a sheet of the dashboard's Excel file would:
 * `output.canExport`; the image of its card (chart, table or pivot, with its title and narrative) is allowed and audited
 * by the server first (`logImage`). */
function WidgetView({ w, run, infographic, height, logImage }: {
  w: Widget; run?: WidgetRun; infographic: boolean; height: number; logImage: (widgetId: string) => Promise<unknown>;
}) {
  const ref = useRef<HTMLDivElement>(null);
  // a group clicked: its details in a drawer, drilled from the widget's own result (ReportView)
  const [drill, setDrill] = useState<DrillPoint | null>(null);
  if (w.type === "text") return <Card className="rpt-widget" size="small" title={w.title || undefined}><div className="rpt-widget-text">{w.text}</div></Card>;
  if (!run) return <Card className="rpt-widget" size="small" title={w.title}><Spin /></Card>;
  if (!run.ok || !run.output) return <Card className="rpt-widget" size="small" title={w.title}><Alert type="warning" showIcon title={run.error ?? "این بخش در دسترس نیست."} /></Card>;
  const out = run.output;
  const title = w.title || run.report?.title;
  const refused = !out.canExport && <div className="rpt-print-refused">{title ? `«${title}»: ` : ""}{NOT_PRINTED}</div>;
  const cls = out.canExport ? "rpt-widget" : "rpt-widget rpt-no-export";
  const fitting = fittingTypes(out.result);
  const wanted = w.type === "kpi" ? "kpi" : w.chart ?? run.report?.visual?.type ?? out.spec.chart ?? out.chart.type;
  const type = fitting.includes(wanted) ? wanted : out.chart.type;
  const details = (
    <Drawer open={!!drill} size={980} destroyOnHidden title={title} onClose={() => setDrill(null)}>
      {drill && <ReportView output={out} title={title} visual={{ ...run.report?.visual, type }} start={drill} />}
    </Drawer>
  );
  if (w.type === "kpi") return <>{refused}<div className={cls}><KpiTiles result={out.result} goals={run.report?.visual?.goals} onPoint={setDrill} /></div>{details}</>;
  const image = async () => {
    const card = ref.current;
    if (!card) return;
    try {
      await imageAfter(() => logImage(w.id), async () => saveBlob(await snapshotPng(card), `${title ?? "بخش"}.png`));
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <>
      {refused}
      <Card ref={ref} className={cls} size="small" title={title}
        extra={out.canExport && (
          <Button className="no-print" size="small" type="text" icon={<FileImageOutlined />} aria-label="تصویر این بخش" title="تصویر (PNG)" onClick={image} />
        )}>
        {out.result.warnings.map((x, i) => <Typography.Text key={i} type="secondary" style={{ fontSize: 12, display: "block" }}>{x}</Typography.Text>)}
        <ReportChart result={out.result} type={type} height={height} onPoint={setDrill}
          settings={{ measure: run.report?.visual?.measure, stacked: run.report?.visual?.stacked, goals: run.report?.visual?.goals, series: run.report?.visual?.series }} />
        {out.result.total != null && out.result.total > out.result.rows.length && run.report && (
          <Link className="no-print" to={`/reports/${run.report.id}`}>همهٔ ردیف‌ها</Link>
        )}
        {(w.type === "narrative" || infographic) && <div style={{ marginTop: 8 }}><NarrativeBox narrative={out.narrative} /></div>}
      </Card>
      {details}
    </>
  );
}

/** The time range a dashboard runs with: the viewer's choice, else the stored filter. «همهٔ زمان‌ها» is sent as such (a
 * missing range means «the stored one» to the server), so the widgets keep their own reports' ranges. */
export const runTimeRange = (effective: TimeRange | null): TimeRange => effective ?? { preset: "all" };

/** What the viewer has chosen (period and unit): the dashboard runs with it and its Excel file is made with it. */
export const dashboardInput = (effective: TimeRange | null, unitId?: string | null): DashboardInput => ({
  timeRange: runTimeRange(effective),
  filters: unitId ? [{ field: "@unit", op: "eq", value: unitId }] : undefined,
});

export function DashboardPage() {
  const { id } = useParams();
  const [params] = useSearchParams();
  const qc = useQueryClient();
  const nav = useNavigate();
  const dash = useQuery({ queryKey: ["dashboard", id], queryFn: () => reportsApi.dashboard(id!) });
  const [time, setTime] = useState<TimeRange | null | undefined>(undefined);
  const [unit, setUnit] = useState<Principal | null>(null);
  const [editing, setEditing] = useState(params.get("edit") === "1");
  const [draft, setDraft] = useState<Dashboard | null>(null);
  const [adding, setAdding] = useState(false);
  const [perm, setPerm] = useState(false);
  const [schedules, setSchedules] = useState(false);

  useEffect(() => { if (dash.data && editing && !draft) setDraft(structuredClone(dash.data)); }, [dash.data, editing]);
  const d = draft ?? dash.data;
  const storedTime = useMemo(() => (dash.data?.filters.find((f) => f.type === "time")?.value ?? null) as TimeRange | null, [dash.data]);
  const effectiveTime = time === undefined ? storedTime : time;
  const input = dashboardInput(effectiveTime, unit?.id);
  const run = useQuery({
    queryKey: ["dashboard-run", id, effectiveTime, unit?.id, dash.dataUpdatedAt],
    queryFn: () => reportsApi.runDashboard(id!, input),
    enabled: !!dash.data,
  });
  // the dashboard's own «خروجی و چاپ» (its Excel file, print and images); each widget's data by its output.canExport
  const canExport = !!run.data?.canExport;
  usePrintLog(canExport ? () => reportsApi.dashboardPrinted(id!, "print") : null);
  const print = async () => {
    try {
      await printAfter(() => reportsApi.dashboardPrinted(id!, "print"));
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const logImage = (widgetId: string) => reportsApi.dashboardPrinted(id!, "png", widgetId);
  // the whole dashboard as one image, as its print shows it (its title, every widget, a notice for data that may not leave)
  const sheet = useRef<HTMLDivElement>(null);
  const [imaging, setImaging] = useState(false);
  const image = async (name: string) => {
    const node = sheet.current;
    if (!node) return;
    setImaging(true);
    try {
      await imageAfter(() => reportsApi.dashboardPrinted(id!, "png"), async () => saveBlob(await snapshotPng(node), `${name}.png`));
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setImaging(false);
    }
  };
  const [exporting, setExporting] = useState(false);
  const exportExcel = async () => {
    setExporting(true);
    try {
      await reportsApi.exportDashboard(id!, input);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setExporting(false);
    }
  };
  const reports = useQuery({ queryKey: ["reports", d?.workspaceId ?? "all", ""], queryFn: () => reportsApi.list(d?.workspaceId), enabled: editing && !!d });

  if (dash.isLoading) return <div className="page"><Spin /></div>;
  if (!d) return <div className="page">{refusedSecurable(dash.error) ? <AccessDenied error={dash.error} /> : <Alert type="error" title={errorMessage(dash.error)} />}</div>;
  const manage = d.permissions.includes("manage_reports");
  const infographic = d.kind === "infographic";
  const runs = new Map((run.data?.widgets ?? []).map((w) => [w.id, w]));
  const theme = d.settings?.theme ?? "blue";
  const setD = (patch: Partial<Dashboard>) => setDraft({ ...d, ...patch });
  const move = (i: number, by: number) => {
    const list = [...d.layout];
    const [w] = list.splice(i, 1);
    list.splice(Math.max(0, Math.min(list.length, i + by)), 0, w);
    setD({ layout: list });
  };
  const save = async () => {
    try {
      await reportsApi.updateDashboard(d.id, { title: d.title, description: d.description, kind: d.kind, layout: d.layout, filters: d.filters, settings: d.settings });
      message.success("داشبورد ذخیره شد.");
      setDraft(null);
      setEditing(false);
      qc.invalidateQueries({ queryKey: ["dashboard", id] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const presetValue = effectiveTime?.preset ?? (effectiveTime ? "custom" : "all");
  const periodLabel = effectiveTime ? PRESETS.find((p) => p.value === effectiveTime.preset)?.label : "همهٔ زمان‌ها";

  const widgets = d.layout.map((w, i) => (
    <Col key={w.id} xs={24} lg={w.span}>
      {editing && (
        <Space className="no-print" style={{ marginBottom: 4 }} wrap>
          <Tag>{WIDGET_TYPES.find((t) => t.value === w.type)?.label}</Tag>
          <Select size="small" value={w.span} options={SPANS} onChange={(v) => setD({ layout: d.layout.map((x) => (x.id === w.id ? { ...x, span: v } : x)) })} />
          {w.type !== "text" && w.type !== "kpi" && (
            <Select size="small" style={{ width: 130 }} allowClear placeholder="نمودار گزارش" value={w.chart ?? undefined}
              options={Object.entries(CHART_NAMES).map(([value, label]) => ({ value, label }))}
              onChange={(v) => setD({ layout: d.layout.map((x) => (x.id === w.id ? { ...x, chart: v ?? null } : x)) })} />
          )}
          <Button size="small" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => move(i, -1)} />
          <Button size="small" icon={<ArrowDownOutlined />} disabled={i === d.layout.length - 1} onClick={() => move(i, 1)} />
          <Button size="small" danger icon={<DeleteOutlined />} onClick={() => setD({ layout: d.layout.filter((x) => x.id !== w.id) })} />
        </Space>
      )}
      <WidgetView w={w} run={runs.get(w.id)} infographic={infographic} height={w.height ?? (w.span >= 16 ? 340 : 280)} logImage={logImage} />
    </Col>
  ));

  return (
    <div className="page">
      <div className="no-print">
        <PageHeader
          title={editing ? <Input value={d.title} onChange={(e) => setD({ title: e.target.value })} style={{ maxWidth: 420 }} /> : d.title}
          subtitle={!infographic ? d.description : undefined}
          actions={
            <Space wrap>
              {editing && <Button type="primary" icon={<SaveOutlined />} onClick={save}>ذخیره</Button>}
              {editing && <Button icon={<PlusOutlined />} onClick={() => setAdding(true)}>افزودن بخش</Button>}
              {manage && !editing && <Button icon={<EditOutlined />} onClick={() => { setDraft(structuredClone(dash.data!)); setEditing(true); }}>ویرایش</Button>}
              {editing && <Button onClick={() => { setDraft(null); setEditing(false); }}>انصراف</Button>}
              {canExport && <Button icon={<FileImageOutlined />} loading={imaging} disabled={run.isFetching} onClick={() => image(d.title)}>تصویر</Button>}
              {canExport && <Button icon={<PrinterOutlined />} onClick={print}>چاپ / PDF</Button>}
              {canExport && <Button icon={<FileExcelOutlined />} loading={exporting} onClick={exportExcel}>اکسل</Button>}
              {manage && !editing && <Button icon={<ClockCircleOutlined />} onClick={() => setSchedules(true)} />}
              {d.permissions.includes("manage_permissions") && !editing && <Button icon={<LockOutlined />} onClick={() => setPerm(true)} />}
              {!d.permissions.includes("manage_permissions") && <RequestAccessButton securableId={d.securableId} compact />}
              {manage && !editing && (
                <Popconfirm title="این داشبورد حذف شود؟" onConfirm={async () => { await reportsApi.removeDashboard(d.id); nav("/dashboards"); }}>
                  <Button danger icon={<DeleteOutlined />} />
                </Popconfirm>
              )}
            </Space>
          }
        />
        <Space wrap style={{ marginBottom: 16 }}>
          <span>بازهٔ زمانی:</span>
          <Select style={{ minWidth: 160 }} value={presetValue}
            options={[{ value: "all", label: "همهٔ زمان‌ها" }, ...PRESETS.filter((p) => p.value !== "last_n" && p.value !== "custom")]}
            onChange={(v) => {
              const next = v === "all" ? null : { preset: v };
              setTime(next);
              if (editing) setD({ filters: [...d.filters.filter((f) => f.type !== "time"), ...(next ? [{ type: "time" as const, value: next }] : [])] });
            }} />
          <span>واحد:</span>
          <div style={{ minWidth: 220 }}><PrincipalPicker types={["org_unit"]} value={unit} onChange={setUnit} placeholder="همهٔ واحدها" /></div>
          {editing && (
            <>
              <Segmented value={d.kind} options={[{ value: "dashboard", label: "داشبورد" }, { value: "infographic", label: "اینفوگرافیک" }]} onChange={(v) => setD({ kind: v as any })} />
              {d.kind === "infographic" && <Select style={{ width: 150 }} value={theme} options={THEMES} onChange={(v) => setD({ settings: { ...d.settings, theme: v } })} />}
            </>
          )}
        </Space>
        {editing && d.kind === "infographic" && (
          <Input style={{ marginBottom: 16 }} placeholder="زیرعنوان اینفوگرافیک" value={d.settings?.subtitle ?? ""} onChange={(e) => setD({ settings: { ...d.settings, subtitle: e.target.value } })} />
        )}
        <DeliveredFile file={params.get("file")} />
      </div>
      {run.error && <Alert type="error" title={errorMessage(run.error)} />}
      {!canExport && d.layout.length > 0 && <div className="rpt-print-refused">این داشبورد بدون دسترسی «خروجی و چاپ» چاپ نمی‌شود.</div>}
      <div ref={sheet} className={canExport ? undefined : "rpt-no-export"}>
        {!infographic && d.layout.length > 0 && (
          <div className="rpt-print-title">
            <h2>{d.title}</h2>
            <Typography.Text type="secondary">
              {[periodLabel, unit?.name, `تهیه‌شده در ${formatJalali(new Date(), true)}`].filter(Boolean).join(" · ")}
            </Typography.Text>
          </div>
        )}
        {d.layout.length === 0 ? (
          <Empty description={manage ? "با «ویرایش» و «افزودن بخش» گزارش‌های ذخیره‌شده را به این داشبورد بیاورید." : "این داشبورد هنوز بخشی ندارد."} />
        ) : infographic ? (
          <div className={`rpt-infographic theme-${theme}`}>
            <div className="rpt-infographic-head">
              <h2>{d.title}</h2>
              <div className="sub">{d.settings?.subtitle || d.description || periodLabel}</div>
            </div>
            <div className="rpt-body"><Row gutter={[20, 20]}>{widgets}</Row></div>
            <Typography.Paragraph type="secondary" style={{ fontSize: 12, padding: "12px 20px 0" }}>تهیه‌شده در {formatJalali(new Date(), true)} · اعداد از داده‌های سامانه</Typography.Paragraph>
          </div>
        ) : (
          <Spin spinning={run.isFetching}><Row gutter={[16, 16]}>{widgets}</Row></Spin>
        )}
      </div>
      <AddWidget open={adding} onClose={() => setAdding(false)} reports={(reports.data ?? []).map((r) => ({ value: r.id, label: r.title }))}
        onAdd={(w) => { setD({ layout: [...d.layout, w] }); setAdding(false); }} />
      <PermissionsPanel securableId={d.securableId} open={perm} onClose={() => setPerm(false)} title={`دسترسی‌های «${d.title}»`} />
      <SchedulesDrawer open={schedules} onClose={() => setSchedules(false)} dashboardId={d.id} />
    </div>
  );
}

function AddWidget({ open, onClose, reports, onAdd }: { open: boolean; onClose: () => void; reports: { value: string; label: string }[]; onAdd: (w: Widget) => void }) {
  return (
    <Modal title="افزودن بخش" open={open} onCancel={onClose} footer={null} destroyOnHidden>
      {/* the form lives as long as the dialog is open: the previous widget's title and report never carry over */}
      <AddWidgetForm reports={reports} onAdd={onAdd} />
    </Modal>
  );
}

function AddWidgetForm({ reports, onAdd }: { reports: { value: string; label: string }[]; onAdd: (w: Widget) => void }) {
  const [form] = Form.useForm();
  const type = Form.useWatch("type", form);
  return (
    <Form form={form} layout="vertical" initialValues={{ type: "report", span: 12 }}
      onFinish={(v) => onAdd({ id: Math.random().toString(36).slice(2, 10), type: v.type, reportId: v.reportId, span: v.span, title: v.title || null, text: v.text || null })}>
      <Form.Item name="type" label="نوع"><Segmented options={WIDGET_TYPES} /></Form.Item>
      {type !== "text" && (
        <Form.Item name="reportId" label="گزارش" rules={[{ required: true }]} extra={reports.length === 0 ? "ابتدا در «گزارش‌ساز هوشمند» گزارشی بسازید و در همین فضای کاری ذخیره کنید." : undefined}>
          <Select showSearch optionFilterProp="label" options={reports} />
        </Form.Item>
      )}
      {type === "text" && <Form.Item name="text" label="متن" rules={[{ required: true }]}><Input.TextArea rows={4} /></Form.Item>}
      <Form.Item name="title" label="عنوان (اختیاری)"><Input /></Form.Item>
      <Form.Item name="span" label="پهنا"><Select options={SPANS} /></Form.Item>
      <Button type="primary" htmlType="submit" block>افزودن</Button>
    </Form>
  );
}
