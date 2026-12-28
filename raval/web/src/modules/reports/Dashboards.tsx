import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { Alert, AutoComplete, Button, Card, Col, Drawer, Empty, Form, Input, Modal, Popconfirm, Row, Segmented, Select, Space, Spin, Tag, Typography, message } from "antd";
import {
  ArrowDownOutlined, ArrowUpOutlined, ClockCircleOutlined, DeleteOutlined, EditOutlined, FileExcelOutlined, FileImageOutlined, FilePdfOutlined,
  PlusOutlined, PrinterOutlined, SaveOutlined, SettingOutlined,
} from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate, useParams, useSearchParams } from "react-router";
import { errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, RequestAccessButton, refusedSecurable } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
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
import { chartSettings } from "./visual";
import { useReportWorkspaces } from "./ReportsPage";
import { FIGURE_ICONS, FigureView, ICON_COUNT_OPTIONS, ICON_OPTIONS, PLACEHOLDER_NAMES } from "./Infographic";
import {
  CANVASES, canvasOf, defaultIcon, groupKey, groupLabels, isFigure, MAX_TEXT, pageTypedProblem, px, textProblem, titleField, typedProblem, type Canvas,
} from "./figures";

const THEMES = [
  { value: "blue", label: "آبی" },
  { value: "green", label: "سبز" },
  { value: "violet", label: "بنفش" },
  { value: "orange", label: "نارنجی" },
  { value: "gray", label: "خاکستری (چاپ)" },
];
const SPANS = [{ value: 6, label: "یک‌چهارم" }, { value: 8, label: "یک‌سوم" }, { value: 12, label: "نیمه" }, { value: 16, label: "دوسوم" }, { value: 24, label: "تمام عرض" }];
const WIDGET_TYPES = [
  {
    label: "نمودار و متن",
    options: [{ value: "report", label: "نمودار" }, { value: "kpi", label: "کارت عدد" }, { value: "narrative", label: "نمودار با شرح" }, { value: "text", label: "متن" }],
  },
  {
    label: "عددهای اینفوگرافیک",
    options: [{ value: "stat", label: "عدد با نماد" }, { value: "pictogram", label: "نمادنگار" }, { value: "compare", label: "مقایسهٔ دوتایی" }, { value: "callout", label: "متن با عدد" }],
  },
];
const TYPE_NAMES: Record<string, string> = Object.fromEntries(WIDGET_TYPES.flatMap((g) => g.options.map((o) => [o.value, o.label])));
/** «آزاد»: as wide as the screen; else a page of fixed size (its print and its image are that page). */
const CANVAS_OPTIONS = [{ value: "free", label: "اندازهٔ آزاد" }, ...CANVASES.map((c) => ({ value: c.name, label: c.label }))];

/** How a widget's report is run: a number (tiles, an infographic's numbers) or a chart. */
const runKind = (w: Widget) => (w.type === "kpi" || isFigure(w.type) ? "number" : w.type === "text" ? "text" : "chart");

/** The browser prints an infographic on a fixed canvas on a page of that size, without margins (its image is that page too). */
function usePageSize(canvas: Canvas | null) {
  useEffect(() => {
    if (!canvas) return;
    const style = document.createElement("style");
    style.dataset.rptCanvas = canvas.name;
    style.textContent = `@media print { @page { size: ${canvas.width}mm ${canvas.height}mm; margin: 0; } }`;
    document.head.appendChild(style);
    return () => style.remove();
  }, [canvas]);
}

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

/** What a widget says when the viewer may not read its report or its data (the server's dashboard PDF says the same). */
const UNAVAILABLE = "دادهٔ این ابزارک برای شما در دسترس نیست";

/** A widget refused for the viewer (403, or 404: the server answers so for a report or data they may not read) — not an
 * error of the dashboard; anything else that keeps it from running is one, a widget broken for everyone among them (410
 * "widget_broken": its report deleted, or its form gone). */
const unavailable = (run: WidgetRun) => run.status === 403 || run.status === 404;

/** One widget. Its data leaves the screen (image, print) only as a sheet of the dashboard's Excel file would:
 * `output.canExport`; the image of its card (chart, table or pivot, with its title and narrative) is allowed and audited
 * by the server first (`logImage`). */
