// Small editors of the properties panel. Inputs commit on blur (one undo step per edit, not per key).
import { useEffect, useState, type ReactNode } from "react";
import { Alert, Button, Checkbox, Col, Form, Input, InputNumber, Row, Select, Switch, Tooltip, theme } from "antd";
import { DeleteOutlined, PlusOutlined, QuestionCircleOutlined } from "@ant-design/icons";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import type { ConnectionRef } from "../api";
import { inlineCredentials, secretNames } from "./credentials";
import { SKILL_LEVELS } from "@/lib/skills";

/**
 * Commits what is still being typed: a LazyInput writes to the diagram only on blur, so anything that reads the diagram
 * while one has focus (Ctrl+S, which does not move the focus) blurs it first. React runs the blur handler synchronously.
 */
export function flushPendingEdits() {
  const el = document.activeElement;
  if (el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement) el.blur();
}

export function LazyInput({ value, onCommit, placeholder, ltr, textarea, rows = 3, disabled }: {
  value?: string | null;
  onCommit: (v: string) => void;
  placeholder?: string;
  ltr?: boolean;
  textarea?: boolean;
  rows?: number;
  disabled?: boolean;
}) {
  const [v, setV] = useState(value ?? "");
  useEffect(() => setV(value ?? ""), [value]);
  const commit = () => { if ((value ?? "") !== v) onCommit(v); };
  const style = ltr ? { direction: "ltr" as const, textAlign: "left" as const, fontFamily: "monospace" } : undefined;
  return textarea ? (
    <Input.TextArea rows={rows} value={v} onChange={(e) => setV(e.target.value)} onBlur={commit} placeholder={placeholder} style={style} disabled={disabled} />
  ) : (
    <Input value={v} onChange={(e) => setV(e.target.value)} onBlur={commit} onPressEnter={commit} placeholder={placeholder} style={style} disabled={disabled} />
  );
}

export function Field({ label, help, children }: { label: string; help?: string; children: ReactNode }) {
  const { token } = theme.useToken();
  return (
    <Form.Item
      label={
        <span>
          {label}
          {help && (
            <Tooltip title={help}>
              <QuestionCircleOutlined style={{ marginInlineStart: 4, color: token.colorTextTertiary }} />
            </Tooltip>
          )}
        </span>
      }
    >
      {children}
    </Form.Item>
  );
}

/** Rows of small objects (mappings, headers, outcomes …) with add/remove. */
export function ListEditor<T extends Record<string, any>>({ value, onChange, columns, empty, addLabel = "افزودن" }: {
  value?: T[] | null;
  onChange: (v: T[]) => void;
  columns: { key: keyof T & string; placeholder: string; width?: number; ltr?: boolean; render?: (v: any, set: (x: any) => void) => ReactNode }[];
  empty: T;
  addLabel?: string;
}) {
  const rows = value ?? [];
  const set = (i: number, key: string, x: any) => onChange(rows.map((r, j) => (j === i ? { ...r, [key]: x } : r)));
  return (
    <div>
      {rows.map((r, i) => (
        <Row key={i} gutter={4} style={{ marginBottom: 4 }} wrap={false}>
          {columns.map((c) => (
            <Col key={c.key} flex={c.width ? `${c.width}px` : 1}>
              {c.render ? c.render(r[c.key], (x) => set(i, c.key, x)) : (
                <LazyInput value={r[c.key] ?? ""} placeholder={c.placeholder} ltr={c.ltr} onCommit={(x) => set(i, c.key, x)} />
              )}
            </Col>
          ))}
          <Col flex="32px">
            <Button type="text" danger icon={<DeleteOutlined />} onClick={() => onChange(rows.filter((_, j) => j !== i))} />
          </Col>
        </Row>
      ))}
      <Button size="small" icon={<PlusOutlined />} onClick={() => onChange([...rows, { ...empty }])}>
        {addLabel}
      </Button>
    </div>
  );
}

/**
 * The number and unit the picker shows for a duration: only when it has exactly one part (P3D, PT4H, PT30M). A combined
 * one (P1DT4H, PT1H30M), months or an expression is edited as text, or the picker would show a part and drop the rest.
 */
export function durationParts(value?: string | null): { n: number | null; unit: "D" | "H" | "M" } | null {
  if (!value) return { n: null, unit: "D" };
  const m = /^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?)?$/.exec(value);
  if (!m) return null;
  const parts = ([[m[1], "D"], [m[2], "H"], [m[3], "M"]] as const).filter(([x]) => x !== undefined);
  if (parts.length > 1) return null;
  return parts.length ? { n: +parts[0][0]!, unit: parts[0][1] } : { n: null, unit: "D" };
}

