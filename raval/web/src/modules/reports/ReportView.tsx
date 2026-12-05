import { useEffect, useRef, useState } from "react";
import { Alert, Button, Card, Collapse, Dropdown, Select, Space, Spin, Tag, Tooltip, Typography, message } from "antd";
import { AimOutlined, BulbOutlined, DownloadOutlined, FileExcelOutlined, FileImageOutlined, PrinterOutlined } from "@ant-design/icons";
import { errorMessage } from "@/app/api";
import { faNum } from "@/lib/persian";
import { downloadPost, reportsApi, saveBlob, type ListPage, type NarrativeResult, type PrintFormat, type QueryResult, type ReportOutput, type Visual } from "./api";
import { CHART_NAMES, measures as measuresOf } from "./format";
import { listPaging } from "./list";
import { combines, fittingTypes, type ChartSettings } from "./charts/options";
import { pivotModel } from "./charts/pivot";
import { snapshotPng } from "./charts/snapshot";
import { imageAfter, printAfter, usePrintLog } from "./print";
import { ReportChart, ResultTable } from "./charts/ReportChart";
import { GoalEditor } from "./GoalEditor";
import { SeriesEditor } from "./SeriesEditor";
import { measuresKey } from "./visual";

/** The measure choice of a chart that draws every measure (on two axes for two units). */
const ALL = "*";

/** Facts as a short list, or the model's rewrite once its numbers were checked against the data. */
export function NarrativeBox({ narrative, onPolish, polishing }: { narrative: NarrativeResult; onPolish?: () => void; polishing?: boolean }) {
  if (!narrative.facts.length && !narrative.text) return null;
  return (
    <div className="rpt-narrative">
      <Space style={{ marginBottom: 4 }} wrap>
        <Typography.Text strong>خلاصه</Typography.Text>
        {narrative.polished && <Tag color="blue">بازنویسی با هوش مصنوعی · اعداد با داده بررسی شد</Tag>}
        {onPolish && !narrative.polished && (
          <Button className="no-print" size="small" type="link" icon={<BulbOutlined />} loading={polishing} onClick={onPolish}>متن روان‌تر</Button>
        )}
      </Space>
      {narrative.polished ? (
        <div>{narrative.text}</div>
      ) : (
        <ul>{narrative.facts.map((f, i) => <li key={i}>{f.text}</li>)}</ul>
      )}
      {narrative.note && <Typography.Text type="secondary" style={{ fontSize: 12 }}>{narrative.note}</Typography.Text>}
    </div>
  );
}

/**
 * A report result: chart (any fitting type), narrative, data table, and exports — a PNG of the whole card as its print
 * shows it (charts/snapshot.ts), PDF through the browser's print, Excel from the server (the saved report's own export,
 * or the ad-hoc spec). Exports are offered only when the output may leave the screen (`canExport`); a print or image is
 * allowed and audited by the server first, and without the right the card prints as a notice only. The measures' goals
 * (`visual.goals`) colour the tiles, the gauge and the table's cells; whoever may change the visual sets them («هدف»). A
 * bar, line or area chart of one grouping draws every measure — two units on two value axes — each as bars or a line
 * («سری‌ها», `visual.series`), unless one measure is chosen. A list («فهرست») is read a page at a time: its table's pager
 * reads the page asked for again (the saved report's run, else the spec's query), and its Excel file has every row.
 */
