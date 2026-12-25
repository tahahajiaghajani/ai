import { useEffect, useMemo, useRef } from "react";
import ReactECharts from "echarts-for-react";
import { Empty, Spin, Table, theme, Typography } from "antd";
import { faNum } from "@/lib/persian";
import type { Goal, ListPage, QueryResult, ResultColumn, Row } from "../api";
import { cellLabel, dims as dimsOf, faPagination, fmt, fmtChange, fmtCompact, measures as measuresOf, num } from "../format";
import { listPaging, pageOf } from "../list";
import { pivotPoint, pointOf, rowPoint, wholePoint, type ChartClick, type DrillPoint } from "../drill";
import { cellStatus, goalStatus } from "./goals";
import { useIranMap } from "./map";
import { buildOption, CALENDAR_HEIGHT, FONT, MUTED, provinceValues, SERIES, STATUS, SURFACE, TEXT2, type ChartSettings } from "./options";
import { pivotModel, type PivotLine } from "./pivot";
import { isDark } from "./colors";

/** Where a click on a group goes (drill.ts): the group it picked. */
export type OnPoint = (point: DrillPoint) => void;

/**
 * One report result drawn as KPI tiles, a table, a pivot or an ECharts chart (canvas: an image of the card it is in takes
 * the chart from its instance, charts/snapshot.ts). A list's table turns its pages with `onPage`; a click on a group (a mark, a
 * row, a pivot's line or cell, a tile) is given to `onPoint`. On a dark surface the visual's colours take their dark steps.
 */
export function ReportChart({ result, type, settings: given, height = 340, onPage, onPoint }: {
  result: QueryResult;
  type: string;
  settings?: ChartSettings;
  height?: number;
  onPage?: (page: ListPage) => void;
  onPoint?: OnPoint;
}) {
  // the map of Iran is fetched the first time one is drawn
  const map = useIranMap(type === "map");
  const dark = isDark(theme.useToken().token.colorBgContainer);
  const settings = useMemo(() => (dark ? { ...given, dark } : given), [given, dark]);
  const option = useMemo(
    () => (type === "kpi" || type === "table" || type === "pivot" || (type === "map" && !map.ready) ? null : buildOption(result, type, settings)),
    [result, type, settings, map.ready],
  );
  // the chart binds its handlers once (other handlers would draw it anew): the click reads what is drawn now
  const latest = useRef({ result, type, onPoint });
  useEffect(() => { latest.current = { result, type, onPoint }; });
  const clickable = !!onPoint;
  const events = useMemo(() => (clickable ? {
    click: (click: ChartClick) => {
      const now = latest.current;
      const p = now.onPoint ? pointOf(now.result, now.type, click) : null;
      if (p) now.onPoint?.(p);
    },
  } : undefined), [clickable]);
  if (type === "kpi") return <KpiTiles result={result} goals={settings?.goals} onPoint={onPoint} />;
  if (type === "table") return <ResultTable result={result} goals={settings?.goals} onPage={onPage} onPoint={onPoint} />;
  if (type === "pivot") return <PivotTable result={result} goals={settings?.goals} onPoint={onPoint} />;
  if (!result.rows.length) return <Empty description="داده‌ای برای نمایش نیست" />;
  if (type === "map" && !map.ready)
    return map.error ? <Empty description={map.error} /> : <div style={{ height, display: "grid", placeItems: "center" }}><Spin /></div>;
  if (!option) return <Empty description="این نمودار برای این داده مناسب نیست؛ نوع دیگری را انتخاب کنید." />;
  const chart = (
    <ReactECharts
      option={option}
      notMerge
      lazyUpdate
      style={{ height: type === "calendar" ? CALENDAR_HEIGHT : height, width: "100%" }}
      opts={{ renderer: "canvas" }}
      onEvents={events}
    />
  );
  return type === "map" ? <>{chart}<NotOnTheMap result={result} settings={settings} /></> : chart;
}

/** Under a map, the groups it does not draw — named no province, or one drawn already —, so that a province without them
 * is not read as all there is. */
function NotOnTheMap({ result, settings }: { result: QueryResult; settings?: ChartSettings }) {
  const notDrawn = useMemo(() => provinceValues(result, settings)?.notDrawn ?? [], [result, settings]);
  if (!notDrawn.length) return null;
  const named = notDrawn.slice(0, 5).map((x) => `«${x}»`).join("، ");
  return (
    <Typography.Text type="warning" className="rpt-map-note" role="note">
      {faNum(notDrawn.length)} گروه روی نقشه نیامد: {named}{notDrawn.length > 5 ? " و …" : ""}
    </Typography.Text>
  );
}

