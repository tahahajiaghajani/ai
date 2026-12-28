// «رنگ سری‌ها» of a report: the colour of each series or category its chart draws — a measure's series by its column
// (`visual.colors`), a grouping's value by the value (`visual.categoryColors`) — chosen among the chart palette's tokens
// (charts/colors.ts) or «پیش‌فرض»; kept in the report's visual and checked again by the server (Visuals.cs), whose PDF
// draws them alike.
import { Button, Popover, Select, theme, Typography } from "antd";
import { BgColorsOutlined } from "@ant-design/icons";
import type { QueryResult, Visual } from "./api";
import { colorTargets, type ChartSettings, type ColorTarget } from "./charts/options";
import { COLOR_TOKENS, isDark } from "./charts/colors";

/** «پیش‌فرض»: the colour the chart gives without the visual's (its slot, its stage's blue …). */
const DEFAULT = "";

const Swatch = ({ color }: { color?: string }) => (
  <span className={color ? "rpt-swatch" : "rpt-swatch rpt-swatch-default"} style={color ? { background: color } : undefined} />
);

/** One row per series or category the chart draws now (those of «سایر» and the previous period stay grey), its colour as
 * drawn and a choice of the tokens. A colour chosen for a value the chart does not draw now (another period's) is kept. */
export function ColorEditor({ result, type, settings, onChange }: {
  result: QueryResult;
  type: string;
  settings: ChartSettings;
  onChange: (next: Pick<Visual, "colors" | "categoryColors">) => void;
}) {
  const dark = isDark(theme.useToken().token.colorBgContainer);
  const targets = colorTargets(result, type, { ...settings, dark });
  if (!targets.length) return null;
  const chosen = (t: ColorTarget) => (t.kind === "measure" ? settings.colors : settings.categoryColors)?.[t.key] ?? DEFAULT;
  const set = (t: ColorTarget, token: string) => {
    const map = { ...(t.kind === "measure" ? settings.colors : settings.categoryColors) };
    if (token) map[t.key] = token;
    else delete map[t.key];
    const next = Object.keys(map).length ? map : undefined;
    onChange(t.kind === "measure" ? { colors: next } : { categoryColors: next });
  };
  const options = [
    { value: DEFAULT, label: <span className="rpt-color-option"><Swatch />پیش‌فرض</span>, title: "پیش‌فرض" },
    ...COLOR_TOKENS.map((t) => ({
      value: t.name,
      title: t.label,
      label: <span className="rpt-color-option"><Swatch color={dark ? t.dark : t.light} />{t.label}</span>,
    })),
  ];
  const content = (
    <div className="rpt-series">
      {targets.map((t) => (
        <div className="rpt-series-row" key={`${t.kind}:${t.key}`} data-color={`${t.kind}:${t.key}`}>
          <Swatch color={t.color} />
          <Typography.Text className="rpt-series-label" ellipsis={{ tooltip: t.label }}>{t.label}</Typography.Text>
          <Select
            size="small"
            style={{ minWidth: 130 }}
            // fourteen choices, each drawn (a virtual list draws those in view only)
            virtual={false}
            aria-label={`رنگ ${t.label}`}
            value={chosen(t)}
            onChange={(token: string) => set(t, token)}
            options={options}
          />
        </div>
      ))}
    </div>
  );
  return (
    <Popover trigger="click" placement="bottom" title="رنگ سری‌ها" content={content}>
      <Button size="small" icon={<BgColorsOutlined />}>رنگ سری‌ها</Button>
    </Popover>
  );
}
