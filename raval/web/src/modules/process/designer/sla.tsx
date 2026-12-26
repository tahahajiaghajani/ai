// A step's or a case's deadline and goal, and the escalation levels of a step (server: EngineRun.DueAndWarn,
// ProcessEngine.Escalate, Linter.CheckDue / EscalationOn).
import { useState } from "react";
import { Button, Card, Col, InputNumber, Radio, Row, Select, Switch } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { faNum } from "@/lib/persian";
import { AssignmentEditor, DurationInput, Field, LazyInput, type PersonVariable } from "./editors";

export type DueSource = "none" | "fixed" | "expression" | "decision";

export const DUE_SOURCES: { value: DueSource; label: string }[] = [
  { value: "none", label: "بدون مهلت" },
  { value: "fixed", label: "مدت ثابت" },
  { value: "expression", label: "از فرم یا یک عبارت (مدت، تاریخ یا تعداد روز)" },
  { value: "decision", label: "از جدول تصمیم (مثلاً به تفکیک محصول یا مبلغ)" },
];

/** Where the deadline comes from: a decision table, else an expression, else a fixed duration (the engine's order too). */
export function dueSource(v?: Record<string, any> | null): DueSource {
  if (!v) return "none";
  if (v.decisionKey) return "decision";
  if (v.expression) return "expression";
  return "fixed";
}

/** The definition with only what the chosen source uses: switching from a table to an expression drops the table. */
export function withDueSource(v: Record<string, any> | null | undefined, source: DueSource): Record<string, any> | undefined {
  if (source === "none") return undefined;
  const { expression, decisionKey, decisionOutput, ...rest } = v ?? {};
  if (source === "expression") return { ...rest, expression };
  if (source === "decision") return { ...rest, decisionKey, decisionOutput };
  return { ...rest, duration: rest.duration ?? "P1D" };
}

export type GoalMode = "auto" | "goal" | "warnBefore";

export const GOAL_MODES: { value: GoalMode; label: string }[] = [
  { value: "auto", label: "۸۰٪ زمان تا مهلت" },
  { value: "goal", label: "مدتی پس از شروع" },
  { value: "warnBefore", label: "مدتی پیش از مهلت" },
];

export const goalMode = (v?: Record<string, any> | null): GoalMode => (v?.goal ? "goal" : v?.warnBefore ? "warnBefore" : "auto");

/** The deadline (مهلت) and the goal (هدف: the at-risk warning) of a step or of the whole case. */
export function DueEditor({ value, onChange, decisions }: {
  value?: Record<string, any> | null;
  onChange: (v: Record<string, any> | undefined) => void;
  decisions: { key: string; name: string }[];
}) {
  const v = value ?? undefined;
  // the choice outlives an empty field: «از فرم» stays chosen until an expression is typed
  const [source, setSource] = useState<DueSource>(dueSource(v));
  const [goal, setGoal] = useState<GoalMode>(goalMode(v));
  const set = (patch: Record<string, any>) => onChange({ ...v, ...patch });
  const fallback = (
    <Field label="اگر چیزی نداد" help="خالی: بدون مهلت">
      <DurationInput value={v?.duration} onChange={(duration) => set({ duration })} />
    </Field>
  );
  return (
    <div>
      <Field label="مهلت">
        <Select value={source} options={DUE_SOURCES} aria-label="منبع مهلت" onChange={(s: DueSource) => { setSource(s); onChange(withDueSource(v, s)); }} />
      </Field>
      {source === "fixed" && (
        <Field label="مدت"><DurationInput value={v?.duration} allowEmpty={false} onChange={(duration) => set({ duration })} /></Field>
      )}
      {source === "expression" && (
        <>
          <Field label="عبارت مهلت" help="فیلد تاریخِ وعده به مشتری (مثل promisedDate)، یا عبارتی که مدت (P3D)، تاریخ یا تعداد روز می‌دهد">
            <LazyInput ltr value={v?.expression} placeholder="amount > 5000000000 ? 'P5D' : 'P2D'" onCommit={(expression) => set({ expression: expression || undefined })} />
          </Field>
          {fallback}
        </>
      )}
      {source === "decision" && (
        <>
          <Field label="جدول تصمیم" help="خروجی deadline (یا تنها خروجی جدول) مهلت است و خروجی goal، اگر باشد، هدف">
            <Select showSearch optionFilterProp="label" value={v?.decisionKey} aria-label="جدول تصمیم مهلت"
              options={decisions.map((d) => ({ value: d.key, label: d.name }))} onChange={(decisionKey) => set({ decisionKey })} />
          </Field>
          <Field label="ستون مهلت (اختیاری)">
            <LazyInput ltr value={v?.decisionOutput} placeholder="deadline" onCommit={(decisionOutput) => set({ decisionOutput: decisionOutput || undefined })} />
          </Field>
          {fallback}
        </>
      )}
      {source !== "none" && (
        <Row gutter={8}>
          <Col span={16}>
            <Field label="هدف (هشدار رو به تأخیر)">
              <Select value={goal} options={GOAL_MODES} aria-label="هدف" onChange={(m: GoalMode) => {
                setGoal(m);
                set({ goal: m === "goal" ? v?.goal ?? "PT4H" : undefined, warnBefore: m === "warnBefore" ? v?.warnBefore ?? "PT2H" : undefined });
              }} />
            </Field>
          </Col>
          <Col span={8}>
            <Field label="زمان کاری" help="روزها و ساعت‌های کاری و تعطیلات تقویم سازمان">
              <Switch checked={v?.businessTime !== false} onChange={(businessTime) => set({ businessTime })} />
            </Field>
          </Col>
          {goal === "goal" && <Col span={24}><Field label="هدف: پس از"><DurationInput value={v?.goal} allowEmpty={false} onChange={(g) => set({ goal: g })} /></Field></Col>}
          {goal === "warnBefore" && (
            <Col span={24}><Field label="هدف: پیش از مهلت"><DurationInput value={v?.warnBefore} allowEmpty={false} onChange={(warnBefore) => set({ warnBefore })} /></Field></Col>
          )}
        </Row>
      )}
    </div>
  );
}

