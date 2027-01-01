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
              {c.model && <div className="ltr muted" style={{ fontSize: 12, textAlign: "start" }}>{c.model}</div>}
            </>
          ),
        },
        { title: "نتیجه", dataIndex: "ok", render: (v) => (v ? <Tag color="green">موفق</Tag> : <Tag color="red">ناموفق</Tag>) },
        { title: "زمان", dataIndex: "ms", render: (v) => msText(v) },
        { title: "جزئیات", dataIndex: "detail", render: (v) => <span dir="auto" style={{ fontSize: 12 }}>{v}</span> },
      ]}
    />
  );
}