/** ISO 8601 duration with a friendly picker: number + unit (P3D, PT4H, PT30M); other durations as text. */
export function DurationInput({ value, onChange: change, allowEmpty = true }: { value?: string | null; onChange?: (v: string | undefined) => void; allowEmpty?: boolean }) {
  const onChange = (v: string | undefined) => change?.(v);
  const parsed = durationParts(value);
  const write = (num: number | null, u: string) => {
    if (num === null || num === undefined) return onChange(allowEmpty ? undefined : "P1D");
    onChange(u === "D" ? `P${num}D` : u === "H" ? `PT${num}H` : `PT${num}M`);
  };
  if (!parsed) return <LazyInput value={value} ltr onCommit={(x) => onChange(x || undefined)} />;
  const { n, unit } = parsed;
  return (
    <Row gutter={4} wrap={false}>
      <Col flex={1}>
        <InputNumber min={1} value={n} onChange={(x) => write(x as number | null, unit)} style={{ width: "100%" }} placeholder="—" />
      </Col>
      <Col flex="110px">
        <Select value={unit} onChange={(u) => write(n ?? 1, u)} options={[{ value: "D", label: "روز" }, { value: "H", label: "ساعت" }, { value: "M", label: "دقیقه" }]} />
      </Col>
    </Row>
  );
}

export const RULES: { value: string; label: string }[] = [
  { value: "user", label: "کاربر مشخص" },
  { value: "candidates", label: "صف (کاربران، گروه‌ها، واحدها، سمت‌ها)" },
  { value: "initiator", label: "آغازگر پرونده" },
  { value: "roleInUnit", label: "سمت در یک واحد (شعبهٔ آغازگر یا شعبهٔ پرونده)" },
  { value: "initiatorManager", label: "مدیر مستقیم آغازگر" },
  { value: "personManager", label: "مدیر شخصی که در فرم یا یک متغیر آمده" },
  { value: "previousAssigneeManager", label: "مدیر انجام‌دهندهٔ مرحلهٔ قبل" },
  { value: "managerChain", label: "زنجیرهٔ مدیران (چند سطح بالاتر)" },
  { value: "unitManager", label: "رئیس یک واحد" },
  { value: "sameAs", label: "همان انجام‌دهندهٔ مرحلهٔ دیگر" },
  { value: "roundRobin", label: "چرخشی بین افراد" },
  { value: "leastLoaded", label: "کم‌بارترین فرد" },
  { value: "skill", label: "بر اساس مهارت" },
  { value: "expression", label: "عبارت (پیشرفته)" },
  { value: "variable", label: "از یک متغیر یا فیلد فرم" },
  { value: "lane", label: "قاعدهٔ خط (lane)" },
];

/** Rules that find a manager (server: Linter.ManagerRules): they may pass over the person the step is about. */
export const MANAGER_RULES = ["unitManager", "initiatorManager", "personManager", "previousAssigneeManager", "managerChain"];

/** A variable of the case that holds a person: a person field of one of the process's forms. */
export interface PersonVariable { value: string; label: string }

/** The person fields of the process's forms as variables (each key once, the first form's label). */
export function personVariablesOf(forms: ({ fields: { key: string; label: string; type: string }[] } | undefined)[]): PersonVariable[] {
  const seen = new Map<string, PersonVariable>();
  for (const f of forms)
    for (const field of f?.fields ?? [])
      if (field.type === "user" && !seen.has(field.key)) seen.set(field.key, { value: field.key, label: `${field.label} (${field.key})` });
  return [...seen.values()];
}

/** A pick among the person variables; a name the forms do not have (set by a script, an older model) stays listed. */
function PersonVariableSelect({ value, onChange, options, placeholder, label }: {
  value?: string; onChange: (v: string | undefined) => void; options: PersonVariable[]; placeholder: string; label: string;
}) {
  const all = value && !options.some((o) => o.value === value) ? [...options, { value, label: value }] : options;
  return (
    <Select style={{ width: "100%" }} allowClear showSearch optionFilterProp="label" value={value || undefined} placeholder={placeholder} aria-label={label}
      options={all} notFoundContent="فرم‌های این فرایند فیلد شخص ندارند" onChange={(v) => onChange(v || undefined)} />
  );
}

/** Where a role-in-unit or unit-manager rule finds its unit. */
export const UNIT_SOURCES: { value: string; label: string }[] = [
  { value: "initiator", label: "واحد آغازگر پرونده" },
  { value: "variable", label: "واحدی که در فرم یا یک متغیر آمده" },
  { value: "fixed", label: "یک واحد مشخص" },
  { value: "expression", label: "عبارت (پیشرفته)" },
];

