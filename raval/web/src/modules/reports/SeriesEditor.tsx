// «سری‌ها» of a bar, line or area chart: each measure as bars or a line, against the main value axis (right) or a second one
// (left), or hidden — kept in the report's Visual (`series`, checked again by the server, Visuals.cs).
import { Button, Popover, Segmented, Typography } from "antd";
import { BarChartOutlined } from "@ant-design/icons";
import type { QueryResult, SeriesSetting } from "./api";
import { measures as measuresOf } from "./format";
import { axisFree, changeSeries, seriesPlan, type ChartSettings, type Side } from "./charts/options";

/** One row per measure: its mark and its axis. An axis holds one unit, so a measure cannot join one that holds another (it
 * shows as hidden while no axis is left for it), and the last measure shown cannot be hidden. */
export function SeriesEditor({ result, type, settings, onChange }: {
  result: QueryResult;
  type: string;
  settings: ChartSettings;
  onChange: (series: Record<string, SeriesSetting>) => void;
}) {
  const plan = seriesPlan(result, type, settings);
  const drawn = new Map(plan.map((p) => [p.measure.key, p]));
  const ms = measuresOf(result.columns).filter((m) => m.type !== "date");
  const set = (key: string, change: SeriesSetting) => onChange(changeSeries(result, type, settings, key, change));
  const content = (
    <div className="rpt-series">
      {ms.map((m) => {
        const p = drawn.get(m.key);
        const last = !!p && plan.length === 1;
        return (
          <div className="rpt-series-row" key={m.key} data-measure={m.key}>
            <Typography.Text className="rpt-series-label" ellipsis={{ tooltip: m.label }}>{m.label}</Typography.Text>
            <Segmented
              size="small"
              aria-label={`نوع ${m.label}`}
              disabled={!p}
              value={p?.type ?? "bar"}
              onChange={(t) => set(m.key, { type: t as "bar" | "line" })}
              options={[{ value: "bar", label: "ستون" }, { value: "line", label: "خط" }]}
            />
            <Segmented
              size="small"
              aria-label={`محور ${m.label}`}
              value={p?.axis ?? "hidden"}
              onChange={(a) => set(m.key, a === "hidden" ? { hidden: true } : { axis: a as Side })}
              options={[
                { value: "right", label: "محور راست", disabled: !axisFree(plan, "right", m) },
                { value: "left", label: "محور چپ", disabled: !axisFree(plan, "left", m) },
                { value: "hidden", label: "پنهان", disabled: last },
              ]}
            />
          </div>
        );
      })}
    </div>
  );
  return (
    <Popover trigger="click" placement="bottom" title="سری‌ها (هر محور یک واحد)" content={content}>
      <Button size="small" icon={<BarChartOutlined />}>سری‌ها</Button>
    </Popover>
  );
}
