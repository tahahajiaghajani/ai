import { useState } from "react";
import { Select } from "antd";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { SECURABLE_TYPES } from "../shared";

/**
 * Finds a securable by its title or its workspace's name (GET /admin/access/securables, for those who manage or audit
 * access). `label` names the current value while the search has not brought it (a saved rule opened for editing).
 */
export function SecurablePicker({ value, onChange, label }: { value?: string; onChange?: (v: string) => void; label?: string }) {
  const [q, setQ] = useState("");
  const list = useQuery({ queryKey: ["admin-securables", q], queryFn: () => api.get<any[]>("/admin/access/securables", { q }) });
  const options = (list.data ?? []).map((s) => ({
    value: s.id as string,
    label: `${SECURABLE_TYPES[s.type] ?? s.type}: ${s.title ?? "—"}${s.workspaceName && s.type !== "workspace" ? ` (${s.workspaceName})` : ""}${s.inherits ? " — ارث‌بر" : ""}`,
  }));
  if (value && label && !options.some((o) => o.value === value)) options.unshift({ value, label });
  return (
    <Select showSearch filterOption={false} onSearch={setQ} value={value} onChange={onChange} placeholder="جستجوی فضای کاری، فرم، فرایند…" style={{ minWidth: 320 }}
      loading={list.isFetching} options={options} />
  );
}