// ---------------------------------------------------------------------------------------------- KPI tiles
/** Stat tiles: label, compact value, change against the named previous period, and a sparkline when time is a dimension;
 * with a goal, the tile takes the colour of where the value stands and says how far it is «نسبت به هدف». A click on a tile is a
 * click on the whole (`onPoint`). */
export function KpiTiles({ result, accent, goals, onPoint }: { result: QueryResult; accent?: string; goals?: Record<string, Goal>; onPoint?: OnPoint }) {
  const ms = measuresOf(result.columns);
  const ds = dimsOf(result.columns);
  const timeDim = ds.find((d) => d.bucket && ["day", "week", "jalali_month", "jalali_quarter", "jalali_year"].includes(d.bucket));
  const values: Row | undefined = result.totals ?? (ds.length === 0 ? result.rows[0] : undefined);
  if (!ms.length) return <Empty description="سنجه‌ای نیست" />;
  return (
    <div className="rpt-kpis">
      {ms.slice(0, 4).map((m, i) => {
        const v = values?.[m.key];
        const change = num(values?.[m.key + "Change"]);
        const goal = goals?.[m.key];
        const target = goal?.target ?? null;
        const status = goalStatus(num(v), goal);
        const color = status ? STATUS[status] : accent;
        return (
          <div className={(status ? `rpt-kpi rpt-kpi-${status}` : "rpt-kpi") + (onPoint ? " rpt-clickable" : "")} key={m.key}
            style={color ? { borderTopColor: color } : undefined} onClick={onPoint ? () => onPoint(wholePoint(result)) : undefined}>
            <div className="rpt-kpi-label">{m.label}</div>
            <div className="rpt-kpi-value" title={fmt(v, m.format, m.unit)}>{m.format === "date" ? fmt(v, "date") : fmtCompact(v, m.format)}</div>
            {target !== null && num(v) !== null && (
              <div className="rpt-kpi-goal">
                {target !== 0 && <>نسبت به هدف: {fmt(num(v)! / target, "percent")} </>}
                <span className="muted">(هدف {fmt(target, m.format, m.unit)})</span>
              </div>
            )}
            {change !== null && result.comparePeriod && (
              <div className="rpt-kpi-delta">
                {fmtChange(change)} <span className="muted">نسبت به {result.comparePeriod.label}</span>
              </div>
            )}
            {result.period && !change && <div className="rpt-kpi-delta muted">{result.period.label}</div>}
            {timeDim && i === 0 && result.rows.length > 1 && <Sparkline result={result} column={m} timeKey={timeDim.key} />}
          </div>
        );
      })}
    </div>
  );
}

function Sparkline({ result, column, timeKey }: { result: QueryResult; column: ResultColumn; timeKey: string }) {
  const points = useMemo(() => {
    const by = new Map<string, number>();
    for (const r of result.rows) by.set(String(r[timeKey]), (by.get(String(r[timeKey])) ?? 0) + (num(r[column.key]) ?? 0));
    return [...by.entries()];
  }, [result, column, timeKey]);
  const option = {
    grid: { left: 2, right: 2, top: 4, bottom: 2 },
    xAxis: { type: "category", show: false, inverse: true, data: points.map((p) => p[0]) },
    yAxis: { type: "value", show: false, scale: true },
    tooltip: { show: false },
    series: [{
      type: "line",
      data: points.map((p, i) => (i === points.length - 1 ? { value: p[1], symbol: "circle", symbolSize: 8, itemStyle: { color: SERIES[0], borderColor: SURFACE, borderWidth: 2 } } : p[1])),
      showSymbol: false,
      lineStyle: { width: 2, color: MUTED },
      areaStyle: { opacity: 0.08, color: MUTED },
    }],
  };
  return <ReactECharts option={option} style={{ height: 44, width: "100%" }} opts={{ renderer: "svg" }} />;
}

// ---------------------------------------------------------------------------------------------- table
/** A list's cell: a number formatted as its field is where its value is shown, else its label (a mask, «(خالی)», the values of a
 * list field together). */
export function listCell(row: Row, d: ResultColumn): string {
  const v = row[d.key];
  return d.type === "number" && typeof v !== "string" && num(v) !== null ? fmt(v, d.format ?? "decimal", d.unit) : cellLabel(row, d.key);
}

/** Rows with Persian labels and formatted numbers, the previous period next to each measure, and a grand-total row; a measure
 * with a goal colours its cells by their rules, else by where each stands against the target. A list («فهرست», no measures) is
 * in the order it was asked for (no sorting a page by itself) and says how many rows it has; read a page at a time, its pager
 * asks for the others (`onPage`), else it shows the rows it has. A click on a row of groups gives its group to `onPoint`. */
