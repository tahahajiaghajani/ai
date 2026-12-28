import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Alert, Button, Card, Form, Input, Modal, Space, Spin, Tag, Tooltip, TreeSelect, Typography, message, theme, type FormInstance } from "antd";
import { CopyOutlined, DownloadOutlined, SaveOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import type { FieldDef } from "@/components/ConditionBuilder";
import { AccessDenied } from "@/components/AccessDenied";
import { SettingsHistoryButton, fieldLabels } from "@/components/SettingsHistory";

export const ROOT_SECURABLE = "00000000-0000-0000-0000-000000000001";

/** Global permission codes of every administration page (any of them shows the «مدیریت» home and help). */
export const ADMIN_CODES = [
  "manage_users", "manage_groups", "manage_org", "manage_security", "manage_system", "manage_queue", "audit_log", "backups",
  "integrations", "health", "retention", "reset_passwords", "manage_ai",
];

/** Shows the page only to people holding one of the global permission codes. */
export function Guard({ any, children }: { any: string[]; children: ReactNode }) {
  const { canAny } = useAuth();
  // administration rights are global: they are requested on the system root
  if (!canAny(any)) return <AccessDenied securableId={ROOT_SECURABLE} subTitle="این بخش به دسترسی مدیریتی دیگری نیاز دارد." />;
  return <>{children}</>;
}

/** Runs a mutation with a success message and refreshes the given queries. */
export async function run<T>(fn: () => Promise<T>, ok?: string, after?: () => unknown): Promise<T | undefined> {
  try {
    const r = await fn();
    if (ok) message.success(ok);
    await after?.();
    return r;
  } catch (e) {
    message.error(errorMessage(e));
    return undefined;
  }
}

export function useRefresh() {
  const qc = useQueryClient();
  return (...keys: string[]) => Promise.all(keys.map((k) => qc.invalidateQueries({ queryKey: [k] })));
}

export function ErrorAlert({ error }: { error: unknown }) {
  if (!error) return null;
  return <Alert type="error" showIcon title={errorMessage(error)} style={{ marginBottom: 12 }} />;
}

export const When = ({ value, time = true }: { value?: string | null; time?: boolean }) =>
  value ? (
    <Tooltip title={formatJalali(value, true)}>
      {/* «۳۸ دقیقه پیش» or a date is one piece: a narrow column breaks it into lines otherwise */}
      <span style={{ whiteSpace: "nowrap" }}>{time ? relativeTime(value) : formatJalali(value)}</span>
    </Tooltip>
  ) : (
    <span className="muted">—</span>
  );

export const Ltr = ({ children }: { children: ReactNode }) => <span className="ltr">{children}</span>;

export const Num = ({ value }: { value?: number | null }) => <span className="num">{value === null || value === undefined ? "—" : faNum(value)}</span>;

export function bytes(n?: number | null): string {
  if (n === null || n === undefined) return "—";
  const units = ["بایت", "کیلوبایت", "مگابایت", "گیگابایت", "ترابایت"];
  let i = 0;
  let v = n;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return `${faNum(v, i === 0 ? 0 : 1)} ${units[i]}`;
}

export function JsonView({ value }: { value: unknown }) {
  const { token } = theme.useToken();
  return (
    <pre className="ltr" style={{ background: token.colorFillTertiary, padding: 8, borderRadius: token.borderRadiusSM, fontSize: 12, maxHeight: 360, overflow: "auto", margin: 0 }}>
      {JSON.stringify(value, null, 2)}
    </pre>
  );
}

/** A secret (temporary password, API token) shown exactly once. */
export function showSecret(title: string, secret: string, hint?: string) {
  Modal.success({
    title,
    width: 520,
    content: (
      <div>
        {hint && <Typography.Paragraph>{hint}</Typography.Paragraph>}
        <Space.Compact style={{ width: "100%" }}>
          <Input readOnly value={secret} className="ltr" />
          <Button icon={<CopyOutlined />} onClick={() => navigator.clipboard?.writeText(secret).then(() => message.success("رونوشت شد."))} />
        </Space.Compact>
        <Typography.Paragraph type="warning" style={{ marginTop: 8, marginBottom: 0 }}>
          این مقدار دیگر نمایش داده نمی‌شود.
        </Typography.Paragraph>
      </div>
    ),
  });
}

// ------------------------------------------------------------------------------------------ labels
export const UNIT_KINDS: Record<string, string> = { organization: "سازمان", region: "منطقه/استان", branch: "شعبه", department: "اداره", team: "گروه کاری" };
export const UNIT_KIND_COLORS: Record<string, string> = { organization: "purple", region: "geekblue", branch: "green", department: "blue", team: "default" };
export const GROUP_KINDS: Record<string, string> = { local: "محلی", dynamic: "پویا", ldap: "Active Directory" };
export const GROUP_KIND_COLORS: Record<string, string> = { local: "blue", dynamic: "gold", ldap: "purple" };
export const LANES: Record<string, string> = { engine: "موتور فرایند", ai: "هوش مصنوعی", ingest: "نمایه‌سازی اسناد", notify: "اعلان‌ها", reports: "گزارش‌ها", system: "سامانه" };
/** Hardware profiles (server: HardwareProfile.Tiers), named as in docs/INSTALL_FA.md. */
export const HARDWARE_TIERS: Record<string, string> = {
  laptop: "لپ‌تاپ یا آزمایشی", small: "سرور کوچک", medium: "سرور متوسط", large: "سرور بزرگ", xlarge: "سرور خیلی بزرگ",
};
export const JOB_STATUS: Record<string, { label: string; color: string }> = {
  queued: { label: "در صف", color: "blue" },
  running: { label: "در حال اجرا", color: "processing" },
  done: { label: "انجام شد", color: "green" },
  failed: { label: "ناموفق", color: "red" },
  dead: { label: "متوقف (پس از تلاش‌ها)", color: "volcano" },
  cancelled: { label: "لغو شد", color: "default" },
};
export const HEALTH: Record<string, { label: string; color: string }> = {
  ok: { label: "سالم", color: "green" },
  warning: { label: "هشدار", color: "orange" },
  critical: { label: "بحرانی", color: "red" },
};
export const SECURABLE_TYPES: Record<string, string> = {
  system: "سامانه", workspace: "فضای کاری", form: "فرم/فهرست", process: "فرایند", library: "کتابخانه", folder: "پوشه", document: "سند",
  record: "رکورد", instance: "پرونده", report: "گزارش", dashboard: "داشبورد", dataset: "مجموعه‌داده",
};
export const PRINCIPAL_TYPES: Record<string, string> = { user: "کاربر", group: "گروه", org_unit: "واحد", role: "سمت", everyone: "همه" };

export function UserStatusTags({ u }: { u: any }) {
  return (
    <Space size={4} wrap>
      {u.status === "active" ? <Tag color="green">فعال</Tag> : <Tag color="red">غیرفعال</Tag>}
      {u.locked && <Tag color="volcano">قفل</Tag>}
      {u.source === "ldap" && <Tag color="purple">AD</Tag>}
      {u.isService && <Tag color="cyan">سرویس</Tag>}
      {u.isSystemAdmin && <Tag color="magenta">مدیر سامانه</Tag>}
      {u.mfaEnabled && <Tag>دومرحله‌ای</Tag>}
      {u.demo && <Tag color="gold">نمایشی</Tag>}
    </Space>
  );
}

// ------------------------------------------------------------------------------------------ directory data
export interface OrgUnit {
  id: string;
  parentId?: string | null;
  name: string;
  code?: string | null;
  kind: string;
  managerId?: string | null;
  sort?: number;
}

/** The org tree for pickers (everyone with "directory" may read it). */
export function useOrgTree() {
  return useQuery({ queryKey: ["org-tree"], queryFn: () => api.get<OrgUnit[]>("/directory/org-tree"), staleTime: 60_000 });
}

export function treeOf<T extends { id: string; parentId?: string | null }>(items: T[]): (T & { children: any[] })[] {
  const map = new Map<string, T & { children: any[] }>();
  items.forEach((i) => map.set(i.id, { ...i, children: [] }));
  const roots: (T & { children: any[] })[] = [];
  map.forEach((n) => {
    const p = n.parentId ? map.get(n.parentId) : undefined;
    if (p) p.children.push(n);
    else roots.push(n);
  });
  return roots;
}

export function OrgUnitSelect({ value, onChange, placeholder, allowClear = true, style }: {
  value?: string | null;
  onChange?: (v: string | null) => void;
  placeholder?: string;
  allowClear?: boolean;
  style?: React.CSSProperties;
}) {
  const tree = useOrgTree();
  const data = useMemo(() => {
    const conv = (n: any): any => ({ value: n.id, title: n.code ? `${n.name} (${n.code})` : n.name, children: n.children.map(conv) });
    return treeOf(tree.data ?? []).map(conv);
  }, [tree.data]);
  return (
    <TreeSelect
      showSearch
      treeNodeFilterProp="title"
      allowClear={allowClear}
      treeDefaultExpandAll
      placeholder={placeholder ?? "واحد سازمانی"}
      loading={tree.isLoading}
      value={value ?? undefined}
      onChange={(v) => onChange?.((v as string) ?? null)}
      treeData={data}
      style={{ minWidth: 220, ...style }}
    />
  );
}

export function useRoles(enabled = true) {
  return useQuery({ queryKey: ["admin-roles"], queryFn: () => api.get<any[]>("/admin/org/roles"), enabled, staleTime: 60_000 });
}

/** Fields of the user.* condition language for dynamic groups (and ABAC conditions). */
export function useUserFields(): FieldDef[] {
  const { can } = useAuth();
  const tree = useOrgTree();
  const roles = useRoles(can("manage_groups") || can("manage_org") || can("manage_users") || can("manage_security"));
  const groups = useQuery({
    queryKey: ["admin-groups-options"],
    queryFn: () => api.get<any>("/admin/groups", { pageSize: 500 }),
    enabled: can("manage_groups"),
    staleTime: 60_000,
  });
  const keys = useQuery({ queryKey: ["attribute-keys"], queryFn: () => api.get<{ key: string; users: number }[]>("/admin/users/attribute-keys"), staleTime: 60_000 });
  return useMemo(() => {
    const units = (tree.data ?? []).map((u) => ({ value: u.id, label: u.code ? `${u.name} (${u.code})` : u.name }));
    const roleOpts = (roles.data ?? []).map((r) => ({ value: r.id, label: r.name }));
    const groupOpts = ((groups.data?.items ?? []) as any[]).filter((g) => g.kind !== "dynamic").map((g) => ({ value: g.id, label: g.name }));
    const builtin = new Set(["title", "employeeNo", "department"]);
    return [
      { key: "user.orgUnitId", label: "واحد سازمانی", options: units },
      { key: "user.orgUnitPath", label: "واحد یا زیرمجموعه‌های آن (شامل)", options: units },
      { key: "user.roles", label: "سمت‌ها (شامل)", options: roleOpts },
      { key: "user.groups", label: "گروه‌ها (شامل)", options: groupOpts },
      { key: "user.username", label: "نام کاربری" },
      { key: "user.attributes.title", label: "عنوان شغلی" },
      { key: "user.attributes.employeeNo", label: "شماره پرسنلی" },
      { key: "user.attributes.department", label: "اداره (از دامنه)" },
      ...(keys.data ?? []).filter((k) => !builtin.has(k.key)).map((k) => ({ key: `user.attributes.${k.key}`, label: `ویژگی: ${k.key}` })),
    ];
  }, [tree.data, roles.data, groups.data, keys.data]);
}

/**
 * A file an export endpoint makes (GET /api{path}, the session cookie signs it): the browser downloads it under the
 * name the server gives. Empty query values are left out.
 */
export function ExportButton({ path, query, children = "خروجی اکسل" }: { path: string; query?: Record<string, string | number | null | undefined>; children?: ReactNode }) {
  const p = new URLSearchParams();
  Object.entries(query ?? {}).forEach(([k, v]) => v !== null && v !== undefined && v !== "" && p.set(k, String(v)));
  const qs = p.toString();
  return <Button icon={<DownloadOutlined />} href={`/api${path}${qs ? `?${qs}` : ""}`}>{children}</Button>;
}

// ------------------------------------------------------------------------------------------ settings sections
const MASK = "••••••••";

/**
 * A runtime settings section (core: GET/PUT /api/admin/settings/{key}) as a form. Secrets come back masked; a masked
 * value is sent back unchanged and the server keeps the stored secret. «تاریخچه» lists the section's versions, compares
 * one with the section now and restores it (labels read from this form).
 */
export function SettingsForm({ section, title, children, extra, onSaved, transformIn, transformOut, form: external }: {
  section: string;
  title?: ReactNode;
  children: ReactNode;
  extra?: ReactNode;
  onSaved?: (v: any) => void;
  transformIn?: (v: any) => any;
  transformOut?: (v: any) => any;
  /** pass a form instance to read the values from outside (e.g. "test connection") */
  form?: FormInstance;
}) {
  const [own] = Form.useForm();
  const form = external ?? own;
  const qc = useQueryClient();
  const q = useQuery({ queryKey: ["settings", section], queryFn: () => api.get<any>(`/admin/settings/${section}`) });
  const [saving, setSaving] = useState(false);
  const fields = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (q.data) form.setFieldsValue(transformIn ? transformIn(q.data) : q.data);
  }, [q.data]);
  // the next save starts from what is stored now, not from the copy read when the form opened
  const stored = (r: any) => {
    qc.setQueryData(["settings", section], r);
    form.setFieldsValue(transformIn ? transformIn(r) : r);
    onSaved?.(r);
  };
  const save = async (values: any) => {
    setSaving(true);
    try {
      // values the form does not show go back as read; the server keeps what only its own actions change
      const body = { ...q.data, ...(transformOut ? transformOut(values) : values) };
      const r = await api.put(`/admin/settings/${section}`, body);
      message.success("تنظیمات ذخیره شد.");
      stored(r);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  const history = <SettingsHistoryButton section={section} labels={() => fieldLabels(fields.current)} onRestored={stored} />;
  return (
    <Card size="small" title={title} extra={extra ? <Space wrap>{extra}{history}</Space> : history} style={{ marginBottom: 16 }}>
      <div ref={fields}>
        <ErrorAlert error={q.error} />
        {q.isLoading ? (
          <Spin />
        ) : (
          <Form form={form} layout="vertical" onFinish={save} style={{ maxWidth: 760 }}>
            {children}
            <Button type="primary" htmlType="submit" icon={<SaveOutlined />} loading={saving}>
              ذخیره
            </Button>
          </Form>
        )}
      </div>
    </Card>
  );
}

/** Password input for a [Secret] setting: shows the mask when a value is stored. */
export function SecretInput({ value, onChange, placeholder }: { value?: string; onChange?: (v: string) => void; placeholder?: string }) {
  const stored = value === MASK;
  return (
    <Input.Password
      className="ltr"
      value={stored ? "" : value}
      placeholder={stored ? "ذخیره شده است؛ برای تغییر مقدار تازه وارد کنید" : placeholder}
      onChange={(e) => onChange?.(e.target.value === "" && stored ? MASK : e.target.value)}
      autoComplete="new-password"
    />
  );
}

/** "HH:mm" input. */
export const TimeInput = (props: any) => <Input {...props} className="ltr" style={{ width: 110 }} placeholder="07:30" maxLength={5} />;

export const timeRule = { pattern: /^([01]\d|2[0-3]):[0-5]\d$/, message: "به شکل ۰۷:۳۰ (ساعت:دقیقه)" };

export function Muted({ children }: { children: ReactNode }) {
  return <Typography.Text type="secondary">{children}</Typography.Text>;
}
