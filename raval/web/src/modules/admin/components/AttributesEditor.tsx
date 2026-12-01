import { useEffect, useState } from "react";
import { Button, Input, Select, Space, Table, Tag } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";

type Kind = "text" | "number" | "bool" | "list";
interface Row { key: string; kind: Kind; value: string; locked: boolean }

const KEY = /^[A-Za-z_][A-Za-z0-9_]{0,40}$/;

function kindOf(v: unknown): Kind {
  if (Array.isArray(v)) return "list";
  if (typeof v === "number") return "number";
  if (typeof v === "boolean") return "bool";
  return "text";
}

function text(v: unknown): string {
  if (Array.isArray(v)) return v.join("، ");
  if (v === null || v === undefined) return "";
  return String(v);
}

function parse(r: Row): unknown {
  switch (r.kind) {
    case "number": {
      const n = Number(r.value.replace(/[۰-۹]/g, (d) => String("۰۱۲۳۴۵۶۷۸۹".indexOf(d))));
      return isFinite(n) ? n : r.value;
    }
    case "bool": return r.value === "true";
    case "list": return r.value.split(/[،,]/).map((s) => s.trim()).filter(Boolean);
    default: return r.value;
  }
}

/** Key/value editor of ABAC attributes (text, number, yes/no, list). Locked keys are shown read-only. */
export function AttributesEditor({ value, onChange, readOnlyKeys = [] }: {
  value: Record<string, unknown>;
  onChange: (v: Record<string, unknown>) => void;
  readOnlyKeys?: string[];
}) {
  const [rows, setRows] = useState<Row[]>([]);
  useEffect(() => {
    setRows(Object.entries(value ?? {}).map(([key, v]) => ({ key, kind: kindOf(v), value: text(v), locked: readOnlyKeys.includes(key) })));
  }, []);
  const emit = (next: Row[]) => {
    setRows(next);
    const out: Record<string, unknown> = {};
    for (const r of next) if (r.key && KEY.test(r.key)) out[r.key] = parse(r);
    onChange(out);
  };
  const set = (i: number, patch: Partial<Row>) => emit(rows.map((r, j) => (j === i ? { ...r, ...patch } : r)));
  return (
    <>
      <Table
        size="small"
        rowKey={(_, i) => String(i)}
        pagination={false}
        dataSource={rows}
        locale={{ emptyText: "ویژگی‌ای ثبت نشده است" }}
        columns={[
          {
            title: "نام (لاتین)",
            width: 200,
            render: (_, r: Row, i) =>
              r.locked ? <Tag>{r.key}</Tag> : (
                <Input className="ltr" value={r.key} status={r.key && !KEY.test(r.key) ? "error" : undefined} placeholder="branch_code" onChange={(e) => set(i, { key: e.target.value })} />
              ),
          },
          {
            title: "نوع",
            width: 120,
            render: (_, r: Row, i) => (
              <Select disabled={r.locked} value={r.kind} style={{ width: 110 }} onChange={(kind) => set(i, { kind, value: kind === "bool" ? "true" : r.value })}
                options={[{ value: "text", label: "متن" }, { value: "number", label: "عدد" }, { value: "bool", label: "بله/خیر" }, { value: "list", label: "فهرست" }]} />
            ),
          },
          {
            title: "مقدار",
            render: (_, r: Row, i) =>
              r.kind === "bool" ? (
                <Select disabled={r.locked} value={r.value} style={{ width: 110 }} onChange={(value) => set(i, { value })} options={[{ value: "true", label: "بله" }, { value: "false", label: "خیر" }]} />
              ) : (
                <Input disabled={r.locked} value={r.value} placeholder={r.kind === "list" ? "مقادیر با ، جدا شوند" : undefined} onChange={(e) => set(i, { value: e.target.value })} />
              ),
          },
          {
            title: "",
            width: 50,
            render: (_, r: Row, i) => !r.locked && <Button type="text" danger icon={<DeleteOutlined />} onClick={() => emit(rows.filter((_, j) => j !== i))} />,
          },
        ]}
      />
      <Space style={{ marginTop: 8 }}>
        <Button size="small" icon={<PlusOutlined />} onClick={() => setRows([...rows, { key: "", kind: "text", value: "", locked: false }])}>ویژگی</Button>
      </Space>
    </>
  );
}
