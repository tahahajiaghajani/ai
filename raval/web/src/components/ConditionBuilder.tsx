import { useState, type ReactNode } from "react";
import { Button, Card, Input, InputNumber, Select, Space } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { OPERATORS, type Condition } from "@/lib/conditions";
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

const isList = (op: string) => op === "in" || op === "nin";
const filled = (x: unknown) => x !== undefined && x !== null && x !== "";

/**
 * The value an operator takes, kept from the one it had where it fits: a [from, to] pair for «بین», a list for «یکی از»
 * and «هیچ‌کدام از», one value otherwise — the shapes the evaluators (lib/conditions.ts, the server's Condition.cs) read: a
 * single number under «بین» or «یکی از» never matches, and under «هیچ‌کدام از» always does.
 */
export function valueFor(op: string, value: unknown): unknown {
  if (!OPERATORS.find((o) => o.op === op)?.needsValue) return undefined;
  const items = (Array.isArray(value) ? value : [value]).filter(filled);
  if (op === "between") return Array.isArray(value) && value.length === 2 ? value : [items[0] ?? null, null];
  if (isList(op)) return items;
  return Array.isArray(value) ? (items[0] ?? "") : value;
}

/** A number as people type it: Persian or Arabic digits, «٬» between thousands, «٫» or «.» before decimals; null if none. */
export function typedNumber(text: string): number | null {
  const t = enDigits(text).replace(/٬/g, "").replace(/٫/g, ".").trim();
  if (t === "") return null;
  const n = Number(t);
  return isFinite(n) ? n : null;
}

/** The values of a list typed as text, separated by «،» or «,» (numbers for a number field). */
export function typedList(text: string, numeric?: boolean): unknown[] {
  const parts = text.split(/[،,]/).map((s) => s.trim()).filter(Boolean);
  return numeric ? parts.map(typedNumber).filter((n): n is number => n !== null) : parts;
}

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
          <div key={i} style={{ marginBottom: 6, paddingInlineStart: 12, borderInlineStart: "2px solid #e5e7eb" }}>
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
 * and the value is its list; a value changed from outside (another operator, a reset) is shown anew.
 */
function ListInput({ value, numeric, onChange }: { value: unknown; numeric?: boolean; onChange: (v: unknown[]) => void }) {
  const list = Array.isArray(value) ? value : [];
  const key = JSON.stringify(list);
  const [text, setText] = useState(() => list.join("، "));
  const [shown, setShown] = useState(key);
  if (key !== shown) {
    setShown(key);
    if (JSON.stringify(typedList(text, numeric)) !== key) setText(list.join("، "));
  }
  return (
    <Input size="small" style={{ width: 200 }} value={text} placeholder={numeric ? "اعداد با ، جدا شوند" : "مقادیر با ، جدا شوند"}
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
  const set = (value: unknown) => onChange({ ...leaf, value });
  // one value's box: an option, a number or text
  const box = (v: unknown, change: (x: unknown) => void, width = 180): ReactNode =>
    f?.options ? (
      <Select size="small" style={{ minWidth: 150 }} value={filled(v) ? v : undefined} options={f.options} onChange={change} />
    ) : numeric ? (
      <InputNumber size="small" value={typeof v === "number" ? v : typeof v === "string" ? typedNumber(v) : null} onChange={(x) => change(x ?? null)} />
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
          ) : isList(leaf.op) && f?.options ? (
            <Select size="small" style={{ minWidth: 150 }} mode="multiple" value={Array.isArray(leaf.value) ? leaf.value : []} options={f.options} onChange={set} />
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