function WidgetView({ w, run, pending, infographic, height, logImage }: {
  w: Widget; run?: WidgetRun; pending: boolean; infographic: boolean; height: number; logImage: (widgetId: string) => Promise<unknown>;
}) {
  const ref = useRef<HTMLDivElement>(null);
  // a group clicked: its details in a drawer, drilled from the widget's own result (ReportView)
  const [drill, setDrill] = useState<DrillPoint | null>(null);
  if (w.type === "text") return <Card className="rpt-widget" size="small" title={w.title || undefined}><div className="rpt-widget-text">{w.text}</div></Card>;
  // in the editor, a widget added or given another report shows once the dashboard is saved and run again (`pending`
  // otherwise: while its run comes)
  if (!run) return <Card className="rpt-widget" size="small" title={w.title}>{pending ? <Spin /> : <Typography.Text type="secondary">پس از «ذخیره» نشان داده می‌شود.</Typography.Text>}</Card>;
  // a widget whose report or data the viewer may not read is no error of the dashboard: a quiet note, as in its PDF
  if (!run.ok && unavailable(run)) return <Card className="rpt-widget" size="small" title={w.title}><Typography.Text type="secondary">{UNAVAILABLE}</Typography.Text></Card>;
  if (!run.ok || !run.output) return <Card className="rpt-widget" size="small" title={w.title}><Alert type="warning" showIcon title={run.error ?? "این بخش در دسترس نیست."} /></Card>;
  const out = run.output;
  const title = w.title || run.report?.title;
  const refused = !out.canExport && <div className="rpt-print-refused">{title ? `«${title}»: ` : ""}{NOT_PRINTED}</div>;
  const cls = out.canExport ? "rpt-widget" : "rpt-widget rpt-no-export";
  // an infographic's number: read from the viewer's own result of its report
  if (isFigure(w.type)) return <>{refused}<div className={`${cls} rpt-figure`}><FigureView w={w} result={out.result} /></div></>;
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
        <ReportChart result={out.result} type={type} height={height} onPoint={setDrill} settings={chartSettings(run.report?.visual)} />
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
  // the widget dialog: a new widget (no widget) or one of the draft's
  const [dialog, setDialog] = useState<{ widget?: Widget } | null>(null);
  // the editor's own run of a widget's report, by widget, until the dashboard is saved (and for the period and unit it was run for)
  const [previews, setPreviews] = useState<Record<string, { input: string; run: WidgetRun }>>({});
  const [perm, setPerm] = useState(false);
  const [schedules, setSchedules] = useState(false);

  useEffect(() => { if (dash.data && editing && !draft) setDraft(structuredClone(dash.data)); }, [dash.data, editing]);
  const d = draft ?? dash.data;
  const storedTime = useMemo(() => (dash.data?.filters.find((f) => f.type === "time")?.value ?? null) as TimeRange | null, [dash.data]);
  const effectiveTime = time === undefined ? storedTime : time;
  const input = dashboardInput(effectiveTime, unit?.id);
  const inputKey = JSON.stringify(input);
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
  // an infographic on a fixed canvas: its page, its print on a page of that size and its image of exactly that page
  const canvas = d?.kind === "infographic" ? canvasOf(d.settings?.canvas) : null;
  usePageSize(canvas);
  const canvasRef = useRef<HTMLDivElement>(null);
  const canvasBody = useRef<HTMLDivElement>(null);
  const [overflowing, setOverflowing] = useState(false);
  useLayoutEffect(() => {
    const body = canvasBody.current;
    const over = !!body && body.scrollHeight > body.clientHeight + 1;
    if (over !== overflowing) setOverflowing(over);
  });
  // the whole dashboard as one image, as its print shows it (its title, every widget, a notice for data that may not leave);
  // an infographic on a canvas as that page, at print sharpness
  const sheet = useRef<HTMLDivElement>(null);
  const [imaging, setImaging] = useState(false);
  const image = async (name: string) => {
    const page = canvasRef.current;
    const node = page ?? sheet.current;
    if (!node) return;
    setImaging(true);
    try {
      await imageAfter(() => reportsApi.dashboardPrinted(id!, "png"), async () =>
        saveBlob(await snapshotPng(node, page ? { padding: 0, scale: 3 } : undefined), `${name}.png`));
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
  // the PDF made on the server: the period and unit chosen here, every widget drawn as on the screen
  const [pdfing, setPdfing] = useState(false);
  const exportPdf = async () => {
    setPdfing(true);
    try {
      await reportsApi.dashboardPdf(id!, input);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setPdfing(false);
    }
  };
  const reports = useQuery({ queryKey: ["reports", d?.workspaceId ?? "all", ""], queryFn: () => reportsApi.list(d?.workspaceId), enabled: editing && !!d });

  if (dash.isLoading) return <div className="page"><Spin /></div>;
  if (!d) return <div className="page">{refusedSecurable(dash.error) ? <AccessDenied error={dash.error} /> : <Alert type="error" title={errorMessage(dash.error)} />}</div>;
  const manage = d.permissions.includes("manage_reports");
  const infographic = d.kind === "infographic";
  // what the page types that its numbers should come from (the server refuses to save it)
  const typedOnPage = editing ? pageTypedProblem(d) : null;
  const runs = new Map((run.data?.widgets ?? []).map((w) => [w.id, w]));
  const stored = new Map((dash.data?.layout ?? []).map((w) => [w.id, w]));
  /** What a widget shows: the editor's run of its report, else the dashboard's run when the widget reads the same report so. */
  const runOf = (w: Widget) => {
    const preview = previews[w.id];
    if (preview && preview.input === inputKey) return preview.run;
    const s = stored.get(w.id);
    return s && s.reportId === w.reportId && runKind(s) === runKind(w) ? runs.get(w.id) : undefined;
  };
  const theme = d.settings?.theme ?? "blue";
  const setD = (patch: Partial<Dashboard>) => setDraft({ ...d, ...patch });
  const move = (i: number, by: number) => {
    const list = [...d.layout];
    const [w] = list.splice(i, 1);
    list.splice(Math.max(0, Math.min(list.length, i + by)), 0, w);
    setD({ layout: list });
  };
  const stopEditing = () => {
    setDraft(null);
    setPreviews({});
    setEditing(false);
  };
  const save = async () => {
    try {
      await reportsApi.updateDashboard(d.id, { title: d.title, description: d.description, kind: d.kind, layout: d.layout, filters: d.filters, settings: d.settings });
      message.success("داشبورد ذخیره شد.");
      stopEditing();
      qc.invalidateQueries({ queryKey: ["dashboard", id] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const saveWidget = (w: Widget, preview?: WidgetRun) => {
    const editingOne = d.layout.some((x) => x.id === w.id);
    setD({ layout: editingOne ? d.layout.map((x) => (x.id === w.id ? w : x)) : [...d.layout, w] });
    if (preview) setPreviews({ ...previews, [w.id]: { input: inputKey, run: preview } });
    setDialog(null);
  };
  const presetValue = effectiveTime?.preset ?? (effectiveTime ? "custom" : "all");
  const periodLabel = effectiveTime ? PRESETS.find((p) => p.value === effectiveTime.preset)?.label : "همهٔ زمان‌ها";

  const widgets = d.layout.map((w, i) => (
    <Col key={w.id} {...(canvas ? { span: w.span } : { xs: 24, lg: w.span })}>
      {editing && (
        <Space className="no-print" style={{ marginBottom: 4 }} wrap>
          <Tag>{TYPE_NAMES[w.type]}</Tag>
          <Select size="small" value={w.span} options={SPANS} onChange={(v) => setD({ layout: d.layout.map((x) => (x.id === w.id ? { ...x, span: v } : x)) })} />
          {w.type !== "text" && w.type !== "kpi" && !isFigure(w.type) && (
            <Select size="small" style={{ width: 130 }} allowClear placeholder="نمودار گزارش" value={w.chart ?? undefined}
              options={Object.entries(CHART_NAMES).map(([value, label]) => ({ value, label }))}
              onChange={(v) => setD({ layout: d.layout.map((x) => (x.id === w.id ? { ...x, chart: v ?? null } : x)) })} />
          )}
          <Button size="small" icon={<SettingOutlined />} aria-label="ویرایش بخش" title="ویرایش بخش" onClick={() => setDialog({ widget: w })} />
          <Button size="small" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => move(i, -1)} />
          <Button size="small" icon={<ArrowDownOutlined />} disabled={i === d.layout.length - 1} onClick={() => move(i, 1)} />
          <Button size="small" danger icon={<DeleteOutlined />} onClick={() => setD({ layout: d.layout.filter((x) => x.id !== w.id) })} />
        </Space>
      )}
      <WidgetView w={w} run={runOf(w)} pending={run.isFetching || !editing} infographic={infographic} height={w.height ?? (w.span >= 16 ? 340 : 280)} logImage={logImage} />
    </Col>
  ));
  const head = (
    <div className="rpt-infographic-head">
      <h2>{d.title}</h2>
      <div className="sub">{d.settings?.subtitle || d.description || periodLabel}</div>
    </div>
  );
  const made = <Typography.Paragraph className="rpt-infographic-foot" type="secondary">تهیه‌شده در {formatJalali(new Date(), true)} · اعداد از داده‌های سامانه</Typography.Paragraph>;

  return (
    <div className="page">
      <div className="no-print">
        <PageHeader
          title={editing ? <Input value={d.title} onChange={(e) => setD({ title: e.target.value })} style={{ maxWidth: 420 }} /> : d.title}
          subtitle={!infographic ? d.description : undefined}
          actions={
            <Space wrap>
              {editing && <Button type="primary" icon={<SaveOutlined />} onClick={save}>ذخیره</Button>}
              {editing && <Button icon={<PlusOutlined />} onClick={() => setDialog({})}>افزودن بخش</Button>}
              {manage && !editing && <Button icon={<EditOutlined />} onClick={() => { setDraft(structuredClone(dash.data!)); setEditing(true); }}>ویرایش</Button>}
              {editing && <Button onClick={stopEditing}>انصراف</Button>}
              {canExport && <Button icon={<FileImageOutlined />} loading={imaging} disabled={run.isFetching} onClick={() => image(d.title)}>تصویر</Button>}
              {canExport && <Button icon={<FilePdfOutlined />} loading={pdfing} disabled={run.isFetching} onClick={exportPdf}>PDF</Button>}
              {canExport && <Button icon={<PrinterOutlined />} onClick={print}>چاپ</Button>}
              {canExport && <Button icon={<FileExcelOutlined />} loading={exporting} onClick={exportExcel}>اکسل</Button>}
              {manage && !editing && <Button icon={<ClockCircleOutlined />} onClick={() => setSchedules(true)} />}
              {d.permissions.includes("manage_permissions") && !editing && <PermissionsButton item="dashboard" onClick={() => setPerm(true)} />}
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
              {d.kind === "infographic" && (
                <Select style={{ width: 150 }} aria-label="اندازهٔ صفحه" value={d.settings?.canvas ?? "free"} options={CANVAS_OPTIONS}
                  onChange={(v) => setD({ settings: { ...d.settings, canvas: v === "free" ? null : v } })} />
              )}
            </>
          )}
        </Space>
        {editing && d.kind === "infographic" && (
          <Input style={{ marginBottom: 16 }} placeholder="زیرعنوان اینفوگرافیک" value={d.settings?.subtitle ?? ""} onChange={(e) => setD({ settings: { ...d.settings, subtitle: e.target.value } })} />
        )}
        {typedOnPage && <Alert style={{ marginBottom: 16 }} type="error" showIcon title={typedOnPage} />}
        {editing && canvas && overflowing && (
          <Alert style={{ marginBottom: 16 }} type="warning" showIcon
            title={`بخش‌ها از صفحهٔ «${canvas.label}» بیرون زده‌اند و در چاپ و تصویر نمی‌آیند؛ بخشی را کوتاه‌تر یا باریک‌تر کنید یا بردارید.`} />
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
        ) : infographic && canvas ? (
          <div className="rpt-canvas-scroll">
            <div ref={canvasRef} className={`rpt-infographic theme-${theme} rpt-canvas`} data-canvas={canvas.name}
              style={{ width: px(canvas.width), height: px(canvas.height) }}>
              {head}
              <div ref={canvasBody} className="rpt-body"><Row gutter={[16, 16]}>{widgets}</Row></div>
              {made}
            </div>
          </div>
        ) : infographic ? (
          <div className={`rpt-infographic theme-${theme}`}>
            {head}
            <div className="rpt-body"><Row gutter={[20, 20]}>{widgets}</Row></div>
            {made}
          </div>
        ) : (
          <Spin spinning={run.isFetching}><Row gutter={[16, 16]}>{widgets}</Row></Spin>
        )}
      </div>
      <Modal title={dialog?.widget ? "ویرایش بخش" : "افزودن بخش"} open={!!dialog} onCancel={() => setDialog(null)} footer={null} destroyOnHidden width={620}>
        {/* the form lives as long as the dialog is open: the previous widget's title and report never carry over */}
        {dialog && (
          <WidgetForm widget={dialog.widget} reports={(reports.data ?? []).map((r) => ({ value: r.id, label: r.title }))} infographic={infographic}
            input={{ timeRange: effectiveTime ?? undefined, filters: input.filters }} onSave={saveWidget} />
        )}
      </Modal>
      <PermissionsPanel securableId={d.securableId} open={perm} onClose={() => setPerm(false)} title={`دسترسی‌های «${d.title}»`} />
      <SchedulesDrawer open={schedules} onClose={() => setSchedules(false)} dashboardId={d.id} />
    </div>
  );
}

/** A widget as the form makes it: only the fields of its type (an infographic's number reads its report as the viewer sees it). */
export function widgetFrom(v: any, widget?: Widget): Widget {
  const type: Widget["type"] = v.type ?? widget?.type ?? "report";
  const figure = isFigure(type);
  const trimmed = (s: unknown) => (typeof s === "string" && s.trim() ? s.trim() : null);
  return {
    id: widget?.id ?? Math.random().toString(36).slice(2, 10),
    type,
    reportId: type === "text" ? undefined : v.reportId,
    span: v.span ?? widget?.span ?? 12,
    title: trimmed(v.title),
    height: widget?.height ?? null,
    text: type === "text" || type === "callout" ? trimmed(v.text) : null,
    chart: type === "report" || type === "narrative" ? widget?.chart ?? null : null,
    ...(figure && {
      measure: v.measure || null,
      row: trimmed(v.row),
      other: type === "compare" ? trimmed(v.other) : null,
      icon: type === "stat" || type === "pictogram" ? v.icon || defaultIcon(type) : null,
      icons: type === "pictogram" ? v.icons ?? 10 : null,
    }),
  };
}

/** The widget dialog's form: its type and report, and for an infographic's number what of the report it reads — chosen from
 * the report's own result as the editor sees it, which the dialog shows the widget with before it is added. A number's title,
 * and on an infographic every title and text, types no number but a year (its numbers come from its reports). */
function WidgetForm({ widget, reports, input, infographic, onSave }: {
  widget?: Widget; reports: { value: string; label: string }[]; input: { timeRange?: TimeRange; filters?: any }; infographic: boolean;
  onSave: (w: Widget, preview?: WidgetRun) => void;
}) {
  const [form] = Form.useForm();
  const values = Form.useWatch((all) => all, form) ?? {};
  const type: Widget["type"] = values.type ?? widget?.type ?? "report";
  const reportId: string | undefined = values.reportId ?? (type !== "text" ? widget?.reportId : undefined);
  const figure = isFigure(type);
  const preview = useQuery({
    queryKey: ["widget-preview", reportId, input],
    queryFn: () => reportsApi.run(reportId!, { ...input, chart: "kpi" }),
    enabled: figure && !!reportId,
  });
  const result = preview.data?.result;
  const measures = (result?.columns ?? []).filter((c) => c.role === "measure" && c.format !== "date" && c.type !== "date");
  const groupOptions = result ? groupLabels(result).map((g) => ({ value: g })) : [];
  const findGroup = (typed: string, option?: { value: string }) => groupKey(option?.value).includes(groupKey(typed));
  const typed = (where: string) => ({
    validator: async (_: unknown, v: string | undefined) => {
      const problem = typedProblem(v, where);
      if (problem) throw new Error(problem);
    },
  });
  const insert = (token: string) => {
    form.setFieldValue("text", `${form.getFieldValue("text") ?? ""}${token}`);
    form.validateFields(["text"]).catch(() => {});
  };
  const initial = widget
    ? { ...widget, measure: widget.measure ?? undefined, row: widget.row ?? undefined, other: widget.other ?? undefined, icon: widget.icon ?? undefined, icons: widget.icons ?? 10 }
    : { type: "report", span: 12, icons: 10 };
  const draft = widgetFrom({ ...initial, ...values }, widget);
  const submit = (v: any) => {
    const w = widgetFrom(v, widget);
    const output = isFigure(w.type) && preview.data && w.reportId === reportId ? preview.data : undefined;
    onSave(w, output && { id: w.id, ok: true, report: { id: w.reportId!, title: output.extra?.title ?? "", visual: output.extra?.visual ?? {} }, output });
  };
  return (
    <Form form={form} layout="vertical" initialValues={initial} onFinish={submit}>
      <Form.Item name="type" label="نوع"><Select virtual={false} options={WIDGET_TYPES} /></Form.Item>
      {type !== "text" && (
        <Form.Item name="reportId" label="گزارش" rules={[{ required: true }]} extra={reports.length === 0 ? "ابتدا در «گزارش‌ساز هوشمند» گزارشی بسازید و در همین فضای کاری ذخیره کنید." : undefined}>
          <Select showSearch optionFilterProp="label" options={reports} />
        </Form.Item>
      )}
      {figure && (
        <>
          <Form.Item name="measure" label="سنجه">
            <Select allowClear placeholder="نخستین سنجهٔ گزارش" options={measures.map((m) => ({ value: m.key, label: m.label }))} />
          </Form.Item>
          <Form.Item name="row" label={type === "compare" ? "گروه نخست" : "گروه"} extra={type === "pictogram" ? "سهم این گروه از کل نشان داده می‌شود." : undefined}>
            <AutoComplete allowClear placeholder="کل" options={groupOptions} filterOption={findGroup} />
          </Form.Item>
          {type === "compare" && (
            <Form.Item name="other" label="گروه دوم">
              <AutoComplete allowClear placeholder="دورهٔ قبل" options={groupOptions} filterOption={findGroup} />
            </Form.Item>
          )}
          {(type === "stat" || type === "pictogram") && (
            <Form.Item name="icon" label="نماد">
              <Select showSearch virtual={false} optionFilterProp="title" placeholder={FIGURE_ICONS[defaultIcon(type)].label} options={ICON_OPTIONS} />
            </Form.Item>
          )}
          {type === "pictogram" && <Form.Item name="icons" label="تعداد نمادها"><Select options={ICON_COUNT_OPTIONS} /></Form.Item>}
          {type === "callout" && (
            <Form.Item name="text" label="متن"
              rules={[{ validator: async (_, v) => { const problem = textProblem(v); if (problem) throw new Error(problem); } }]}
              extra={
                <Space size={[4, 4]} wrap className="rpt-placeholders">
                  {PLACEHOLDER_NAMES.map(([token, name]) => (
                    <Button key={token} size="small" type="dashed" onClick={() => insert(token)}>{name} <span className="ltr">{token}</span></Button>
                  ))}
                </Space>
              }>
              <Input.TextArea rows={3} maxLength={MAX_TEXT} placeholder="{value} وام در {period} ثبت شد؛ {share:تهران} در تهران." />
            </Form.Item>
          )}
        </>
      )}
      {type === "text" && (
        <Form.Item name="text" label="متن" rules={[{ required: true }, ...(infographic ? [typed("متن")] : [])]}><Input.TextArea rows={4} /></Form.Item>
      )}
      <Form.Item name="title" label={type === "stat" ? "برچسب (اختیاری)" : "عنوان (اختیاری)"} rules={figure || infographic ? [typed(titleField(type))] : []}>
        <Input />
      </Form.Item>
      <Form.Item name="span" label="پهنا"><Select options={SPANS} /></Form.Item>
      {figure && reportId && (
        <div className="rpt-figure-preview" aria-label="پیش‌نمایش">
          {preview.isLoading ? <Spin /> : preview.error ? <Alert type="warning" showIcon title={errorMessage(preview.error)} /> : result && <FigureView w={draft} result={result} />}
        </div>
      )}
      <Button type="primary" htmlType="submit" block>{widget ? "ثبت" : "افزودن"}</Button>
    </Form>
  );
}
