import { useState } from "react";
import { Select, Tag } from "antd";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { PersonAvatar } from "@/components/PersonAvatar";

export interface Principal {
  type: "user" | "group" | "org_unit" | "role" | "everyone";
  id: string | null;
  name: string;
  detail?: string;
}

export const PRINCIPAL_LABEL: Record<string, string> = { user: "کاربر", group: "گروه", org_unit: "واحد", role: "سمت", everyone: "همه" };
const COLORS: Record<string, string> = { user: "blue", group: "purple", org_unit: "green", role: "orange", everyone: "default" };

/** A principal as the picker shows it: its kind, (in the list, a person's avatar), its name and what tells it apart. */
function optionLabel(o: Principal, avatar = false) {
  return (
    <span style={avatar ? { display: "inline-flex", alignItems: "center" } : undefined}>
      <Tag color={COLORS[o.type]} style={{ marginInlineEnd: 6 }}>{PRINCIPAL_LABEL[o.type]}</Tag>
      {avatar && o.type === "user" && <PersonAvatar name={o.name} size={20} style={{ marginInlineEnd: 6, fontSize: 10 }} />}
      {o.name}
      {o.detail && <span className="muted" style={{ marginInlineStart: 6, fontSize: 12 }}>{o.detail}</span>}
    </span>
  );
}

const key = (p: Principal) => `${p.type}:${p.id ?? ""}`;

/** Search users, groups, units and roles (directory pickers). Value: Principal (single) or Principal[] (multiple). */
export function PrincipalPicker({ value, onChange, types = ["user", "group", "org_unit", "role"], multiple, placeholder, style }: {
  value?: Principal | Principal[] | null;
  onChange?: (v: any) => void;
  types?: Principal["type"][];
  multiple?: boolean;
  placeholder?: string;
  style?: React.CSSProperties;
}) {
  const [q, setQ] = useState("");
  const { data, isFetching } = useQuery({
    queryKey: ["directory", q, types.join(",")],
    queryFn: () => api.get<Principal[]>("/directory/search", { q, types: types.join(","), limit: 20 }),
  });
  const selected: Principal[] = Array.isArray(value) ? value : value ? [value] : [];
  const options = [...selected, ...(data ?? []).filter((d) => !selected.some((s) => key(s) === key(d)))];
  return (
    <Select
      showSearch
      mode={multiple ? "multiple" : undefined}
      filterOption={false}
      onSearch={setQ}
      loading={isFetching}
      placeholder={placeholder ?? "جستجوی کاربر، گروه، واحد یا سمت"}
      style={{ minWidth: 260, ...style }}
      value={multiple ? selected.map(key) : selected[0] ? key(selected[0]) : undefined}
      onChange={(v: any) => {
        const pick = (k: string) => options.find((o) => key(o) === k)!;
        onChange?.(multiple ? (v as string[]).map(pick) : v ? pick(v) : null);
      }}
      allowClear
      options={options.map((o) => ({ value: key(o), label: optionLabel(o) }))}
      // in the list a person has their avatar beside the name, as everywhere else; a chosen one stays a tag and a name
      optionRender={(option) => {
        const o = options.find((p) => key(p) === option.value);
        return o ? optionLabel(o, true) : option.label;
      }}
    />
  );
}