const UNIT_KIND_LABEL: Record<string, string> = { organization: "سازمان", region: "منطقه/استان", branch: "شعبه", department: "اداره", team: "گروه کاری" };

/**
 * The rule as the editor shows it: «سمت در واحد آغازگر» of older models (initiatorRole) is a role in a unit whose unit
 * comes from the initiator, and a unit manager with a fixed {unitId} and no source is a fixed unit.
 */
export function normalizeAssignment(v?: Record<string, any> | null): Record<string, any> {
  const a = { ...(v ?? {}) };
  if (a.rule === "initiatorRole") return { ...a, rule: "roleInUnit", unitFrom: "initiator" };
  if (a.rule === "unitManager" && !a.unitFrom) return { ...a, unitFrom: a.unitId ? "fixed" : "initiator" };
  if (a.rule === "roleInUnit" && !a.unitFrom) return { ...a, unitFrom: "initiator" };
  return a;
}

/** The unit of a role-in-unit or unit-manager rule: its source and the nearest unit of a kind above it. */
function UnitSourceEditor({ v, set, unitKinds }: { v: Record<string, any>; set: (patch: Record<string, any>) => void; unitKinds: string[] }) {
  const from = v.unitFrom ?? "initiator";
  return (
    <>
      <Select style={{ width: "100%", marginBottom: 6 }} value={from} options={UNIT_SOURCES} aria-label="منبع واحد"
        onChange={(unitFrom) => set({ unitFrom, unitId: undefined, unitName: undefined, unitVariable: undefined, unitExpression: undefined })} />
      {from === "variable" && (
        <div style={{ marginBottom: 6 }}>
          <LazyInput ltr value={v.unitVariable} placeholder="branch یا branch.code" onCommit={(unitVariable) => set({ unitVariable: unitVariable || undefined })} />
          <div className="muted" style={{ fontSize: 12 }}>شناسه، کد یا نام واحد را در این متغیر بگذارید.</div>
        </div>
      )}
      {from === "fixed" && (
        <div style={{ marginBottom: 6 }}>
          <PrincipalPicker types={["org_unit"]} style={{ width: "100%" }} placeholder="واحد"
            value={v.unitId ? { type: "org_unit", id: v.unitId, name: v.unitName ?? "" } : null}
            onChange={(p: Principal | null) => set({ unitId: p?.id ?? undefined, unitName: p?.name })} />
        </div>
      )}
      {from === "expression" && (
        <div style={{ marginBottom: 6 }}>
          <LazyInput ltr value={v.unitExpression} placeholder="amount > 5e9 ? 'HQ-CREDIT' : branchCode" onCommit={(unitExpression) => set({ unitExpression: unitExpression || undefined })} />
        </div>
      )}
      <Select style={{ width: "100%", marginBottom: 6 }} allowClear placeholder="نزدیک‌ترین واحد بالاتر از نوع … (اختیاری، مثلاً شعبه)" value={v.unitKind}
        options={unitKinds.map((k) => ({ value: k, label: UNIT_KIND_LABEL[k] ?? k }))} onChange={(unitKind) => set({ unitKind })} />
    </>
  );
}