export function ReportView({ output, title, visual, onVisualChange, reportId, height }: {
  output: ReportOutput;
  title?: string;
  visual?: Visual;
  onVisualChange?: (v: Visual) => void;
  reportId?: string;
  height?: number;
}) {
  const cardRef = useRef<HTMLDivElement>(null);
  const preferred = visual?.type ?? output.spec.chart ?? output.chart.type;
  const fitting = fittingTypes(output.result);
  const [type, setType] = useState(fitting.includes(preferred) ? preferred : output.chart.type);
  const [measure, setMeasure] = useState<string | undefined>(visual?.measure);
  const [series, setSeries] = useState(visual?.series);
  const [narrative, setNarrative] = useState<NarrativeResult>(output.narrative);
  const [polishing, setPolishing] = useState(false);
  const [goalsOpen, setGoalsOpen] = useState(false);
  const [tableOpen, setTableOpen] = useState(!!visual?.showTable);

  useEffect(() => {
    const p = visual?.type ?? output.spec.chart ?? output.chart.type;
    setType(fittingTypes(output.result).includes(p) ? p : output.chart.type);
    setNarrative(output.narrative);
  }, [output]);
  // other measures (an edited spec's preview): the measure chosen and the series are the visual's, which follows them
  const measured = measuresKey(output.spec);
  useEffect(() => {
    setMeasure(visual?.measure);
    setSeries(visual?.series);
  }, [measured]);

  // a pivot's subtotals come with a result drawn as one: drawn so here alone (switched to on screen), it is run again for them
  const [fetched, setFetched] = useState<{ of: ReportOutput; result: QueryResult | null } | null>(null);
  const asked = fetched?.of === output;
  const needsTotals = type === "pivot" && !output.result.pivot && pivotModel(output.result) !== null;
  useEffect(() => {
    if (!needsTotals || asked) return;
    let live = true;
    const again = reportId ? reportsApi.run(reportId, { chart: "pivot" }) : reportsApi.query({ ...output.spec, chart: "pivot" });
    again.then((o) => o.result, () => null).then((result) => { if (live) setFetched({ of: output, result }); });
    return () => { live = false; };
  }, [needsTotals, asked, output, reportId]);

  // a list's other pages: read when its pager asks for them
  const [page, setPage] = useState<{ of: ReportOutput; result: QueryResult } | null>(null);
  const [turning, setTurning] = useState(false);
  const turn = async (p: ListPage) => {
    setTurning(true);
    try {
      const o = reportId ? await reportsApi.run(reportId, p) : await reportsApi.query(output.spec, p);
      setPage({ of: output, result: o.result });
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setTurning(false);
    }
  };

  const ms = measuresOf(output.result.columns).filter((m) => m.type !== "date");
  const mixed = ms.some((m) => (m.format ?? "") !== (ms[0]?.format ?? ""));
  const change = (next: Visual) => onVisualChange?.({ ...visual, ...next });
  const settings: ChartSettings = { measure, stacked: visual?.stacked, goals: visual?.goals, series };
  // every measure drawn unless one is chosen
  const all = combines(output.result, type, { ...settings, measure: undefined });

  const polish = async () => {
    setPolishing(true);
    try {
      setNarrative(await reportsApi.narrative(output.spec, title));
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setPolishing(false);
    }
  };

  // the saved report's own right, or (ad hoc) its data's
  const log = (format: PrintFormat) => (reportId ? reportsApi.reportPrinted(reportId, format) : reportsApi.printed(output.spec, title, format));
  usePrintLog(output.canExport ? () => log("print") : null);
  // the whole card (chart, tiles, table or pivot, with its title, tags and narrative), as its print shows it
  const exportPng = async () => {
    const card = cardRef.current;
    if (!card) return;
    try {
      await imageAfter(() => log("png"), async () => saveBlob(await snapshotPng(card), `${title ?? "گزارش"}.png`));
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const print = async () => {
    try {
      await printAfter(() => log("print"));
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const exportExcel = async () => {
    try {
      // as drawn: a pivot's file keeps its layout
      if (reportId) await reportsApi.exportReport(reportId, type);
      else await downloadPost("/reports/export", { spec: { ...output.spec, chart: type }, title }, "report.xlsx");
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const r = (page?.of === output ? page.result : null) ?? (fetched?.of === output ? fetched.result : null) ?? output.result;
  return (
    <>
      {!output.canExport && <div className="rpt-print-refused">{NOT_PRINTED}</div>}
      <Card
        ref={cardRef}
        className={output.canExport ? "rpt-chart-card" : "rpt-chart-card rpt-no-export"}
        title={title}
        extra={
          <Space wrap className="no-print">
            <Select
              size="small"
              style={{ minWidth: 150 }}
              value={type}
              onChange={(t) => { setType(t); change({ type: t }); }}
              options={fitting.map((t) => ({ value: t, label: CHART_NAMES[t] + (t === output.chart.type ? " (پیشنهادی)" : "") }))}
            />
            {mixed && (
              <Select
                size="small"
                style={{ minWidth: 150 }}
                placeholder="سنجه"
                value={measure ?? (all ? ALL : ms[0]?.key)}
                onChange={(m) => {
                  const one = m === ALL ? undefined : m;
                  setMeasure(one);
                  change({ measure: one });
                }}
                options={[...(all ? [{ value: ALL, label: "همهٔ سنجه‌ها" }] : []), ...ms.map((m) => ({ value: m.key, label: m.label }))]}
              />
            )}
            {all && !measure && ms.length > 1 && (
              <SeriesEditor result={r} type={type} settings={settings} onChange={(next) => { setSeries(next); change({ series: next }); }} />
            )}
            {onVisualChange && ms.length > 0 && (
              <Button size="small" icon={<AimOutlined />} onClick={() => setGoalsOpen(true)}>هدف</Button>
            )}
            {output.canExport && (
              <Dropdown
                menu={{
                  items: [
                    { key: "png", icon: <FileImageOutlined />, label: "تصویر (PNG)", onClick: exportPng },
                    { key: "pdf", icon: <PrinterOutlined />, label: "چاپ / PDF", onClick: print },
                    { key: "xlsx", icon: <FileExcelOutlined />, label: "اکسل", onClick: exportExcel },
                  ],
                }}
              >
                <Button size="small" icon={<DownloadOutlined />}>خروجی</Button>
              </Dropdown>
            )}
          </Space>
        }
      >
        {r.warnings?.map((w, i) => <Alert key={i} type="warning" showIcon title={w} style={{ marginBottom: 8 }} />)}
        <Spin spinning={(needsTotals && !asked) || turning}>
          <ReportChart result={r} type={type} settings={settings} height={height} onPage={listPaging(r) ? turn : undefined} />
        </Spin>
        <Space size={4} wrap style={{ margin: "8px 0", fontSize: 12 }}>
          {r.period && <Tag>{r.period.label}</Tag>}
          {r.comparePeriod && <Tag>در مقایسه با {r.comparePeriod.label}</Tag>}
          <Tooltip title={output.chart.reason}><Tag>{CHART_NAMES[output.chart.type]}: {output.chart.reason}</Tag></Tooltip>
          <Typography.Text type="secondary" style={{ fontSize: 12 }}>
            {r.total != null ? `${faNum(r.total)} ردیف` : `${faNum(r.rows.length)} ردیف${r.truncated ? " (بخشی از ردیف‌ها)" : ""}`}
            {" · "}{faNum(r.elapsedMs)} میلی‌ثانیه{r.cached ? " · از حافظه" : ""}
          </Typography.Text>
        </Space>
        <NarrativeBox narrative={narrative} onPolish={polish} polishing={polishing} />
        {type !== "table" && (
          <Collapse
            ghost
            // closed, it is a control only: a print or image leaves it out
            className={tableOpen ? undefined : "no-print"}
            style={{ marginTop: 8 }}
            activeKey={tableOpen ? ["t"] : []}
            onChange={(keys) => setTableOpen(keys.includes("t"))}
            items={[{ key: "t", label: "جدول داده‌ها", children: <ResultTable result={r} goals={visual?.goals} /> }]}
          />
        )}
      </Card>
      {onVisualChange && (
        <GoalEditor open={goalsOpen} onClose={() => setGoalsOpen(false)} measures={ms} goals={visual?.goals} onSave={(goals) => change({ goals })} />
      )}
    </>
  );
}

/** What a print shows in place of a report or widget whose data may not leave the screen. */
export const NOT_PRINTED = "این بخش بدون دسترسی «خروجی و چاپ» چاپ نمی‌شود.";
