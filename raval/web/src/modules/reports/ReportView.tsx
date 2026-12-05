import { useEffect, useRef, useState } from "react";
import type ReactECharts from "echarts-for-react";
import { Alert, Button, Card, Collapse, Dropdown, Select, Space, Tag, Tooltip, Typography, message } from "antd";
import { AimOutlined, BulbOutlined, DownloadOutlined, FileExcelOutlined, FileImageOutlined, PrinterOutlined } from "@ant-design/icons";
import { errorMessage } from "@/app/api";
import { faNum } from "@/lib/persian";
import { downloadPost, reportsApi, saveDataUrl, type NarrativeResult, type PrintFormat, type ReportOutput, type Visual } from "./api";
import { CHART_NAMES, measures as measuresOf } from "./format";
import { fittingTypes } from "./charts/options";
import { chartPng } from "./charts/png";
import { imageAfter, printAfter, usePrintLog } from "./print";
import { ReportChart, ResultTable } from "./charts/ReportChart";
import { GoalEditor } from "./GoalEditor";

/** Facts as a short list, or the model's rewrite once its numbers were checked against the data. */
export function NarrativeBox({ narrative, onPolish, polishing }: { narrative: NarrativeResult; onPolish?: () => void; polishing?: boolean }) {
  if (!narrative.facts.length && !narrative.text) return null;
  return (
    <div className="rpt-narrative">
      <Space style={{ marginBottom: 4 }} wrap>
        <Typography.Text strong>خلاصه</Typography.Text>
        {narrative.polished && <Tag color="blue">بازنویسی با هوش مصنوعی · اعداد با داده بررسی شد</Tag>}
        {onPolish && !narrative.polished && (
          <Button size="small" type="link" icon={<BulbOutlined />} loading={polishing} onClick={onPolish}>متن روان‌تر</Button>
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
 * A report result: chart (any fitting type), narrative, data table, and exports — PNG of the chart, PDF through the
 * browser's print, Excel from the server (the saved report's own export, or the ad-hoc spec). Exports are offered only
 * when the output may leave the screen (`canExport`); a print or image is allowed and audited by the server first, and
 * without the right the card prints as a notice only. The measures' goals (`visual.goals`) colour the tiles, the gauge
 * and the table's cells; whoever may change the visual sets them («هدف»).
 */
export function ReportView({ output, title, visual, onVisualChange, reportId, height }: {
  output: ReportOutput;
  title?: string;
  visual?: Visual;
  onVisualChange?: (v: Visual) => void;
  reportId?: string;
  height?: number;
}) {
  const chartRef = useRef<ReactECharts>(null);
  const preferred = visual?.type ?? output.spec.chart ?? output.chart.type;
  const fitting = fittingTypes(output.result);
  const [type, setType] = useState(fitting.includes(preferred) ? preferred : output.chart.type);
  const [measure, setMeasure] = useState<string | undefined>(visual?.measure);
  const [narrative, setNarrative] = useState<NarrativeResult>(output.narrative);
  const [polishing, setPolishing] = useState(false);
  const [goalsOpen, setGoalsOpen] = useState(false);

  useEffect(() => {
    const p = visual?.type ?? output.spec.chart ?? output.chart.type;
    setType(fittingTypes(output.result).includes(p) ? p : output.chart.type);
    setNarrative(output.narrative);
  }, [output]);

  const ms = measuresOf(output.result.columns).filter((m) => m.type !== "date");
  const mixed = ms.some((m) => (m.format ?? "") !== (ms[0]?.format ?? ""));
  const change = (next: Visual) => onVisualChange?.({ ...visual, ...next });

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
  const exportPng = async () => {
    const inst = chartRef.current?.getEchartsInstance();
    if (!inst) return message.info("برای این نمایش تصویر نمودار ساخته نمی‌شود؛ نوع نمودار را عوض کنید.");
    try {
      await imageAfter(() => log("png"), () => saveDataUrl(chartPng(inst), `${title ?? "report"}.png`));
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

  const r = output.result;
  return (
    <>
      {!output.canExport && <div className="rpt-print-refused">{NOT_PRINTED}</div>}
      <Card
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
                value={measure ?? ms[0]?.key}
                onChange={(m) => { setMeasure(m); change({ measure: m }); }}
                options={ms.map((m) => ({ value: m.key, label: m.label }))}
              />
            )}
            {onVisualChange && ms.length > 0 && (
              <Button size="small" icon={<AimOutlined />} onClick={() => setGoalsOpen(true)}>هدف</Button>
            )}
            {output.canExport && (
              <Dropdown
                menu={{
                  items: [
                    { key: "png", icon: <FileImageOutlined />, label: "تصویر نمودار (PNG)", onClick: exportPng },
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
        <ReportChart ref={chartRef} result={r} type={type} settings={{ measure, stacked: visual?.stacked, goals: visual?.goals }} height={height} />
        <Space size={4} wrap style={{ margin: "8px 0", fontSize: 12 }}>
          {r.period && <Tag>{r.period.label}</Tag>}
          {r.comparePeriod && <Tag>در مقایسه با {r.comparePeriod.label}</Tag>}
          <Tooltip title={output.chart.reason}><Tag>{CHART_NAMES[output.chart.type]}: {output.chart.reason}</Tag></Tooltip>
          <Typography.Text type="secondary" style={{ fontSize: 12 }}>
            {faNum(r.rows.length)} ردیف{r.truncated ? " (بخشی از ردیف‌ها)" : ""} · {faNum(r.elapsedMs)} میلی‌ثانیه{r.cached ? " · از حافظه" : ""}
          </Typography.Text>
        </Space>
        <NarrativeBox narrative={narrative} onPolish={polish} polishing={polishing} />
        {type !== "table" && (
          <Collapse
            ghost
            style={{ marginTop: 8 }}
            defaultActiveKey={visual?.showTable ? ["t"] : []}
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
