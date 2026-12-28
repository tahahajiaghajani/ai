import { useState, type ReactNode } from "react";
import { Button, Card, Input, InputNumber, Select, Space, theme } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { OPERATORS, network, type Condition } from "@/lib/conditions";
import { enDigits } from "@/lib/persian";

export interface FieldDef {
  key: string;
  label: string;
  /** text | number | date | bool | user | unit | select */
  type?: string;
  options?: { value: string; label: string }[];
}

const USER_REFS = [
  { value: "user.id", label: "شناسهٔ من" },
  { value: "user.orgUnitId", label: "واحد من" },
  { value: "user.username", label: "نام کاربری من" },
];

type Leaf = { field: string; op: string; value?: any; ref?: string };

const isList = (op: string) => op === "in" || op === "nin" || op === "inCidr";
const filled = (x: unknown) => x !== undefined && x !== null && x !== "";

/**
 * The value an operator takes, kept from the one it had where it fits: a [from, to] pair for «بین», a list for «یکی از»,
 * «هیچ‌کدام از» and «در شبکهٔ» (its networks), one value otherwise — the shapes the evaluators (lib/conditions.ts, the server's Condition.cs) read: a
 * single number under «بین» or «یکی از» never matches, and under «هیچ‌کدام از» always does.
 */
export function valueFor(op: string, value: unknown): unknown {
  if (!OPERATORS.find((o) => o.op === op)?.needsValue) return undefined;
  const items = (Array.isArray(value) ? value : [value]).filter(filled);
  if (op === "between") return Array.isArray(value) && value.length === 2 ? value : [items[0] ?? null, null];
  if (isList(op)) return items;
  return Array.isArray(value) ? (items[0] ?? "") : value;
}

/**
 * A number as people type it, as the server reads text of one (ConditionEvaluator.Number): Persian or Arabic digits, «٬»
 * or "," between thousands, «٫» or "." before decimals, one sign; null if it is none ("1e3", "0x10" are not).
 */
export function typedNumber(text: string): number | null {
  const t = enDigits(text).replace(/[٬,]/g, "").replace(/٫/g, ".").trim();
  return /^[-+]?(?:\d+\.?\d*|\.\d+)$/.test(t) ? Number(t) : null;
}

/**
 * The number a number box's text holds, as its parser — AntD's own drops Persian and Arabic digits, so «۵۰۰» typed there
 * was no number at all: NaN while it is no number yet (the value it had stays); blank text is no value, which the box
 * reads from an empty answer.
 */
const numberBoxValue = (text?: string): number => (text?.trim() ? (typedNumber(text) ?? NaN) : ("" as unknown as number));

/**
 * The values of a list typed as text, separated by «،» or "," (numbers for a number field: there a "," between a digit and
 * three more is a thousands separator, as in 1,500 — «1,500، 2,000» is two amounts).
 */
export function typedList(text: string, numeric?: boolean): unknown[] {
  if (!numeric) return text.split(/[،,]/).map((s) => s.trim()).filter(Boolean);
  const grouped = /([0-9]),(?=[0-9]{3}(?![0-9]))/g; // the thousands separators, taken out before the list is split
  return enDigits(text).replace(grouped, "$1").split(/[،,]/).map(typedNumber).filter((n): n is number => n !== null);
}

/** A yes/no field (a checkbox, a switch) compares as its text, true or false (lib/conditions.ts, the server alike). */
const YES_NO = [{ value: "true", label: "بله" }, { value: "false", label: "خیر" }];

/**
 * Editor of the shared condition language (lib/conditions.ts ↔ server Condition.cs): one group (all/any) of
 * leaf rules, with nesting one level deep for (A and B) or C cases. Value: Condition | null.
 */
export function ConditionBuilder({ value, onChange, fields, allowUserRefs }: {
  value?: Condition | null;
  onChange?: (v: Condition | null) => void;
  fields: FieldDef[];
  allowUserRefs?: boolean;
}) {
  const { token } = theme.useToken();
  const mode: "all" | "any" = value && "any" in value ? "any" : "all";
  const rules: any[] = value ? ((value as any)[mode] ?? []) : [];
  const set = (m: "all" | "any", list: any[]) => onChange?.(list.length ? ({ [m]: list } as any) : null);

  return (
    <Card size="small">
      <Space style={{ marginBottom: 8 }}>
        <span>شرط‌ها</span>
        <Select size="small" value={mode} onChange={(m) => set(m, rules)} options={[{ value: "all", label: "همه برقرار باشند" }, { value: "any", label: "یکی کافی است" }]} />
      </Space>
      {rules.map((r, i) =>
        "all" in r || "any" in r ? (
          <div key={i} style={{ marginBottom: 6, paddingInlineStart: 12, borderInlineStart: `2px solid ${token.colorBorderSecondary}` }}>
            <ConditionBuilder value={r} fields={fields} allowUserRefs={allowUserRefs} onChange={(v) => set(mode, v ? rules.map((x, j) => (j === i ? v : x)) : rules.filter((_, j) => j !== i))} />
          </div>
        ) : (
          <LeafRow key={i} leaf={r} fields={fields} allowUserRefs={allowUserRefs}
            onChange={(v) => set(mode, rules.map((x, j) => (j === i ? v : x)))}
            onRemove={() => set(mode, rules.filter((_, j) => j !== i))} />
        ),
      )}
      <Space>
        <Button size="small" icon={<PlusOutlined />} onClick={() => set(mode, [...rules, { field: fields[0]?.key ?? "", op: "eq", value: "" }])}>شرط</Button>
        <Button size="small" onClick={() => set(mode, [...rules, { [mode === "all" ? "any" : "all"]: [{ field: fields[0]?.key ?? "", op: "eq", value: "" }] }])}>گروه</Button>
      </Space>
    </Card>
  );
}

