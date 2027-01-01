import { Table, Tag } from "antd";
import { CAPABILITY_LABELS, msText } from "../labels";
import type { ProviderTestResult } from "../types";

/** What a connection's test found, one row per question asked of the service. */
export function TestChecks({ checks }: { checks: ProviderTestResult["checks"] }) {
  return (
    <Table
      size="small"
      rowKey={(c) => `${c.name}:${c.model ?? ""}`}
      pagination={false}
      scroll={{ x: true }}
      dataSource={checks}
      columns={[
        {
          title: "بررسی",
          render: (_, c) => (
            <>
              {c.name === "models" ? "کلید و فهرست مدل‌ها" : CAPABILITY_LABELS[c.name as keyof typeof CAPABILITY_LABELS] ?? c.name}
              {c.model && <div style={{ fontSize: 12, whiteSpace: "nowrap" }}><span className="ltr muted">{c.model}</span></div>}
            </>
          ),
        },
        { title: "نتیجه", dataIndex: "ok", render: (v) => (v ? <Tag color="green">موفق</Tag> : <Tag color="red">ناموفق</Tag>) },
        { title: "زمان", dataIndex: "ms", render: (v) => <span style={{ whiteSpace: "nowrap" }}>{msText(v)}</span> },
        { title: "جزئیات", dataIndex: "detail", render: (v) => v && <div dir="auto" style={{ fontSize: 12, minWidth: 200 }}>{v}</div> },
      ]}
    />
  );
}
