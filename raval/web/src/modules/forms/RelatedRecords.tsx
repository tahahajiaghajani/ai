// The records that point to a record through a lookup (GET /forms/{id}/records/{rid}/related, server
// Modules/Forms/Services/RelatedRecords.cs): one card per form and lookup field, listed by the server through the records
// list's own trimming (permissions, row filters, hidden and sensitive fields), each card with its own pages.
import { useState } from "react";
import { Link } from "react-router";
import { Alert, Card, Empty, Space, Spin, Table, Tag } from "antd";
import { useQuery } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { STATUS_LABELS } from "@/components/forms/schema";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";

export interface RelatedItem { id: string; number?: string | null; title?: string | null; status: string; createdAt: string; updatedAt: string }
export interface RelatedGroup {
  formId: string;
  formKey: string;
  formTitle: string;
  field: string;
  fieldLabel: string;
  multiple: boolean;
  total: number;
  page: number;
  pageSize: number;
  items: RelatedItem[];
}

export const relatedKey = (recordId: string) => ["record-related", recordId];

export function RelatedRecords({ formId, recordId, active }: { formId: string; recordId: string; active: boolean }) {
  const all = useQuery({
    queryKey: relatedKey(recordId),
    queryFn: () => api.get<{ groups: RelatedGroup[] }>(`/forms/${formId}/records/${recordId}/related`),
    enabled: active,
  });
  if (all.isLoading) return <Spin />;
  if (all.error) return <Alert type="error" showIcon title={errorMessage(all.error)} />;
  const groups = all.data?.groups ?? [];
  if (groups.length === 0) return <Card><Empty description="رکوردی به این رکورد ارجاع نداده است." /></Card>;
  return (
    <Space orientation="vertical" style={{ width: "100%" }}>
      {groups.map((g) => <Group key={`${g.formId}:${g.field}`} formId={formId} recordId={recordId} first={g} />)}
    </Space>
  );
}

/** One form's records through one lookup field; later pages ask for that group alone. */
function Group({ formId, recordId, first }: { formId: string; recordId: string; first: RelatedGroup }) {
  const [page, setPage] = useState(1);
  const later = useQuery({
    queryKey: [...relatedKey(recordId), first.formId, first.field, page],
    queryFn: () => api.get<{ groups: RelatedGroup[] }>(`/forms/${formId}/records/${recordId}/related`,
      { form: first.formId, field: first.field, page, pageSize: first.pageSize }),
    enabled: page > 1,
    placeholderData: (prev) => prev,
  });
  const g = page === 1 ? first : later.data?.groups[0] ?? first;
  return (
    <Card size="small"
      title={<Space wrap><Link to={`/forms/${g.formId}/records`}>{g.formTitle}</Link><span className="muted">با «{g.fieldLabel}»</span></Space>}
      extra={<Tag>{faNum(g.total)}</Tag>}>
      <Table<RelatedItem> size="small" rowKey="id" dataSource={g.items} loading={later.isFetching}
        pagination={{ current: page, pageSize: g.pageSize, total: g.total, onChange: setPage, hideOnSinglePage: true, showSizeChanger: false }}
        columns={[
          { title: "رکورد", key: "title", render: (_, it) => <Link to={`/forms/${g.formId}/records/${it.id}`}>{it.title || it.number || "رکورد"}</Link> },
          { title: "شماره", dataIndex: "number", width: 150, render: (n?: string | null) => (n ? <bdi dir="ltr">{n}</bdi> : "—") },
          { title: "وضعیت", dataIndex: "status", width: 110, render: (s: string) => <Tag>{STATUS_LABELS[s] ?? s}</Tag> },
          { title: "آخرین تغییر", dataIndex: "updatedAt", width: 160, render: (d: string) => formatJalali(d, true) },
        ]} />
    </Card>
  );
}