/**
 * A list typed as text («۵۰۰، ۷۰۰»): the text stays as typed while it is edited — a separator just typed is not swallowed —
 * and the value is its list; a value changed from outside (another operator, a reset) is shown anew. Networks (for «در
 * شبکهٔ») are shown in red while one of them names no network, which would hold no address.
 */
function ListInput({ value, numeric, networks, onChange }: { value: unknown; numeric?: boolean; networks?: boolean; onChange: (v: unknown[]) => void }) {
  const list = Array.isArray(value) ? value : [];
  const key = JSON.stringify(list);
  const [text, setText] = useState(() => list.join("، "));
  const [shown, setShown] = useState(key);
  if (key !== shown) {
    setShown(key);
    if (JSON.stringify(typedList(text, numeric)) !== key) setText(list.join("، "));
  }
  const unreadable = networks ? list.filter((x) => network(x) === null) : [];
  return (
    <Input size="small" style={{ width: 200 }} value={text} className={networks ? "ltr" : undefined} status={unreadable.length ? "error" : undefined}
      title={unreadable.length ? `شبکهٔ نامعتبر: ${unreadable.join("، ")}` : undefined}
      placeholder={networks ? "10.20.0.0/16، 10.30.1.7" : numeric ? "اعداد با ، جدا شوند" : "مقادیر با ، جدا شوند"}
      onChange={(e) => { setText(e.target.value); onChange(typedList(e.target.value, numeric)); }} />
  );
}

function LeafRow({ leaf, fields, allowUserRefs, onChange, onRemove }: {
  leaf: Leaf; fields: FieldDef[]; allowUserRefs?: boolean; onChange: (l: Leaf) => void; onRemove: () => void;
}) {
  const f = fields.find((x) => x.key === leaf.field);
  const op = OPERATORS.find((o) => o.op === leaf.op);
  const useRef = !!leaf.ref;
  const numeric = f?.type === "number" || leaf.op === "withinLastDays" || leaf.op === "olderThanDays";
  // a yes/no field without options of its own offers yes and no («بله» typed as text would match nothing)
  const options = f?.options ?? (f?.type === "bool" ? YES_NO : undefined);
  const set = (value: unknown) => onChange({ ...leaf, value });
  // one value's box: an option, a number or text
  const box = (v: unknown, change: (x: unknown) => void, width = 180): ReactNode =>
    options ? (
      <Select size="small" style={{ minWidth: 150 }} value={filled(v) ? v : undefined} options={options} onChange={change} />
    ) : numeric ? (
      <InputNumber size="small" value={typeof v === "number" ? v : typeof v === "string" ? typedNumber(v) : null} parser={numberBoxValue}
        onChange={(x) => change(x ?? null)} />
    ) : (
      <Input size="small" style={{ width }} value={Array.isArray(v) ? v.join("، ") : ((v as string | null | undefined) ?? "")} onChange={(e) => change(e.target.value)} />
    );
  const pair: unknown[] = Array.isArray(leaf.value) ? leaf.value : [leaf.value ?? null, null];
  return (
    <Space wrap style={{ marginBottom: 6 }}>
      <Select size="small" style={{ minWidth: 150 }} value={leaf.field} showSearch optionFilterProp="label"
        options={fields.map((x) => ({ value: x.key, label: x.label }))} onChange={(field) => onChange({ ...leaf, field })} />
      <Select size="small" style={{ minWidth: 130 }} value={leaf.op} options={OPERATORS.map((o) => ({ value: o.op, label: o.label }))}
        onChange={(o) => onChange({ field: leaf.field, op: o, value: valueFor(o, leaf.value) })} />
      {op?.needsValue && (
        <>
          {allowUserRefs && (
            <Select size="small" value={useRef ? "ref" : "value"} onChange={(m) => onChange(m === "ref" ? { field: leaf.field, op: leaf.op, ref: "user.orgUnitId" } : { field: leaf.field, op: leaf.op, value: valueFor(leaf.op, undefined) })}
              options={[{ value: "value", label: "مقدار" }, { value: "ref", label: "ویژگی کاربر" }]} />
          )}
          {useRef ? (
            <Select size="small" style={{ minWidth: 150 }} value={leaf.ref} onChange={(ref) => onChange({ ...leaf, ref })}
              options={USER_REFS} showSearch
              dropdownRender={(menu) => <>{menu}<div style={{ padding: 6 }}><Input size="small" placeholder="user.attributes.branch" onPressEnter={(e) => onChange({ ...leaf, ref: (e.target as HTMLInputElement).value })} /></div></>} />
          ) : leaf.op === "inCidr" ? (
            <ListInput value={leaf.value} networks onChange={set} />
          ) : isList(leaf.op) && options ? (
            <Select size="small" style={{ minWidth: 150 }} mode="multiple" value={Array.isArray(leaf.value) ? leaf.value : []} options={options} onChange={set} />
          ) : isList(leaf.op) ? (
            <ListInput value={leaf.value} numeric={numeric} onChange={set} />
          ) : leaf.op === "between" ? (
            <Space size={4}>
              {box(pair[0], (x) => set([x, pair[1] ?? null]), 120)}
              <span>تا</span>
              {box(pair[1], (x) => set([pair[0] ?? null, x]), 120)}
            </Space>
          ) : (
            box(leaf.value, set)
          )}
        </>
      )}
      <Button size="small" type="text" danger icon={<DeleteOutlined />} onClick={onRemove} />
    </Space>
  );
}