/** Who does a task: the assignment rule and its parameters. */
export function AssignmentEditor({ value, onChange, roles, unitKinds, userTasks, allowNone, skills = [], personVariables = [] }: {
  value?: Record<string, any> | null;
  onChange: (v: Record<string, any> | undefined) => void;
  roles: { id: string; name: string }[];
  unitKinds: string[];
  userTasks: { id: string; name: string }[];
  allowNone?: boolean;
  skills?: { id: string; name: string; category?: string | null }[];
  /** The case's variables that hold a person (personVariablesOf): whose manager, and whom the step is about. */
  personVariables?: PersonVariable[];
}) {
  const v = normalizeAssignment(value);
  const rule: string | undefined = v.rule;
  const set = (patch: Record<string, any>) => onChange({ ...v, ...patch });
  const principals: Principal[] = (v.principals ?? []).map((p: any) => ({ type: p.type, id: p.id, name: p.name ?? p.id }));
  const setPrincipals = (ps: Principal[]) => set({ principals: ps.length ? ps.map((p) => ({ type: p.type, id: p.id, name: p.name })) : undefined });
  const subUnits = (label: string) => (
    <Checkbox checked={!!v.includeSubUnits} onChange={(e) => set({ includeSubUnits: e.target.checked || undefined })} style={{ marginTop: 6 }}>
      {label}
    </Checkbox>
  );
  return (
    <div>
      <Select
        style={{ width: "100%", marginBottom: 8 }}
        value={rule}
        allowClear={allowNone}
        placeholder="قاعدهٔ تخصیص"
        options={RULES}
        aria-label="قاعدهٔ تخصیص"
        onChange={(r) => (r ? onChange({ rule: r, ...(r === "roleInUnit" || r === "unitManager" ? { unitFrom: "initiator" } : {}) }) : onChange(undefined))}
      />
      {(rule === "user" || rule === "candidates" || rule === "roundRobin" || rule === "leastLoaded") && (
        <>
          <PrincipalPicker
            multiple
            types={rule === "user" ? ["user"] : ["user", "group", "org_unit", "role"]}
            value={principals}
            style={{ width: "100%" }}
            onChange={setPrincipals}
          />
          {rule !== "user" && subUnits("واحدها و سمت‌های واحدها با زیرواحدهایشان")}
          {(rule === "roundRobin" || rule === "leastLoaded") && (
            <div className="muted" style={{ fontSize: 12, marginTop: 4 }}>
              کسانی که در مرخصی‌اند (جانشین دارند)، بیرون از ساعت کاری خود هستند یا ظرفیتشان پر است کنار گذاشته می‌شوند؛ کم‌باری با اولویت و مهلت کارهای باز سنجیده می‌شود.
            </div>
          )}
        </>
      )}
      {rule === "roleInUnit" && (
        <>
          <Select style={{ width: "100%", marginBottom: 6 }} placeholder="سمت" value={v.roleId} showSearch optionFilterProp="label" aria-label="سمت"
            options={roles.map((r) => ({ value: r.id, label: r.name }))}
            onChange={(roleId) => set({ rule: "roleInUnit", roleId, roleName: roles.find((r) => r.id === roleId)?.name })} />
          <UnitSourceEditor v={v} set={(p) => set({ rule: "roleInUnit", ...p })} unitKinds={unitKinds} />
          <Select style={{ width: "100%" }} value={v.pick ?? "queue"} aria-label="چند دارنده"
            options={[{ value: "queue", label: "چند دارنده: صف مشترک آن‌ها" }, { value: "leastLoaded", label: "چند دارنده: کم‌بارترینِ در دسترس" }]}
            onChange={(pick) => set({ rule: "roleInUnit", pick: pick === "queue" ? undefined : pick })} />
          {subUnits("دارندگان سمت در زیرواحدها هم")}
        </>
      )}
      {rule === "managerChain" && (
        <InputNumber min={1} max={10} value={v.levels ?? 1} onChange={(levels) => set({ levels })} prefix="سطح" style={{ width: "100%" }} />
      )}
      {rule === "unitManager" && <UnitSourceEditor v={v} set={set} unitKinds={unitKinds} />}
      {rule === "personManager" && (
        <PersonVariableSelect value={v.variable} onChange={(variable) => set({ variable })} options={personVariables}
          placeholder="شخص (فیلد شخص فرم)" label="شخصی که مدیرش کار را می‌گیرد" />
      )}
      {rule && MANAGER_RULES.includes(rule) && (
        <div style={{ marginTop: 6 }}>
          <Checkbox checked={!!v.skipSubject} onChange={(e) => set(e.target.checked ? { skipSubject: true } : { skipSubject: undefined, subjectVariable: undefined })}>
            اگر مدیر، خودِ همین شخص بود، به مدیر بالاتر برسد
          </Checkbox>
          {v.skipSubject && (
            <div style={{ marginTop: 6 }}>
              <PersonVariableSelect value={v.subjectVariable} onChange={(subjectVariable) => set({ subjectVariable })} options={personVariables}
                placeholder="آغازگر پرونده" label="شخصی که این مرحله دربارهٔ اوست" />
              <div className="muted" style={{ fontSize: 12 }}>شخصی که این مرحله دربارهٔ اوست؛ خالی یعنی آغازگر پرونده.</div>
            </div>
          )}
        </div>
      )}
      {rule === "skill" && (
        <>
          <ListEditor
            value={v.skills ?? []}
            empty={{ skillId: undefined, minLevel: 1 }}
            addLabel="افزودن مهارت"
            onChange={(rows) => set({ skills: rows.length ? rows : undefined })}
            columns={[
              {
                key: "skillId", placeholder: "مهارت",
                render: (x, setX) => (
                  <Select style={{ width: "100%" }} value={x} placeholder="مهارت" showSearch optionFilterProp="label" aria-label="مهارت"
                    options={skills.map((s) => ({ value: s.id, label: s.category ? `${s.name} (${s.category})` : s.name }))} onChange={setX} />
                ),
              },
              {
                key: "minLevel", placeholder: "کمینهٔ سطح", width: 150,
                render: (x, setX) => (
                  <Select style={{ width: "100%" }} value={x ?? 1} aria-label="کمینهٔ سطح" onChange={setX}
                    options={SKILL_LEVELS.map((l) => ({ value: l.value, label: `${l.label} یا بالاتر` }))} />
                ),
              },
            ]}
          />
          {skills.length === 0 && <div className="muted" style={{ fontSize: 12 }}>هنوز مهارتی تعریف نشده است (مدیریت ← مهارت‌ها و ظرفیت).</div>}
          <div style={{ marginTop: 6 }}>
            <PrincipalPicker multiple types={["user", "group", "org_unit", "role"]} value={principals} style={{ width: "100%" }}
              placeholder="فقط از میان … (اختیاری)" onChange={setPrincipals} />
          </div>
          <Select style={{ width: "100%", marginTop: 6 }} value={v.pick ?? "leastLoaded"} aria-label="انتخاب از میان واجدان"
            options={[{ value: "leastLoaded", label: "کم‌بارترینِ در دسترس واجد شرایط" }, { value: "queue", label: "صف مشترک همهٔ واجدان شرایط" }]}
            onChange={(pick) => set({ pick: pick === "leastLoaded" ? undefined : pick })} />
        </>
      )}
      {rule === "sameAs" && (
        <Select style={{ width: "100%" }} placeholder="مرحله" value={v.nodeId} options={userTasks.map((t) => ({ value: t.id, label: t.name }))} onChange={(nodeId) => set({ nodeId })} />
      )}
      {rule === "expression" && (
        <>
          <LazyInput textarea rows={2} ltr value={v.expression} placeholder={'approverId یا ["ali", "group:کارشناسان", "role:branch_head@B12"]'} onCommit={(expression) => set({ expression })} />
          {subUnits("واحدهایی که برمی‌گرداند با زیرواحدهایشان")}
        </>
      )}
      {rule === "variable" && (
        <>
          <LazyInput ltr value={v.variable} placeholder="approver" onCommit={(variable) => set({ variable })} />
          <div className="muted" style={{ fontSize: 12 }}>کاربر، «group:نام گروه»، «unit:کد واحد» یا «role:کد سمت@کد واحد» — یا فهرستی از آن‌ها.</div>
          {subUnits("واحدهایی که در آن آمده با زیرواحدهایشان")}
        </>
      )}
    </div>
  );
}

