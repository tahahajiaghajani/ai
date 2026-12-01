import { Button, Card, Input, InputNumber, Select, Space } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { OPERATORS, type Condition } from "@/lib/conditions";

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

function LeafRow({ leaf, fields, allowUserRefs, onChange, onRemove }: {
  leaf: Leaf; fields: FieldDef[]; allowUserRefs?: boolean; onChange: (l: Leaf) => void; onRemove: () => void;
}) {
  const f = fields.find((x) => x.key === leaf.field);
  const op = OPERATORS.find((o) => o.op === leaf.op);
  const useRef = !!leaf.ref;
  return (
    <Space wrap style={{ marginBottom: 6 }}>
      <Select size="small" style={{ minWidth: 150 }} value={leaf.field} showSearch optionFilterProp="label"
        options={fields.map((x) => ({ value: x.key, label: x.label }))} onChange={(field) => onChange({ ...leaf, field })} />
      <Select size="small" style={{ minWidth: 130 }} value={leaf.op} options={OPERATORS.map((o) => ({ value: o.op, label: o.label }))}
        onChange={(o) => onChange({ field: leaf.field, op: o, value: OPERATORS.find((x) => x.op === o)?.needsValue ? leaf.value : undefined })} />
      {op?.needsValue && (
        <>
          {allowUserRefs && (
            <Select size="small" value={useRef ? "ref" : "value"} onChange={(m) => onChange(m === "ref" ? { field: leaf.field, op: leaf.op, ref: "user.orgUnitId" } : { field: leaf.field, op: leaf.op, value: "" })}
              options={[{ value: "value", label: "مقدار" }, { value: "ref", label: "ویژگی کاربر" }]} />
          )}
          {useRef ? (
            <Select size="small" style={{ minWidth: 150 }} value={leaf.ref} onChange={(ref) => onChange({ ...leaf, ref })}
              options={USER_REFS} showSearch
              dropdownRender={(menu) => <>{menu}<div style={{ padding: 6 }}><Input size="small" placeholder="user.attributes.branch" onPressEnter={(e) => onChange({ ...leaf, ref: (e.target as HTMLInputElement).value })} /></div></>} />
          ) : f?.options ? (
            <Select size="small" style={{ minWidth: 150 }} mode={leaf.op === "in" || leaf.op === "nin" ? "multiple" : undefined} value={leaf.value} options={f.options} onChange={(value) => onChange({ ...leaf, value })} />
          ) : f?.type === "number" || leaf.op === "withinLastDays" || leaf.op === "olderThanDays" ? (
            <InputNumber size="small" value={leaf.value} onChange={(value) => onChange({ ...leaf, value })} />
          ) : (
            <Input size="small" style={{ width: 180 }} value={Array.isArray(leaf.value) ? leaf.value.join("،") : leaf.value}
              placeholder={leaf.op === "in" || leaf.op === "nin" || leaf.op === "between" ? "مقادیر با ، جدا شوند" : undefined}
              onChange={(e) => {
                const raw = e.target.value;
                const multi = leaf.op === "in" || leaf.op === "nin" || leaf.op === "between";
                onChange({ ...leaf, value: multi ? raw.split(/[،,]/).map((s) => s.trim()).filter(Boolean) : raw });
              }} />
          )}
        </>
      )}
      <Button size="small" type="text" danger icon={<DeleteOutlined />} onClick={onRemove} />
    </Space>
  );
}
