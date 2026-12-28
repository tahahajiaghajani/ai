import { useEffect, useState } from "react";
import { Select, Space, Tag } from "antd";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { WithCode } from "@/components/forms/Bidi";
import { STATUS_LABELS } from "@/components/forms/schema";
import type { FormSummary, RecordList } from "../api";

/**
 * A record of any form: the form first (forms the person may browse), then a search by number or title among its records
 * — the records list of that form, so only records the person can read are offered.
 */
export function RecordPicker({ value, onChange, exclude }: { value?: string; onChange: (recordId?: string) => void; exclude?: string }) {
  const [formId, setFormId] = useState<string>();
  const [typed, setTyped] = useState("");
  const [q, setQ] = useState("");
  useEffect(() => {
    const t = setTimeout(() => setQ(typed.trim()), 250);
    return () => clearTimeout(t);
  }, [typed]);
  const forms = useQuery({ queryKey: ["forms-published"], queryFn: () => api.get<FormSummary[]>("/forms", { published: true }) });
  const records = useQuery({
    queryKey: ["record-picker", formId, q],
    queryFn: () => api.post<RecordList>(`/forms/${formId}/records/query`, { q: q || undefined, page: 1, pageSize: 20 }),
    enabled: !!formId,
  });
  const items = (records.data?.items ?? []).filter((r) => r.id !== exclude);
  return (
    <Space orientation="vertical" style={{ width: "100%" }}>
      <Select
        showSearch
        optionFilterProp="label"
        placeholder="فرم یا فهرست"
        style={{ width: "100%" }}
        loading={forms.isLoading}
        value={formId}
        onChange={(f) => { setFormId(f); setTyped(""); setQ(""); onChange(undefined); }}
        options={(forms.data ?? []).map((f) => ({ value: f.id, label: f.workspaceName ? `${f.title} — ${f.workspaceName}` : f.title }))}
      />
      <Select
        showSearch
        filterOption={false}
        disabled={!formId}
        placeholder={formId ? "شماره یا عنوان رکورد را جستجو کنید" : "نخست فرم را انتخاب کنید"}
        style={{ width: "100%" }}
        value={value}
        searchValue={typed}
        onSearch={setTyped}
        onChange={(id) => onChange(id)}
        loading={records.isFetching}
        notFoundContent={records.isFetching ? "در حال جستجو…" : "رکوردی پیدا نشد"}
        options={items.map((r) => {
          const text = r.title || r.number || "رکورد بی‌عنوان";
          return {
            value: r.id,
            label: (
              <Space size={6}>
                <WithCode text={text} code={r.number} />
                {r.number && r.title && <span className="ltr muted" style={{ fontSize: 12 }}>{r.number}</span>}
                <Tag style={{ marginInlineEnd: 0 }}>{STATUS_LABELS[r.status] ?? r.status}</Tag>
              </Space>
            ),
          };
        })}
      />
    </Space>
  );
}