export const CONNECTORS = [
  { value: "http", label: "فراخوانی REST/HTTP" },
  { value: "soap", label: "فراخوانی SOAP (ESB بانک)" },
  { value: "email", label: "ارسال ایمیل" },
  { value: "notification", label: "اعلان درون‌برنامه‌ای" },
  { value: "formRecord", label: "ثبت یا به‌روزرسانی رکورد فرم" },
  { value: "ai", label: "کار هوش مصنوعی" },
  { value: "setVariables", label: "مقداردهی متغیرها" },
  { value: "dmn", label: "جدول تصمیم" },
];

/**
 * The connection a REST or SOAP call goes through: its base URL and credentials (authentication, secret headers, secret
 * values read as {{secret.name}}) live on the server, never in the model. Warns about credentials typed into the task
 * (the server refuses to store them) and about secret values the connection does not have.
 */
export function ConnectionPicker({ c, set, connections }: { c: Record<string, any>; set: (patch: Record<string, any>) => void; connections: ConnectionRef[] }) {
  const conn = connections.find((x) => x.name === c.connection);
  const typed = inlineCredentials(c);
  const secrets = secretNames(c);
  const missing = conn ? secrets.filter((s) => !conn.values.includes(s)) : [];
  return (
    <>
      <Field label="اتصال" help="نشانی پایه و اعتبارنامه‌ها (احراز هویت، سرآیندها و مقدارهای محرمانه) از اتصال می‌آید؛ مدل هرگز اعتبارنامه نگه نمی‌دارد.">
        <Select allowClear showSearch optionFilterProp="label" value={c.connection} placeholder="بدون اتصال (بدون اعتبارنامه)"
          notFoundContent="اتصالی به شما سپرده نشده است"
          options={connections.map((x) => ({ value: x.name, label: `${x.title} (${x.name})` }))}
          onChange={(connection) => set({ connection: connection || undefined })} />
      </Field>
      {conn && (
        <div className="muted" style={{ fontSize: 12, marginTop: -8, marginBottom: 8 }}>
          فراخوانی فقط زیر <span className="ltr">{conn.baseUrl}</span> (نشانی کامل یا مسیر نسبی).
          {conn.values.length > 0 && <> مقدارهای محرمانه: {conn.values.map((v) => <code key={v} className="ltr" style={{ marginInlineStart: 4 }}>{`{{secret.${v}}}`}</code>)}</>}
        </div>
      )}
      {c.connection && !conn && <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={`اتصال «${c.connection}» نیست یا استفاده از آن به شما سپرده نشده است.`} />}
      {typed.length > 0 && (
        <Alert type="error" showIcon style={{ marginBottom: 8 }} title="اعتبارنامه در مدل نوشته شده است"
          description={`${typed.join("، ")}: مدل ذخیره نمی‌شود. اعتبارنامه را در یک «اتصال» بگذارید و از احراز هویت و سرآیندهای آن یا {{secret.نام}} استفاده کنید.`} />
      )}
      {secrets.length > 0 && !c.connection && <Alert type="warning" showIcon style={{ marginBottom: 8 }} title="مقدارهای {{secret.…}} فقط از اتصال خوانده می‌شوند؛ اتصال را انتخاب کنید." />}
      {missing.length > 0 && <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={`اتصال این مقدارهای محرمانه را ندارد: ${missing.join("، ")}`} />}
    </>
  );
}

