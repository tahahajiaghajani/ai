// «هدف و آستانه‌ها» of a report's measures: the target, the red line, which way is better, the gauge's scale and the table's
// cell rules — kept in the report's Visual (checked again by the server, Visuals.cs).
import { useState } from "react";
import { Alert, Button, Form, InputNumber, Modal, Segmented, Select, Space, Typography } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import type { CellRule, Goal, ResultColumn } from "./api";
import { goalError } from "./charts/goals";

const OPS = [{ value: "gt", label: "بیشتر از" }, { value: "gte", label: "دست‌کم" }, { value: "lt", label: "کمتر از" }, { value: "lte", label: "حداکثر" }];
const COLORS = [{ value: "good", label: "سبز" }, { value: "warning", label: "زرد" }, { value: "critical", label: "قرمز" }];

/** A percentage is entered in percent (۹۵) and kept as the ratio its values are (0.95). */
const factor = (m: ResultColumn) => (m.format === "percent" ? 100 : 1);
const num = (v: unknown): number | null => (typeof v === "number" && isFinite(v) ? v : null);
const times = (v: number | null | undefined, k: number) => (v === null || v === undefined ? null : Math.round(v * k * 1e9) / 1e9);

interface FormValues {
  better: "higher" | "lower";
  target: number | null;
  critical: number | null;
  min: number | null;
  max: number | null;
  rules?: ({ op?: CellRule["op"]; value?: number | null; color?: CellRule["color"] } | undefined)[];
}

/** The goal the form describes, in the measure's own unit; only what was filled in. */
export function goalOf(v: FormValues, k: number): Goal {
  const g: Goal = {};
  if (v.better === "lower") g.better = "lower";
  for (const name of ["target", "critical", "min", "max"] as const) {
    const x = num(v[name]);
    if (x !== null) g[name] = times(x, 1 / k);
  }
  const rules = (v.rules ?? []).filter((r): r is { op: CellRule["op"]; value: number; color: CellRule["color"] } => !!r?.op && num(r.value) !== null && !!r.color);
  if (rules.length) g.rules = rules.map((r) => ({ op: r.op, value: times(r.value, 1 / k)!, color: r.color }));
  return g;
}

export function GoalEditor({ open, onClose, measures, goals, onSave }: {
  open: boolean;
  onClose: () => void;
  measures: ResultColumn[];
  goals?: Record<string, Goal>;
  onSave: (goals: Record<string, Goal>) => void;
}) {
  return (
    <Modal title="هدف و آستانه‌ها" open={open} onCancel={onClose} footer={null} destroyOnHidden>
      {measures.length > 0 && <GoalForm measures={measures} goals={goals ?? {}} onSave={(g) => { onSave(g); onClose(); }} />}
    </Modal>
  );
}

function GoalForm({ measures, goals, onSave }: { measures: ResultColumn[]; goals: Record<string, Goal>; onSave: (goals: Record<string, Goal>) => void }) {
  const [key, setKey] = useState(measures[0].key);
  const [error, setError] = useState<string | null>(null);
  const m = measures.find((x) => x.key === key) ?? measures[0];
  const k = factor(m);
  const g = goals[m.key];
  const initial: FormValues = {
    better: g?.better ?? "higher", target: times(g?.target, k), critical: times(g?.critical, k), min: times(g?.min, k), max: times(g?.max, k),
    rules: (g?.rules ?? []).map((r) => ({ ...r, value: times(r.value, k) })),
  };
  const unit = m.format === "percent" ? "٪" : undefined;
  const save = (v: FormValues) => {
    const goal = goalOf(v, k);
    const problem = goalError(goal);
    if (problem) return setError(problem);
    const next = { ...goals };
    if (Object.keys(goal).length === 0 || (Object.keys(goal).length === 1 && goal.better)) delete next[m.key];
    else next[m.key] = goal;
    onSave(next);
  };
  return (
    <>
      {measures.length > 1 && (
        <Select style={{ width: "100%", marginBottom: 12 }} value={m.key} aria-label="سنجه" onChange={(x) => { setKey(x); setError(null); }}
          options={measures.map((x) => ({ value: x.key, label: x.label }))} />
      )}
      {/* one form per measure: switching loads that measure's goal */}
      <Form key={m.key} layout="vertical" initialValues={initial} onFinish={save} onValuesChange={() => setError(null)}>
        <Form.Item name="better" label="بهتر است">
          <Segmented options={[{ value: "higher", label: "بیشتر باشد" }, { value: "lower", label: "کمتر باشد" }]} />
        </Form.Item>
        <Space wrap>
          <Form.Item name="target" label="هدف" extra="از اینجا سبز"><InputNumber aria-label="هدف" suffix={unit} /></Form.Item>
          <Form.Item name="critical" label="مرز قرمز" extra="میان هدف و این مرز زرد"><InputNumber aria-label="مرز قرمز" suffix={unit} /></Form.Item>
        </Space>
        <Space wrap>
          <Form.Item name="min" label="ابتدای عقربه"><InputNumber aria-label="ابتدای عقربه" suffix={unit} /></Form.Item>
          <Form.Item name="max" label="انتهای عقربه"><InputNumber aria-label="انتهای عقربه" suffix={unit} /></Form.Item>
        </Space>
        <Typography.Text strong>رنگ خانه‌های جدول</Typography.Text>
        <Form.List name="rules">
          {(fields, { add, remove }) => (
            <div style={{ marginTop: 8 }}>
              {fields.map((f) => (
                <Space key={f.key} align="baseline" wrap>
                  <Form.Item name={[f.name, "op"]} rules={[{ required: true, message: "مقایسه" }]}><Select style={{ width: 110 }} options={OPS} aria-label="مقایسه" /></Form.Item>
                  <Form.Item name={[f.name, "value"]} rules={[{ required: true, message: "عدد" }]}><InputNumber aria-label="مقدار" suffix={unit} /></Form.Item>
                  <Form.Item name={[f.name, "color"]} rules={[{ required: true, message: "رنگ" }]}><Select style={{ width: 90 }} options={COLORS} aria-label="رنگ" /></Form.Item>
                  <Button type="text" icon={<DeleteOutlined />} aria-label="حذف قاعده" onClick={() => remove(f.name)} />
                </Space>
              ))}
              {fields.length < 10 && <Button size="small" icon={<PlusOutlined />} onClick={() => add({ op: "lt", color: "critical" })}>قاعدهٔ تازه</Button>}
            </div>
          )}
        </Form.List>
        {error && <Alert type="error" showIcon title={error} style={{ marginTop: 12 }} />}
        <Button type="primary" htmlType="submit" block style={{ marginTop: 16 }}>اعمال</Button>
      </Form>
    </>
  );
}
