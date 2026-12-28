// «شرط روی سنجه‌ها»: the groups a report lists by its measures' values («شعبه‌هایی با بیش از ۱۰ درخواست») — the spec's `having`, a
// condition in the shared language whose fields are the measure keys (m0 …). The server checks it again (QueryCompiler); totals,
// shares and running totals stay those of every group.
import { Button, Card, InputNumber, Select, Space, Typography } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { typedNumber } from "@/components/ConditionBuilder";

/** The comparisons a condition on measures takes (the server's QueryCompiler.HavingOperators). */
export const HAVING_OPS = [
  { value: "gt", label: "بیشتر از" },
  { value: "gte", label: "دست‌کم" },
  { value: "lt", label: "کمتر از" },
  { value: "lte", label: "حداکثر" },
  { value: "eq", label: "برابر" },
  { value: "ne", label: "نابرابر" },
  { value: "between", label: "بین" },
  { value: "empty", label: "بی‌مقدار" },
  { value: "notEmpty", label: "دارای مقدار" },
];

export interface HavingMeasure {
  key: string;
  label: string;
  /** a ratio (0..1) entered in percent (۹۵ for 0.95) */
  percent?: boolean;
}

type Leaf = { field: string; op: string; value?: any };

const scale = (v: unknown, k: number): number | null => (typeof v === "number" && isFinite(v) ? Math.round(v * k * 1e9) / 1e9 : null);

/** A flat condition's rules and how they combine; null for one this editor does not lay out (nested groups, «not»). */
export function havingRules(value: any): { mode: "all" | "any"; rules: Leaf[] } | null {
  if (!value) return { mode: "all", rules: [] };
  const mode = Array.isArray(value.any) ? "any" : Array.isArray(value.all) ? "all" : null;
  if (mode) {
    const rules = value[mode] as any[];
    return rules.every((r) => r && typeof r.field === "string") ? { mode, rules } : null;
  }
  return typeof value.field === "string" ? { mode: "all", rules: [value] } : null;
}

export function HavingEditor({ measures, value, onChange }: { measures: HavingMeasure[]; value: any; onChange: (v: any) => void }) {
  const flat = havingRules(value);
  if (!flat)
    return (
      <Space>
        <Typography.Text type="secondary">این گزارش شرط ترکیبی روی سنجه‌ها دارد.</Typography.Text>
        <Button size="small" danger onClick={() => onChange(null)}>حذف شرط</Button>
      </Space>
    );
  const { mode, rules } = flat;
  const set = (m: "all" | "any", list: Leaf[]) => onChange(list.length ? { [m]: list } : null);
  const measure = (key: string) => measures.find((x) => x.key === key);
  return (
    <Card size="small">
      {rules.length > 1 && (
        <Select size="small" style={{ marginBottom: 8 }} value={mode} aria-label="ترکیب شرط‌های سنجه" onChange={(m) => set(m, rules)}
          options={[{ value: "all", label: "همه برقرار باشند" }, { value: "any", label: "یکی کافی است" }]} />
      )}
      {rules.map((r, i) => {
        const k = measure(r.field)?.percent ? 100 : 1;
        const suffix = k === 100 ? "٪" : undefined;
        const put = (patch: Partial<Leaf>) => set(mode, rules.map((x, j) => (j === i ? { ...x, ...patch } : x)));
        const pair: unknown[] = Array.isArray(r.value) ? r.value : [r.value ?? null, null];
        const box = (v: unknown, change: (x: number | null) => void, label: string) => (
          <InputNumber size="small" aria-label={label} suffix={suffix} value={scale(v, k)}
            parser={(text) => (text?.trim() ? (typedNumber(text) ?? NaN) : ("" as unknown as number))}
            onChange={(x) => change(typeof x === "number" ? scale(x, 1 / k) : null)} />
        );
        return (
          <Space key={i} wrap style={{ marginBottom: 6 }}>
            <Select size="small" style={{ minWidth: 200 }} value={r.field} aria-label="سنجهٔ شرط"
              options={measures.map((x) => ({ value: x.key, label: `${x.key}: ${x.label}` }))}
              // a percentage and a count do not read the same number: the value goes with another measure
              onChange={(field) => put({ field, value: (measure(field)?.percent ?? false) === (k === 100) ? r.value : undefined })} />
            <Select size="small" style={{ minWidth: 110 }} value={r.op} options={HAVING_OPS} aria-label="مقایسهٔ سنجه"
              onChange={(op) => put({ op, value: op === "empty" || op === "notEmpty" ? undefined : op === "between" ? [pair[0] ?? null, pair[1] ?? null] : Array.isArray(r.value) ? r.value[0] ?? null : r.value })} />
            {r.op === "between" ? (
              <Space size={4}>
                {box(pair[0], (x) => put({ value: [x, pair[1] ?? null] }), "از مقدار")}
                <span>تا</span>
                {box(pair[1], (x) => put({ value: [pair[0] ?? null, x] }), "تا مقدار")}
              </Space>
            ) : r.op !== "empty" && r.op !== "notEmpty" ? (
              box(r.value, (x) => put({ value: x }), "مقدار سنجه")
            ) : null}
            <Button size="small" type="text" danger icon={<DeleteOutlined />} aria-label="حذف شرط سنجه" onClick={() => set(mode, rules.filter((_, j) => j !== i))} />
          </Space>
        );
      })}
      <div>
        <Button size="small" icon={<PlusOutlined />} disabled={!measures.length}
          onClick={() => set(mode, [...rules, { field: measures[0].key, op: "gt", value: null }])}>شرط روی سنجه</Button>
      </div>
    </Card>
  );
}