/** Service task connectors. Templates use {{expression}} over the process variables. */
export function ConnectorEditor({ value, onChange, decisions, connections = [] }: {
  value?: Record<string, any> | null;
  onChange: (v: Record<string, any> | undefined) => void;
  decisions: { key: string; name: string }[];
  connections?: ConnectionRef[];
}) {
  const c = value ?? {};
  const set = (patch: Record<string, any>) => onChange({ ...c, ...patch });
  const type = c.type as string | undefined;
  const conn = connections.find((x) => x.name === c.connection);
  const urlHelp = conn ? `زیر ${conn.baseUrl}؛ مثل customers/{{nationalCode}}` : "مثل https://esb.bank/api/customers/{{nationalCode}}";
  const retries = (
    <Row gutter={8}>
      <Col span={12}><Field label="مهلت پاسخ (ثانیه)"><InputNumber min={1} max={600} value={c.timeoutSeconds} onChange={(timeoutSeconds) => set({ timeoutSeconds })} style={{ width: "100%" }} /></Field></Col>
      <Col span={12}><Field label="تعداد تلاش"><InputNumber min={1} max={20} value={c.retries} onChange={(retries) => set({ retries })} style={{ width: "100%" }} /></Field></Col>
    </Row>
  );
  return (
    <div>
      <Field label="نوع اتصال">
        <Select value={type} options={CONNECTORS} placeholder="انتخاب کنید" onChange={(t) => onChange({ type: t })} />
      </Field>
      {type === "http" && (
        <>
          <ConnectionPicker c={c} set={set} connections={connections} />
          <Row gutter={8}>
            <Col flex="110px"><Field label="روش"><Select value={c.method ?? "GET"} onChange={(method) => set({ method })} options={["GET", "POST", "PUT", "PATCH", "DELETE"].map((m) => ({ value: m, label: m }))} /></Field></Col>
            <Col flex={1}><Field label="نشانی" help={urlHelp}><LazyInput ltr value={c.url} onCommit={(url) => set({ url })} /></Field></Col>
          </Row>
          <Field label="سرآیندها">
            <ListEditor value={Object.entries(c.headers ?? {}).map(([k, v]) => ({ k, v }))} empty={{ k: "", v: "" }}
              onChange={(rows) => set({ headers: Object.fromEntries(rows.filter((r) => r.k).map((r) => [r.k, r.v])) })}
              columns={[{ key: "k", placeholder: "نام", ltr: true }, { key: "v", placeholder: "مقدار", ltr: true }]} />
          </Field>
          <Field label="بدنهٔ JSON" help="مقادیر {{…}} به صورت JSON درج می‌شوند"><LazyInput textarea ltr rows={4} value={c.body} onCommit={(body) => set({ body })} /></Field>
          <Field label="ذخیرهٔ کل پاسخ در متغیر"><LazyInput ltr value={c.resultVariable} onCommit={(resultVariable) => set({ resultVariable })} /></Field>
          <Field label="نگاشت پاسخ" help="عبارت روی response (status، headers، body)">
            <ListEditor value={c.mappings} empty={{ target: "", expression: "" }} onChange={(mappings) => set({ mappings })}
              columns={[{ key: "target", placeholder: "متغیر", ltr: true, width: 120 }, { key: "expression", placeholder: "response.body.name", ltr: true }]} />
          </Field>
          <Field label="خطاهای کسب‌وکار" help="وقتی شرط برقرار است خطای BPMN با این کد رخ می‌دهد">
            <ListEditor value={c.errorMapping} empty={{ when: "", errorCode: "" }} onChange={(errorMapping) => set({ errorMapping })}
              columns={[{ key: "when", placeholder: "response.status == 404", ltr: true }, { key: "errorCode", placeholder: "NOT_FOUND", ltr: true, width: 120 }]} />
          </Field>
          {retries}
        </>
      )}
      {type === "soap" && (
        <>
          <ConnectionPicker c={c} set={set} connections={connections} />
          <Field label="نشانی سرویس" help={conn ? `زیر ${conn.baseUrl}` : undefined}><LazyInput ltr value={c.url} onCommit={(url) => set({ url })} /></Field>
          <Row gutter={8}>
            <Col flex={1}><Field label="SOAPAction"><LazyInput ltr value={c.soapAction} onCommit={(soapAction) => set({ soapAction })} /></Field></Col>
            <Col flex="100px"><Field label="نسخه"><Select value={c.soapVersion ?? "1.1"} onChange={(soapVersion) => set({ soapVersion })} options={[{ value: "1.1", label: "1.1" }, { value: "1.2", label: "1.2" }]} /></Field></Col>
          </Row>
          <Field label="پاکت (Envelope)" help="مقادیر {{…}} با escape درج می‌شوند"><LazyInput textarea ltr rows={6} value={c.envelope} onCommit={(envelope) => set({ envelope })} /></Field>
          <Field label="فضاهای نام">
            <ListEditor value={Object.entries(c.namespaces ?? {}).map(([k, v]) => ({ k, v }))} empty={{ k: "", v: "" }}
              onChange={(rows) => set({ namespaces: Object.fromEntries(rows.filter((r) => r.k).map((r) => [r.k, r.v])) })}
              columns={[{ key: "k", placeholder: "پیشوند", ltr: true, width: 80 }, { key: "v", placeholder: "http://…", ltr: true }]} />
          </Field>
          <Field label="نگاشت XPath">
            <ListEditor value={c.mappings} empty={{ target: "", xpath: "" }} onChange={(mappings) => set({ mappings })}
              columns={[{ key: "target", placeholder: "متغیر", ltr: true, width: 120 }, { key: "xpath", placeholder: "string(//ns:Name)", ltr: true }]} />
          </Field>
          {retries}
        </>
      )}
      {type === "email" && (
        <>
          <Field label="گیرندگان" help="نشانی‌ها با ، جدا شوند؛ {{email}} مجاز است"><LazyInput ltr value={typeof c.to === "string" ? c.to : ""} onCommit={(to) => set({ to })} /></Field>
          <Field label="رونوشت"><LazyInput ltr value={c.cc} onCommit={(cc) => set({ cc })} /></Field>
          <Field label="موضوع"><LazyInput value={c.subject} onCommit={(subject) => set({ subject })} /></Field>
          <Field label="متن"><LazyInput textarea rows={4} value={c.body} onCommit={(body) => set({ body })} /></Field>
          <Checkbox checked={!!c.html} onChange={(e) => set({ html: e.target.checked })}>HTML</Checkbox>
          {retries}
        </>
      )}
      {type === "notification" && (
        <>
          <Field label="گیرندگان">
            <Checkbox.Group style={{ marginBottom: 6 }}
              value={(c.to ?? []).filter((x: any) => typeof x === "string")}
              onChange={(special) => set({ to: [...special, ...(c.to ?? []).filter((x: any) => typeof x !== "string")] })}
              options={[{ value: "initiator", label: "آغازگر" }, { value: "participants", label: "همهٔ شرکت‌کنندگان" }, { value: "assignees", label: "انجام‌دهندگان جاری" }]} />
            <PrincipalPicker multiple style={{ width: "100%" }}
              value={(c.to ?? []).filter((x: any) => typeof x !== "string")}
              onChange={(ps: Principal[]) => set({ to: [...(c.to ?? []).filter((x: any) => typeof x === "string"), ...ps.map((p) => ({ type: p.type, id: p.id, name: p.name }))] })} />
          </Field>
          <Field label="عنوان"><LazyInput value={c.title} onCommit={(title) => set({ title })} /></Field>
          <Field label="متن"><LazyInput textarea value={c.body} onCommit={(body) => set({ body })} /></Field>
        </>
      )}
      {type === "formRecord" && (
        <>
          <Field label="کلید فرم"><LazyInput ltr value={c.formKey} onCommit={(formKey) => set({ formKey })} /></Field>
          <Field label="کار">
            <Select value={c.mode ?? "create"} onChange={(mode) => set({ mode })} options={[{ value: "create", label: "ثبت رکورد تازه" }, { value: "update", label: "به‌روزرسانی رکورد" }]} />
          </Field>
          {c.mode === "update" && <Field label="متغیر شناسهٔ رکورد"><LazyInput ltr value={c.recordIdVariable} placeholder="recordId" onCommit={(recordIdVariable) => set({ recordIdVariable })} /></Field>}
          <Field label="نگاشت فیلدها" help="خالی = فیلدهای هم‌نام از متغیرها">
            <ListEditor value={Array.isArray(c.mapping) ? c.mapping : []} empty={{ field: "", expression: "" }} onChange={(mapping) => set({ mapping })}
              columns={[{ key: "field", placeholder: "فیلد", ltr: true, width: 120 }, { key: "expression", placeholder: "عبارت", ltr: true }]} />
          </Field>
          <Field label="متغیر نتیجه"><LazyInput ltr value={c.resultVariable} placeholder="recordId" onCommit={(resultVariable) => set({ resultVariable })} /></Field>
        </>
      )}
      {type === "ai" && (
        <>
          <Field label="درخواست از مدل" help="{{…}} از متغیرها؛ فیلدهای حساس هرگز به مدل نمی‌رسند"><LazyInput textarea rows={5} value={c.prompt} onCommit={(prompt) => set({ prompt })} /></Field>
          <Field label="دستور سامانه (اختیاری)"><LazyInput textarea rows={2} value={c.system} onCommit={(system) => set({ system })} /></Field>
          <Field label="ساختار JSON خروجی (اختیاری)">
            <LazyInput textarea ltr rows={4} value={c.schema ? JSON.stringify(c.schema, null, 1) : ""} onCommit={(x) => { try { set({ schema: x ? JSON.parse(x) : undefined }); } catch { /* invalid JSON is not saved */ } }} />
          </Field>
          <Row gutter={8}>
            <Col span={12}><Field label="متغیر نتیجه"><LazyInput ltr value={c.resultVariable} onCommit={(resultVariable) => set({ resultVariable })} /></Field></Col>
            <Col span={12}>
              <Field label="خودمختاری">
                <Select value={c.autonomy ?? "suggest"} onChange={(autonomy) => set({ autonomy })} options={[{ value: "suggest", label: "فقط پیشنهاد" }, { value: "act", label: "اعمال در متغیرها" }]} />
              </Field>
            </Col>
          </Row>
          {c.autonomy === "act" && (
            <Field label="نگاشت نتیجه">
              <ListEditor value={c.mappings} empty={{ target: "", expression: "" }} onChange={(mappings) => set({ mappings })}
                columns={[{ key: "target", placeholder: "متغیر", ltr: true, width: 120 }, { key: "expression", placeholder: "result.riskLevel", ltr: true }]} />
            </Field>
          )}
          <Field label="وقتی هوش مصنوعی در دسترس نیست">
            <Select value={c.onUnavailable ?? "skip"} onChange={(onUnavailable) => set({ onUnavailable })} options={[{ value: "skip", label: "بدون نتیجه ادامه بده" }, { value: "wait", label: "صبر کن و دوباره تلاش کن" }]} />
          </Field>
        </>
      )}
      {type === "setVariables" && (
        <Field label="مقداردهی‌ها">
          <ListEditor value={c.assignments} empty={{ target: "", expression: "" }} onChange={(assignments) => set({ assignments })}
            columns={[{ key: "target", placeholder: "متغیر", ltr: true, width: 120 }, { key: "expression", placeholder: "amount * 0.1", ltr: true }]} />
        </Field>
      )}
      {type === "dmn" && (
        <>
          <Field label="جدول تصمیم">
            <Select showSearch optionFilterProp="label" value={c.decisionKey} onChange={(decisionKey) => set({ decisionKey })} options={decisions.map((d) => ({ value: d.key, label: d.name }))} />
          </Field>
          <Field label="متغیر نتیجه"><LazyInput ltr value={c.resultVariable} placeholder="decision" onCommit={(resultVariable) => set({ resultVariable })} /></Field>
          <Checkbox checked={!!c.spreadOutputs} onChange={(e) => set({ spreadOutputs: e.target.checked })}>خروجی‌ها جداگانه در متغیرها</Checkbox>
        </>
      )}
      {type && ["http", "soap", "email", "ai"].includes(type) && (
        <div className="muted" style={{ fontSize: 12, marginTop: 6 }}>این اتصال در پس‌زمینه اجرا می‌شود؛ خطای فنی پس از تلاش‌های دوباره به «رخداد» تبدیل می‌شود.</div>
      )}
      {type && !["http", "soap", "email", "ai"].includes(type) && (
        <Field label="اجرای ناهمگام"><Switch checked={!!c.async} onChange={(async) => set({ async })} /></Field>
      )}
    </div>
  );
}