// ------------------------------------------------------------------------------------------ escalation levels
export const ESCALATION_ON: { value: string; label: string }[] = [
  { value: "goal", label: "در زمان هدف" },
  { value: "deadline", label: "در مهلت" },
  { value: "pastDeadline", label: "مدتی پس از گذشت مهلت" },
  { value: "start", label: "مدتی پس از شروع کار" },
];

/** When a level fires; older rows without «on»: after their time from the start, else at the deadline (Linter.EscalationOn). */
export const escalationOn = (e: Record<string, any>): string => (ESCALATION_ON.some((o) => o.value === e.on) ? e.on : e.after ? "start" : "deadline");

/** A level's name as the case history shows it: its label, else «سطح n». */
export const escalationLabel = (e: Record<string, any>, i: number): string => (typeof e.label === "string" && e.label.trim() ? e.label.trim() : `سطح ${faNum(i + 1)}`);

/** The escalation levels of a step: when each fires, whether it notifies or hands the task over, and to whom. */
export function EscalationsEditor({ value, onChange, roles, unitKinds, userTasks, skills, hasDue, personVariables }: {
  value?: Record<string, any>[] | null;
  onChange: (v: Record<string, any>[]) => void;
  roles: { id: string; name: string }[];
  unitKinds: string[];
  userTasks: { id: string; name: string }[];
  skills?: { id: string; name: string; category?: string | null }[];
  hasDue: boolean;
  personVariables?: PersonVariable[];
}) {
  const rows = value ?? [];
  const set = (i: number, patch: Record<string, any>) => onChange(rows.map((r, j) => (j === i ? { ...r, ...patch } : r)));
  const at = (i: number, on: string) => {
    const e = rows[i];
    const timed = on === "start" || on === "pastDeadline";
    set(i, { on, after: timed ? e.after ?? (on === "start" ? "P1D" : "PT4H") : undefined, repeat: on === "pastDeadline" ? e.repeat : undefined, times: on === "pastDeadline" ? e.times : undefined });
  };
  return (
    <div>
      {rows.map((e, i) => {
        const on = escalationOn(e);
        return (
          <Card key={i} size="small" style={{ marginBottom: 8 }} title={escalationLabel(e, i)}
            extra={<Button type="text" danger icon={<DeleteOutlined />} aria-label="حذف سطح" onClick={() => onChange(rows.filter((_, j) => j !== i))} />}>
            <Field label="برچسب سطح" help="در سابقهٔ پرونده و گزارش رخدادها با همین نام ثبت می‌شود">
              <LazyInput value={e.label} placeholder={`سطح ${faNum(i + 1)}`} onCommit={(label) => set(i, { label: label || undefined })} />
            </Field>
            <Row gutter={8}>
              <Col span={on === "start" || on === "pastDeadline" ? 12 : 24}>
                <Field label="زمان"><Select value={on} options={ESCALATION_ON} aria-label="زمان تشدید" onChange={(o) => at(i, o)} /></Field>
              </Col>
              {(on === "start" || on === "pastDeadline") && (
                <Col span={12}>
                  <Field label={on === "start" ? "پس از شروع" : "پس از مهلت"}>
                    <DurationInput value={e.after} allowEmpty={false} onChange={(after) => set(i, { after })} />
                  </Field>
                </Col>
              )}
            </Row>
            {on === "pastDeadline" && (
              <Row gutter={8}>
                <Col span={14}>
                  <Field label="تکرار هر (اختیاری)"><DurationInput value={e.repeat} onChange={(repeat) => set(i, { repeat, times: repeat ? e.times ?? 2 : undefined })} /></Field>
                </Col>
                {e.repeat && (
                  <Col span={10}>
                    <Field label="چند بار در کل">
                      <InputNumber min={1} max={100} value={e.times ?? 2} onChange={(times) => set(i, { times: times ?? 1 })} style={{ width: "100%" }} />
                    </Field>
                  </Col>
                )}
              </Row>
            )}
            {!hasDue && on !== "start" && <div className="muted" style={{ fontSize: 12, marginBottom: 8 }}>این سطح به هدف یا مهلت بسته است اما برای کار مهلتی تعیین نشده است.</div>}
            <Field label="کار">
              <Radio.Group value={e.action === "reassign" ? "reassign" : "notify"} optionType="button" onChange={(x) => set(i, { action: x.target.value })}
                options={[{ value: "notify", label: "اعلان" }, { value: "reassign", label: "سپردن کار" }]} />
            </Field>
            <Field label={e.action === "reassign" ? "سپردن به" : "اعلان به"} help="خالی: مدیر کسی که کار را در دست دارد">
              <AssignmentEditor value={e.to} onChange={(to) => set(i, { to })} roles={roles} unitKinds={unitKinds} userTasks={userTasks} skills={skills} allowNone
                personVariables={personVariables} />
            </Field>
          </Card>
        );
      })}
      <Button size="small" icon={<PlusOutlined />}
        onClick={() => onChange([...rows, rows.length === 0 ? { on: "deadline", action: "notify" } : { on: "pastDeadline", after: "P1D", action: "notify" }])}>
        افزودن سطح تشدید
      </Button>
    </div>
  );
}
