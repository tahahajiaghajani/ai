import { useEffect, useRef, useState, type ReactNode } from "react";
import { Alert, Breadcrumb, Button, Card, Collapse, Dropdown, Select, Space, Spin, Tag, Tooltip, Typography, message } from "antd";
import {
  AimOutlined, BulbOutlined, CloseOutlined, DownloadOutlined, DownOutlined, FileExcelOutlined, FileImageOutlined, PrinterOutlined, UnorderedListOutlined,
} from "@ant-design/icons";
import { useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router";
import { errorMessage } from "@/app/api";
import { faNum } from "@/lib/persian";
import {
  downloadPost, reportsApi, saveBlob, type DatasetInfo, type ListPage, type NarrativeResult, type PrintFormat, type QueryResult, type QuerySpec,
  type ReportOutput, type Visual,
} from "./api";
import { catalogQuery, useCatalog } from "./catalog";
import { drillChoices, drillDown, drillList, drillRows, drillTargetUrl, pointLabel, rowsLabel, sameRows, type DrillChoice, type DrillLevel, type DrillPoint } from "./drill";
import { CHART_NAMES, measures as measuresOf } from "./format";
import { isList, listPaging } from "./list";
import { combines, fittingTypes, type ChartSettings } from "./charts/options";
import { pivotModel } from "./charts/pivot";
import { snapshotPng } from "./charts/snapshot";
import { imageAfter, printAfter, usePrintLog } from "./print";
import { ReportChart, ResultTable, type OnPoint } from "./charts/ReportChart";
import { GoalEditor } from "./GoalEditor";
import { SeriesEditor } from "./SeriesEditor";
import { ColorEditor } from "./ColorEditor";
import { chartSettings, measuresKey } from "./visual";
import { FilePdfOutlined } from "@ant-design/icons";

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

/** A level a drill opened: its spec and words, the group it is of, the spec it was opened from and its result; `rows`: the
 * group's rows (the report's own list of them). */
interface Opened {
  level: DrillLevel;
  point: DrillPoint;
  from: QuerySpec;
  output: ReportOutput;
  rows?: boolean;
}

/**
 * A report result (`OutputView`) that drills («جزئیات», drill.ts): a click on a group — a chart's mark, a table's row, a pivot's
 * line or cell, a tile — opens its details grouped by the next level (a finer time bucket, the units under an org unit, the
 * report's drill path, its next grouping), each level under a breadcrumb back to the whole; a group without a next level offers
 * its choices. Each level offers its other groupings («به تفکیک …») and its rows («ردیف‌ها»): the form's records or the cases
 * list with the same rows in its RQL — that list's own row security — in a new tab, else the report's own list of them. A
 * drilled level is the viewer's own query (exported only where the report may be); `start`: a group to open at once (a
 * dashboard's widget clicked). Another result starts the drill over.
 */
export function ReportView({ output, title, visual, onVisualChange, reportId, height, start }: {
  output: ReportOutput;
  title?: string;
  visual?: Visual;
  onVisualChange?: (v: Visual) => void;
  reportId?: string;
  height?: number;
  start?: DrillPoint | null;
}) {
  const qc = useQueryClient();
  const navigate = useNavigate();
  const [levels, setLevels] = useState<Opened[]>([]);
  const [picked, setPicked] = useState<DrillPoint | null>(null);
  const [busy, setBusy] = useState(false);
  const [root, setRoot] = useState(output);
  if (root !== output) {
    setRoot(output);
    setLevels([]);
    setPicked(null);
  }
  // a level's result that comes back after the report changed is of no level
  const live = useRef(output);
  useEffect(() => { live.current = output; }, [output]);
  const working = useRef(false);
  const catalog = useCatalog(picked !== null || levels.length > 0 || !!start);
  const top = levels.length ? levels[levels.length - 1] : undefined;
  const current = top?.output ?? output;
  const ds = catalog.data?.datasets.find((d) => d.key === current.spec.dataset);

  const datasetOf = async (key: string): Promise<DatasetInfo | undefined> => {
    try {
      return (await qc.fetchQuery(catalogQuery)).datasets.find((d) => d.key === key);
    } catch {
      return undefined;
    }
  };
  // one drill at a time; a level is added (or put in place of the current one) only while its report is still the one shown
  const work = async (job: (stillHere: () => boolean) => Promise<void>) => {
    if (working.current) return;
    working.current = true;
    const at = live.current;
    setBusy(true);
    try {
      await job(() => live.current === at);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      working.current = false;
      setBusy(false);
    }
  };
  const query = async (spec: QuerySpec): Promise<ReportOutput> => {
    const o = await reportsApi.query(spec);
    return { ...o, canExport: output.canExport && o.canExport };
  };
  const add = (opened: Opened, replace: boolean) => {
    setLevels((ls) => (replace ? [...ls.slice(0, -1), opened] : [...ls, opened]));
    setPicked(null);
  };
  const open = (level: DrillLevel, point: DrillPoint, from: QuerySpec, replace = false) =>
    work(async (stillHere) => {
      const o = await query(level.spec);
      if (stillHere()) add({ level, point, from, output: o }, replace);
    });
  // a click: the group's next level, else (none, or it failed) its choices
  const pick = (p: DrillPoint) => {
    const spec = current.spec;
    return work(async (stillHere) => {
      const d = await datasetOf(spec.dataset);
      const level = d ? drillDown(spec, d, p) : null;
      if (!stillHere()) return;
      if (!level) return setPicked(p);
      try {
        const o = await query(level.spec);
        if (stillHere()) add({ level, point: p, from: spec, output: o }, false);
      } catch (e) {
        if (stillHere()) setPicked(p);
        throw e;
      }
    });
  };
  // a group's rows (`by`: what they are called): the records or cases list that shows them, in a new tab (where the browser
  // refuses one, here), else the report's own list of them as a level
  const rows = (spec: QuerySpec, label: string, by: string, point: DrillPoint, from: QuerySpec) =>
    work(async (stillHere) => {
      const url = drillTargetUrl(await reportsApi.drillThrough(spec));
      if (url) {
        if (!window.open(url, "_blank")) navigate(url);
        return;
      }
      const d = await datasetOf(spec.dataset);
      if (!d) throw new Error(UNAVAILABLE);
      const list = drillList(spec, d);
      const o = await query(list);
      if (stillHere()) add({ level: { spec: list, label, by, key: "rows" }, point, from, output: o, rows: true }, false);
    });
  const back = (n: number) => {
    setLevels((ls) => ls.slice(0, n));
    setPicked(null);
  };

  // a dashboard's widget clicked: its group at once
  const started = useRef(false);
  useEffect(() => {
    if (!start || started.current) return;
    started.current = true;
    void pick(start);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [start]);

  const unavailable = catalog.isError || (!!catalog.data && !ds);
  const menu = (choices: DrillChoice[], go: (c: DrillChoice) => void) => ({
    items: choices.map((c) => ({ key: c.key, label: c.label })),
    onClick: ({ key }: { key: string }) => {
      const c = choices.find((x) => x.key === key);
      if (c) go(c);
    },
  });
  // «ردیف‌ها»: the rows of each figure; where the measures count different rows, those any of them counts, so named
  const rowsButton = (spec: QuerySpec, go: () => void) => {
    const b = <Button size="small" icon={<UnorderedListOutlined />} disabled={busy} onClick={go}>{rowsLabel(spec)}</Button>;
    return sameRows(spec) ? b : <Tooltip title="ردیف‌هایی که دست‌کم یکی از سنجه‌ها می‌شمارد">{b}</Tooltip>;
  };
  let bar: ReactNode = null;
  if (picked) {
    // a group without a next level (or one that failed): its choices and its rows
    const choices = ds ? drillChoices(current.spec, ds, picked) : [];
    const rowsSpec = ds ? drillRows(current.spec, ds, picked) : null;
    bar = (
      <div className="rpt-drill-bar no-print">
        <Tag color="blue">{pointLabel(picked)}</Tag>
        {unavailable && <Typography.Text type="secondary">{UNAVAILABLE}</Typography.Text>}
        {choices.length > 0 && (
          <Dropdown trigger={["click"]} disabled={busy} menu={menu(choices, (c) => open(c.level, picked, current.spec))}>
            <Button size="small">جزئیات به تفکیک… <DownOutlined /></Button>
          </Dropdown>
        )}
        {rowsSpec && rowsButton(current.spec, () => rows(rowsSpec, pointLabel(picked), rowsLabel(current.spec), picked, current.spec))}
        <Button size="small" type="text" icon={<CloseOutlined />} aria-label="بستن" onClick={() => setPicked(null)} />
      </div>
    );
  } else if (top && !top.rows) {
    // a level: its other groupings and its rows
    const choices = ds ? drillChoices(top.from, ds, top.point).filter((c) => c.key !== top.level.key) : [];
    bar = (
      <div className="rpt-drill-bar no-print">
        {choices.length > 0 ? (
          <Dropdown trigger={["click"]} disabled={busy} menu={menu(choices, (c) => open(c.level, top.point, top.from, true))}>
            <Button size="small">به تفکیک {top.level.by} <DownOutlined /></Button>
          </Dropdown>
        ) : (
          <Tag>به تفکیک {top.level.by}</Tag>
        )}
        {rowsButton(top.level.spec, () => rows(top.level.spec, top.level.label, rowsLabel(top.level.spec), top.point, top.from))}
      </div>
    );
  }
  const crumbs = levels.length > 0 && (
    <Breadcrumb
      className="rpt-drill-crumbs"
      items={[
        { key: "all", title: <a onClick={() => back(0)}>همه</a> },
        ...levels.map((l, i) => {
          const text = l.level.label ? `${l.level.label} · ${l.level.by}` : l.level.by;
          return { key: String(i), title: i < levels.length - 1 ? <a onClick={() => back(i + 1)}>{text}</a> : text };
        }),
      ]}
    />
  );
  // a list (a level of rows among them) has no groups to drill into
  const drills = !isList(current.spec);
  return (
    <OutputView
      // each level is drawn anew (its own chart type, pages and narrative)
      key={levels.length}
      output={current}
      title={title}
      visual={top ? { ...visual, type: undefined } : visual}
      onVisualChange={top ? undefined : onVisualChange}
      reportId={top ? undefined : reportId}
      height={height}
      top={crumbs || bar ? <>{crumbs}{bar}</> : null}
      onPoint={drills ? (p) => void pick(p) : undefined}
      loading={busy}
    />
  );
}

/** What a drill says when the report's dataset is not in the person's catalog (or the catalog could not be read). */
const UNAVAILABLE = "جزئیات این گزارش در دسترس نیست.";

/**
 * A report result: chart (any fitting type), narrative, data table, and exports — a PNG of the whole card as its print
 * shows it (charts/snapshot.ts), the browser's print, a PDF and an Excel file from the server (the saved report's own, or
 * the ad-hoc spec's; the PDF drawn as on the screen). Exports are offered only when the output may leave the screen (`canExport`); a print or image is
 * allowed and audited by the server first, and without the right the card prints as a notice only. The measures' goals
 * (`visual.goals`) colour the tiles, the gauge and the table's cells; whoever may change the visual sets them («هدف»). A
 * bar, line or area chart of one grouping draws every measure — two units on two value axes — each as bars or a line
 * («سری‌ها», `visual.series`), unless one measure is chosen. Whoever may change the visual gives the series and categories
 * the chart draws colours of the palette («رنگ سری‌ها», `visual.colors` and `visual.categoryColors`), which its PDF keeps.
 * A list («فهرست») is read a page at a time: its table's pager reads the page asked for again (the saved report's run, else
 * the spec's query), and its Excel file has every row. `top` opens the card (a drill's breadcrumb and actions), a click on a
 * group goes to `onPoint`, `loading` dims the chart.
 */
function OutputView({ output, title, visual, onVisualChange, reportId, height, top, onPoint, loading }: {
  output: ReportOutput;
  title?: string;
  visual?: Visual;
  onVisualChange?: (v: Visual) => void;
  reportId?: string;
  height?: number;
  top?: ReactNode;
  onPoint?: OnPoint;
  loading?: boolean;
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
  const settings: ChartSettings = { ...chartSettings(visual), measure, series };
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
  // made on the server, as drawn here (its chart, rows, totals and summary)
  const exportPdf = async () => {
    try {
      // in the colours on the screen (the visual's, saved or not)
      if (reportId) await reportsApi.reportPdf(reportId, type, visual);
      else await reportsApi.pdf({ ...output.spec, chart: type }, title, visual);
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
            {onVisualChange && (
              <ColorEditor result={r} type={type} settings={settings} onChange={change} />
            )}
            {onVisualChange && ms.length > 0 && (
              <Button size="small" icon={<AimOutlined />} onClick={() => setGoalsOpen(true)}>هدف</Button>
            )}
            {output.canExport && (
              <Dropdown
                menu={{
                  items: [
                    { key: "png", icon: <FileImageOutlined />, label: "تصویر (PNG)", onClick: exportPng },
                    { key: "pdf", icon: <FilePdfOutlined />, label: "PDF", onClick: exportPdf },
                    { key: "print", icon: <PrinterOutlined />, label: "چاپ", onClick: print },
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
        {top}
        {r.warnings?.map((w, i) => <Alert key={i} type="warning" showIcon title={w} style={{ marginBottom: 8 }} />)}
        <Spin spinning={(needsTotals && !asked) || turning || !!loading}>
          <ReportChart result={r} type={type} settings={settings} height={height} onPage={listPaging(r) ? turn : undefined} onPoint={onPoint} />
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
            items={[{ key: "t", label: "جدول داده‌ها", children: <ResultTable result={r} goals={visual?.goals} onPoint={onPoint} /> }]}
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
