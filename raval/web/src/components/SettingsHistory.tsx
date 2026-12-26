import { useState } from "react";
import { Alert, Button, Checkbox, Drawer, Popconfirm, Space, Table, Tag, Typography, message } from "antd";
import { ArrowRightOutlined, HistoryOutlined, RollbackOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";

/** One field a save changed (the audit event's and the version's `changes`): a secret only as changed. */
export interface SettingChange {
  field: string;
  before?: unknown;
  after?: unknown;
  secret?: boolean;
}

/** A version of a settings section (GET /api/admin/settings/{key}/history); `baseline`: the section before its first recorded change. */
export interface SettingsVersion {
  id: string;
  changedAt: string;
  changedByName?: string | null;
  restoredFrom?: string | null;
  changes?: SettingChange[] | null;
  baseline: boolean;
}

interface ComparedField {
  field: string;
  same: boolean;
  secret?: boolean;
  missing?: boolean;
  version?: unknown;
  current?: unknown;
}

/**
 * The labels a settings form shows for its fields, by field name: AntD gives a field's control the field's name as its
 * id (nested names joined by «_») and its label points at it.
 */
export function fieldLabels(root: ParentNode | null | undefined): Record<string, string> {
  const labels: Record<string, string> = {};
  root?.querySelectorAll<HTMLLabelElement>("label[for]").forEach((l) => {
    const text = l.textContent?.trim();
    if (text && l.htmlFor) labels[l.htmlFor] = text;
  });
  return labels;
}

/** A stored setting's value as people read it: yes/no, Persian digits, lists joined, anything else as its JSON. */
export function SettingValue({ value }: { value: unknown }) {
  if (value === null || value === undefined || value === "" || (Array.isArray(value) && value.length === 0)) return <span className="muted">—</span>;
  if (typeof value === "boolean") return <>{value ? "بله" : "خیر"}</>;
  if (typeof value === "number") return <>{faNum(value)}</>;
  if (typeof value === "string") return <span dir="auto">{value}</span>;
  if (Array.isArray(value) && value.every((v) => v === null || typeof v !== "object"))
    return <span dir="auto">{value.map((v) => (typeof v === "number" ? faNum(v) : String(v))).join("، ")}</span>;
  return <code className="ltr" style={{ whiteSpace: "pre-wrap", wordBreak: "break-all", fontSize: 12 }}>{JSON.stringify(value)}</code>;
}

function FieldName({ field, labels }: { field: string; labels?: Record<string, string> }) {
  const label = labels?.[field];
  return label ? (
    <>
      {label}
      <div className="muted ltr" style={{ fontSize: 11 }}>{field}</div>
    </>
  ) : (
    <span className="ltr">{field}</span>
  );
}

/** What a save changed, field by field (the settings history and the audit log). */
export function SettingChanges({ changes, labels }: { changes: SettingChange[]; labels?: Record<string, string> }) {
  if (changes.length === 0) return <Typography.Text type="secondary">هیچ مقداری تغییر نکرد.</Typography.Text>;
  return (
    <Table<SettingChange> size="small" rowKey="field" pagination={false} dataSource={changes}
      columns={[
        { title: "تنظیم", dataIndex: "field", render: (f: string) => <FieldName field={f} labels={labels} /> },
        { title: "پیش از", render: (_, c) => (c.secret ? <Tag>محرمانه</Tag> : <SettingValue value={c.before} />) },
        { title: "پس از", render: (_, c) => (c.secret ? <Tag color="orange">تغییر کرد</Tag> : <SettingValue value={c.after} />) },
      ]} />
  );
}

/** One version beside the section as it is now, and its restore (secrets stay as they are: the history keeps none). */
function Comparison({ section, version, labels, onBack, onRestored }: {
  section: string;
  version: SettingsVersion;
  labels: Record<string, string>;
  onBack: () => void;
  onRestored?: (value: any) => void;
}) {
  const qc = useQueryClient();
  const q = useQuery({
    queryKey: ["settings-history", section, version.id],
    queryFn: () => api.get<{ fields: ComparedField[] }>(`/admin/settings/${section}/history/${version.id}`),
  });
  const [onlyDifferences, setOnlyDifferences] = useState(true);
  const [restoring, setRestoring] = useState(false);
  const fields = q.data?.fields ?? [];
  const restorable = fields.some((f) => !f.same && !f.secret);
  const restore = async () => {
    setRestoring(true);
    try {
      const value = await api.post<any>(`/admin/settings/${section}/history/${version.id}/restore`, {});
      message.success("نسخه بازگردانی شد.");
      await qc.invalidateQueries({ queryKey: ["settings-history", section] });
      onRestored?.(value);
      onBack();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setRestoring(false);
    }
  };
  return (
    <Space orientation="vertical" size={12} style={{ width: "100%" }}>
      <Space wrap>
        <Button icon={<ArrowRightOutlined />} onClick={onBack}>نسخه‌ها</Button>
        <Typography.Text>نسخهٔ {formatJalali(version.changedAt, true)} در برابر وضعیت فعلی</Typography.Text>
      </Space>
      {q.error && <Alert type="error" showIcon title={errorMessage(q.error)} />}
      <Checkbox checked={onlyDifferences} onChange={(e) => setOnlyDifferences(e.target.checked)}>فقط تفاوت‌ها</Checkbox>
      <Table<ComparedField> size="small" rowKey="field" pagination={false} loading={q.isLoading}
        dataSource={fields.filter((f) => !onlyDifferences || !f.same)}
        locale={{ emptyText: "این نسخه با وضعیت فعلی یکی است." }}
        columns={[
          { title: "تنظیم", dataIndex: "field", render: (f: string) => <FieldName field={f} labels={labels} /> },
          {
            title: "در این نسخه",
            render: (_, f) => (f.secret ? <Tag>محرمانه</Tag> : f.missing ? <span className="muted">در این نسخه نبود</span> : <SettingValue value={f.version} />),
          },
          {
            title: "اکنون",
            render: (_, f) => (f.secret
              ? f.same ? <span className="muted">از این نسخه تاکنون تغییر نکرده</span> : <Tag color="orange">از این نسخه تاکنون تغییر کرده</Tag>
              : <SettingValue value={f.current} />),
          },
          { title: "", width: 80, render: (_, f) => (f.same ? <Tag color="green">یکسان</Tag> : <Tag color="gold">متفاوت</Tag>) },
        ]} />
      <Popconfirm title="بازگردانی این نسخه؟" description="مقادیر این نسخه جای مقادیر فعلی را می‌گیرد؛ رمزها و کلیدهای محرمانه همان که اکنون هست می‌ماند."
        okText="بازگردانی" cancelText="انصراف" onConfirm={restore} disabled={!restorable}>
        <Button type="primary" icon={<RollbackOutlined />} loading={restoring} disabled={!restorable}>بازگردانی این نسخه</Button>
      </Popconfirm>
    </Space>
  );
}

function Versions({ section, labels, onRestored }: { section: string; labels: Record<string, string>; onRestored?: (value: any) => void }) {
  const q = useQuery({ queryKey: ["settings-history", section], queryFn: () => api.get<SettingsVersion[]>(`/admin/settings/${section}/history`) });
  const [comparing, setComparing] = useState<SettingsVersion | null>(null);
  if (comparing)
    return <Comparison section={section} version={comparing} labels={labels} onBack={() => setComparing(null)} onRestored={onRestored} />;
  return (
    <>
      {q.error && <Alert type="error" showIcon title={errorMessage(q.error)} style={{ marginBottom: 12 }} />}
      <Table<SettingsVersion> size="small" rowKey="id" loading={q.isLoading} dataSource={q.data ?? []} pagination={{ pageSize: 20, hideOnSinglePage: true }}
        locale={{ emptyText: "هنوز تغییری ثبت نشده است." }}
        expandable={{ expandedRowRender: (v) => <SettingChanges changes={v.changes ?? []} labels={labels} />, rowExpandable: (v) => !!v.changes?.length }}
        columns={[
          { title: "زمان", dataIndex: "changedAt", render: (t: string) => formatJalali(t, true) },
          { title: "انجام‌دهنده", render: (_, v) => (v.baseline ? <span className="muted">پیش از نخستین تغییر ثبت‌شده</span> : v.changedByName ?? "سامانه") },
          {
            title: "تغییرها",
            render: (_, v) => (v.baseline ? "—" : (
              <>
                {v.restoredFrom && <Tag color="blue">بازگردانی</Tag>}
                {(v.changes ?? []).map((c) => labels[c.field] ?? c.field).join("، ")}
              </>
            )),
          },
          { title: "", width: 120, render: (_, v) => <Button size="small" onClick={() => setComparing(v)}>مقایسه</Button> },
        ]} />
    </>
  );
}

/**
 * «تاریخچه» of a settings section: its versions (who changed what, from what to what), each compared with the section as
 * it is now and restored. `labels` reads the page's field labels when the history opens (see {@link fieldLabels}).
 */
export function SettingsHistoryButton({ section, labels, onRestored }: {
  section: string;
  labels?: () => Record<string, string>;
  onRestored?: (value: any) => void;
}) {
  const [open, setOpen] = useState(false);
  const [names, setNames] = useState<Record<string, string>>({});
  return (
    <>
      <Button icon={<HistoryOutlined />} onClick={() => { setNames(labels?.() ?? {}); setOpen(true); }}>تاریخچه</Button>
      <Drawer title="تاریخچهٔ تنظیمات" open={open} onClose={() => setOpen(false)} size={760} destroyOnHidden>
        {open && <Versions section={section} labels={names} onRestored={onRestored} />}
      </Drawer>
    </>
  );
}