export function ResultTable({ result, pageSize = 20, size = "small", goals, onPage, onPoint }: {
  result: QueryResult; pageSize?: number; size?: "small" | "middle"; goals?: Record<string, Goal>; onPage?: (page: ListPage) => void; onPoint?: OnPoint;
}) {
  const ds = dimsOf(result.columns);
  const ms = measuresOf(result.columns);
  const list = ms.length === 0;
  const paging = listPaging(result);
  const compare = !!result.comparePeriod;
  const columns: any[] = [
    ...ds.map((d) => list ? {
      key: d.key,
      title: d.label,
      dataIndex: d.key,
      ...(d.type === "number" ? { align: "left" as const, className: "num" } : {}),
      render: (_: any, row: Row) => listCell(row, d),
    } : {
      key: d.key,
      title: d.label,
      dataIndex: d.key,
      render: (_: any, row: Row) => (row.isOther ? <Typography.Text type="secondary">{cellLabel(row, d.key)}</Typography.Text> : cellLabel(row, d.key)),
      sorter: (a: Row, b: Row) => cellLabel(a, d.key).localeCompare(cellLabel(b, d.key), "fa"),
    }),
    ...ms.flatMap((m) => [
      {
        key: m.key,
        title: m.label,
        dataIndex: m.key,
        align: "left" as const,
        className: "num",
        render: (v: any) => fmt(v, m.format, m.unit),
        onCell: (row: Row) => {
          const st = row.isOther ? null : cellStatus(num(row[m.key]), goals?.[m.key]);
          return st ? { className: `rpt-cell-${st}` } : {};
        },
        sorter: (a: Row, b: Row) => (num(a[m.key]) ?? -Infinity) - (num(b[m.key]) ?? -Infinity),
      },
      ...(compare
        ? [
            { key: m.key + "Prev", title: `${m.label} (${result.comparePeriod!.label})`, dataIndex: m.key + "Prev", align: "left" as const, className: "num", render: (v: any) => fmt(v, m.format, m.unit) },
            { key: m.key + "Change", title: "تغییر", dataIndex: m.key + "Change", align: "left" as const, className: "num", render: (v: any) => fmtChange(num(v)) },
          ]
        : []),
    ]),
  ];
  const showTotals = !!result.totals && ds.length > 0 && ms.length > 0;
  // a list's page: its pager turns the list's pages; shown without one (a dashboard's widget), it is its first rows
  const pagination = paging && onPage
    ? { ...faPagination(paging.pageSize), current: paging.current, total: paging.total, onChange: (page: number) => onPage(pageOf(page, paging.pageSize)) }
    : paging ? false as const : faPagination(pageSize);
  const count = list && result.total != null
    ? result.total > result.rows.length && !(paging && onPage)
      ? `${faNum(result.rows.length)} ردیف از ${faNum(result.total)}`
      : `${faNum(result.total)} ردیف`
    : null;
  // a row of groups is its group (a list's row is a record, not a group: nothing to drill into)
  const onRow = onPoint && !list ? (row: Row) => {
    const p = rowPoint(result, row);
    return p ? { onClick: () => onPoint(p), className: "rpt-clickable" } : {};
  } : undefined;
  return (
    <Table
      size={size}
      rowKey={(_, i) => String(i)}
      columns={columns}
      dataSource={result.rows}
      onRow={onRow}
      pagination={pagination}
      footer={count ? () => <Typography.Text type="secondary" style={{ fontSize: 12 }}>{count}</Typography.Text> : undefined}
      scroll={{ x: "max-content" }}
      summary={showTotals ? () => (
        <Table.Summary fixed>
          <Table.Summary.Row>
            {ds.map((d, i) => <Table.Summary.Cell key={d.key} index={i}>{i === 0 ? <b>جمع کل</b> : null}</Table.Summary.Cell>)}
            {ms.flatMap((m, j) => {
              const base = ds.length + j * (compare ? 3 : 1);
              const cells = [<Table.Summary.Cell key={m.key} index={base} align="left"><b className="num">{fmt(result.totals![m.key], m.format, m.unit)}</b></Table.Summary.Cell>];
              if (compare) {
                cells.push(<Table.Summary.Cell key={m.key + "p"} index={base + 1} align="left"><span className="num">{fmt(result.totals![m.key + "Prev"], m.format, m.unit)}</span></Table.Summary.Cell>);
                cells.push(<Table.Summary.Cell key={m.key + "c"} index={base + 2} align="left"><span className="num">{fmtChange(num(result.totals![m.key + "Change"]))}</span></Table.Summary.Cell>);
              }
              return cells;
            })}
          </Table.Summary.Row>
        </Table.Summary>
      ) : undefined}
    />
  );
}

// ---------------------------------------------------------------------------------------------- pivot
/** The last grouping across — every measure under each of its values, then «جمع» —, the others down (an outer grouping's lines
 * fold their inner ones), and «جمع کل»: every total is the server's (`result.pivot`), exact for a cut result and for an
 * average; a measure with a goal colours its cells. A click on a line (its label or «جمع»), a cell or a total of «جمع کل» gives
 * its group to `onPoint`. */
export function PivotTable({ result, goals, onPoint }: { result: QueryResult; goals?: Record<string, Goal>; onPoint?: OnPoint }) {
  const model = useMemo(() => pivotModel(result), [result]);
  if (!model) return <ResultTable result={result} goals={goals} onPoint={onPoint} />;
  const { down, across, measures, columns, lines, columnTotals, grandTotal, exact, tooMany } = model;
  const single = measures.length === 1;
  // the group of a line, of its cell under a value across (`column`), of «جمع کل» (no line)
  const click = (line: PivotLine | null, column?: string): { onClick?: () => void; className?: string } => {
    const p = onPoint ? pivotPoint(result, model, line, column) : null;
    return p && onPoint ? { onClick: () => onPoint(p), className: "rpt-clickable" } : {};
  };
  // a value across (or «جمع») over its measures; a single measure's columns are the values themselves
  const under = (key: string, title: string, pick: (line: PivotLine) => Row | undefined, total: boolean, column?: string) => {
    const leaf = (m: ResultColumn) => ({
      key: `${key}\u001e${m.key}`,
      title: single ? title : m.label,
      align: "left" as const,
      className: "num",
      render: (_: unknown, line: PivotLine) => {
        const v = pick(line)?.[m.key];
        const text = v === undefined ? "—" : fmt(v, m.format, m.unit);
        return total || line.group ? <b>{text}</b> : text;
      },
      onCell: (line: PivotLine) => {
        const st = total || line.group ? null : cellStatus(num(pick(line)?.[m.key]), goals?.[m.key]);
        const c = click(line, column);
        const className = [st ? `rpt-cell-${st}` : "", c.className ?? ""].filter(Boolean).join(" ");
        return { ...c, ...(className ? { className } : {}) };
      },
    });
    return single ? leaf(measures[0]) : { key, title, children: measures.map(leaf) };
  };
  const tableColumns: any[] = [
    {
      key: "label", dataIndex: "label", title: down.map((d) => d.label).join(" / "), fixed: "right",
      render: (v: string, line: PivotLine) => (line.group ? <b>{v}</b> : v),
      onCell: (line: PivotLine) => click(line),
    },
    ...columns.map((c) => under(c.key, c.label, (line) => line.cells[c.key], false, c.key)),
    under("\u0000total", "جمع", (line) => line.total, true),
  ];
  const inner = lines.reduce((n, l) => n + (l.children?.length ?? 0), 0);
  return (
    <div>
      <Typography.Text type="secondary" style={{ fontSize: 12 }}>
        {single ? `${measures[0].label} · ` : ""}ستون‌ها: {across.label}
        {!exact && (tooMany ? " · جمع‌های جزء برای این تعداد گروه حساب نشد." : " · جمع‌های جزء در دسترس نیست.")}
        {/* a cut result's totals are not its cells added up: as its Excel file says */}
        {result.truncated &&
          ` · فقط ${faNum(result.rows.length)} ردیف اول آمده است؛ ${exact ? "جمع‌ها همهٔ داده‌ها را می‌شمارند." : "جمع کل همهٔ داده‌ها را می‌شمارد."}`}
      </Typography.Text>
      <Table
        size="small"
        bordered
        rowKey="key"
        columns={tableColumns}
        dataSource={lines}
        expandable={{ defaultExpandAllRows: inner <= 60 }}
        pagination={faPagination(25)}
        scroll={{ x: "max-content" }}
        summary={() => (
          <Table.Summary fixed>
            <Table.Summary.Row>
              <Table.Summary.Cell index={0}><b>جمع کل</b></Table.Summary.Cell>
              {[...columns.map((c) => columnTotals[c.key]), grandTotal].flatMap((source, i) => {
                // a value across's total is that value's group; the grand total the whole
                const c = click(null, columns[i]?.key);
                return measures.map((m, j) => (
                  <Table.Summary.Cell key={`${i}:${m.key}`} index={1 + i * measures.length + j} align="left">
                    <b className={c.className ? `num ${c.className}` : "num"} onClick={c.onClick}>{source ? fmt(source[m.key], m.format, m.unit) : "—"}</b>
                  </Table.Summary.Cell>
                ));
              })}
            </Table.Summary.Row>
          </Table.Summary>
        )}
      />
    </div>
  );
}

export { FONT, TEXT2 };
