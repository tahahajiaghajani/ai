import { useEffect, useMemo, useState } from "react";
import {
  Alert, Button, Card, Checkbox, Col, Collapse, Drawer, Empty, Form, Input, InputNumber, Popconfirm, Radio, Row, Select, Space, Statistic, Table, Tabs, Tag, Typography,
} from "antd";
import { LockOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useSearchParams } from "react-router";
import { api } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { DateInput as JalaliDateInput } from "../components/DateInput";
import { faNum } from "@/lib/persian";
import { AccessReport } from "../components/AccessReport";
import { DelegationForm, DelegationList, RequestsTable, ReviewDrawer, ReviewsTable } from "../components/Workflows";
import { ErrorAlert, ExportButton, PRINCIPAL_TYPES, ROOT_SECURABLE, SECURABLE_TYPES, When, run, useRefresh } from "../shared";

export default function AccessPage() {
  const { can, canAny } = useAuth();
  const [params, setParams] = useSearchParams();
  const tab = params.get("tab") ?? "global";
  const sec = can("manage_security");
  const items = [
    { key: "global", label: "دسترسی‌های سامانه", children: <GlobalPermissions /> },
    { key: "levels", label: "سطوح دسترسی", children: <Levels /> },
    { key: "requests", label: "درخواست‌ها", children: <AllRequests /> },
    { key: "reviews", label: "بازبینی‌ها", children: <Reviews /> },
    { key: "report", label: "گزارش دسترسی", children: <PrincipalReport /> },
    { key: "oversharing", label: "اشتراک بیش‌ازحد", children: <Oversharing /> },
    { key: "sod", label: "تفکیک وظایف", children: <Sod /> },
    ...(canAny(["manage_users", "audit_log"]) ? [{ key: "delegations", label: "جانشینی‌ها", children: <AdminDelegations /> }] : []),
  ].filter((i) => sec || !["global", "levels"].includes(i.key));
  return (
    <div className="page">
      <PageHeader title="دسترسی‌ها" />
      <Tabs activeKey={tab} onChange={(k) => setParams({ tab: k }, { replace: true })} destroyOnHidden items={items} />
    </div>
  );
}

// ------------------------------------------------------------------------------------------ global permissions
function GlobalPermissions() {
  const [open, setOpen] = useState(false);
  const refresh = useRefresh();
  const q = useQuery({ queryKey: ["perms", ROOT_SECURABLE], queryFn: () => api.get<any>(`/securables/${ROOT_SECURABLE}/permissions`) });
  const d = q.data;
  return (
    <>
      <Space style={{ marginBottom: 12 }}>
        <Button type="primary" icon={<LockOutlined />} onClick={() => setOpen(true)} disabled={!d?.canManage}>مدیریت دسترسی‌های سامانه</Button>
        {d && !d.canManage && <Typography.Text type="secondary">تغییر این فهرست به «کنترل کامل» روی ریشهٔ سامانه نیاز دارد.</Typography.Text>}
      </Space>
      <ErrorAlert error={q.error} />
      <Table size="small" rowKey="id" loading={q.isLoading} dataSource={d?.assignments ?? []} pagination={false}
        columns={[
          { title: "گیرنده", render: (_, a: any) => <Space><Tag>{PRINCIPAL_TYPES[a.principal.type]}</Tag>{a.principal.name}</Space> },
          { title: "سطح", render: (_, a: any) => <>{a.effect === "deny" && <Tag color="red">منع</Tag>}{a.levelName}</> },
          { title: "تا", render: (_, a: any) => (a.validTo ? <When value={a.validTo} time={false} /> : "دائمی") },
          { title: "دهنده", render: (_, a: any) => <span className="muted">{a.grantedByName ?? "سامانه"} · <When value={a.grantedAt} /></span> },
          { title: "دلیل", dataIndex: "reason" },
        ]} />
      <PermissionsPanel securableId={ROOT_SECURABLE} open={open} onClose={() => { setOpen(false); refresh("perms"); }} title="دسترسی‌های سامانه (ریشه)" />
    </>
  );
}

// ------------------------------------------------------------------------------------------ permission levels
function Levels() {
  const levels = useQuery({ queryKey: ["permission-levels"], queryFn: () => api.get<any[]>("/permission-levels") });
  const catalog = useQuery({ queryKey: ["perm-catalog"], queryFn: () => api.get<any[]>("/permission-levels/catalog") });
  const [editing, setEditing] = useState<any | null>(null);
  const refresh = useRefresh();
  const name = (c: string) => catalog.data?.find((x) => x.code === c)?.name ?? c;
  return (
    <>
      <Button type="primary" icon={<PlusOutlined />} style={{ marginBottom: 12 }} onClick={() => setEditing({ scope: "object", permissions: [] })}>سطح جدید</Button>
      <Table size="small" rowKey="id" loading={levels.isLoading} dataSource={levels.data ?? []} pagination={false}
        columns={[
          { title: "نام", render: (_, l: any) => <>{l.name}{l.isBuiltin && <Tag style={{ marginInlineStart: 6 }}>پیش‌ساخته</Tag>}</> },
          { title: "نوع", dataIndex: "scope", render: (s) => (s === "global" ? <Tag color="magenta">سامانه‌ای</Tag> : <Tag color="blue">مورد</Tag>) },
          { title: "مجوزها", render: (_, l: any) => <span className="muted">{(l.permissions as string[]).filter((p) => p !== "directory" || l.scope === "global").map(name).join("، ")}</span> },
          {
            title: "",
            width: 160,
            render: (_, l: any) => (
              <Space>
                <Button size="small" onClick={() => setEditing(l)}>{l.isBuiltin ? "مشاهده" : "ویرایش"}</Button>
                {!l.isBuiltin && (
                  <Popconfirm title="این سطح حذف شود؟" onConfirm={() => run(() => api.del(`/permission-levels/${l.id}`), "حذف شد.", () => refresh("permission-levels"))}>
                    <Button size="small" danger>حذف</Button>
                  </Popconfirm>
                )}
              </Space>
            ),
          },
        ]} />
      <LevelEditor level={editing} catalog={catalog.data ?? []} onClose={() => setEditing(null)} onSaved={() => { setEditing(null); refresh("permission-levels"); }} />
    </>
  );
}

function LevelEditor({ level, catalog, onClose, onSaved }: { level: any | null; catalog: any[]; onClose: () => void; onSaved: () => void }) {
  const [form] = Form.useForm();
  const scope = Form.useWatch("scope", form) ?? level?.scope ?? "object";
  useEffect(() => {
    if (level) form.setFieldsValue({ code: level.code ?? "", name: level.name ?? "", description: level.description ?? "", scope: level.scope ?? "object", permissions: level.permissions ?? [] });
  }, [level]);
  const groups = useMemo(() => {
    const m = new Map<string, any[]>();
    catalog.filter((c) => c.scope === scope).forEach((c) => m.set(c.group, [...(m.get(c.group) ?? []), c]));
    return [...m.entries()];
  }, [catalog, scope]);
  const readOnly = !!level?.isBuiltin;
  const save = async (v: any) => {
    const ok = level?.id
      ? await run(() => api.put(`/permission-levels/${level.id}`, v), "ذخیره شد.")
      : await run(() => api.post("/permission-levels", v), "سطح ساخته شد.");
    if (ok) onSaved();
  };
  return (
    <Drawer title={level?.id ? `سطح «${level.name}»` : "سطح دسترسی جدید"} open={!!level} onClose={onClose} size={720} destroyOnHidden
      extra={!readOnly && <Button type="primary" onClick={() => form.submit()}>ذخیره</Button>}>
      {readOnly && <Alert type="info" showIcon style={{ marginBottom: 12 }} title="سطح‌های پیش‌ساخته تغییر نمی‌کنند؛ برای ترکیب دیگر، سطح تازه بسازید." />}
      <Form form={form} layout="vertical" onFinish={save} disabled={readOnly}>
        <Space wrap style={{ width: "100%" }}>
          <Form.Item name="name" label="نام" rules={[{ required: true }]}><Input /></Form.Item>
          <Form.Item name="code" label="کد لاتین" rules={[{ required: true, pattern: /^[a-z][a-z0-9_]{1,40}$/, message: "حرف کوچک لاتین، عدد و _" }]}>
            <Input className="ltr" disabled={!!level?.id} />
          </Form.Item>
        </Space>
        <Form.Item name="description" label="توضیح"><Input /></Form.Item>
        <Form.Item name="scope" label="نوع">
          <Radio.Group disabled={!!level?.id} options={[{ value: "object", label: "روی موارد (فضای کاری، فرم، فرایند…)" }, { value: "global", label: "سامانه‌ای (روی ریشه)" }]} />
        </Form.Item>
        <Form.Item name="permissions">
          <Checkbox.Group style={{ width: "100%" }}>
            {groups.map(([g, items]) => (
              <Card key={g} size="small" title={g} style={{ marginBottom: 8, width: "100%" }}>
                <Row gutter={[8, 8]}>
                  {items.map((c) => (
                    <Col key={c.code} xs={24} md={12}>
                      <Checkbox value={c.code}>{c.name}</Checkbox>
                      <div className="muted" style={{ fontSize: 12, paddingInlineStart: 24 }}>{c.description}</div>
                    </Col>
                  ))}
                </Row>
              </Card>
            ))}
          </Checkbox.Group>
        </Form.Item>
      </Form>
    </Drawer>
  );
}

// ------------------------------------------------------------------------------------------ requests and reviews
function AllRequests() {
  const [status, setStatus] = useState("pending");
  const q = useQuery({ queryKey: ["access-requests", "all", status], queryFn: () => api.get<any[]>("/access-requests", { box: "all", status }) });
  const refresh = useRefresh();
  return (
    <>
      <Radio.Group value={status} onChange={(e) => setStatus(e.target.value)} optionType="button" style={{ marginBottom: 12 }}
        options={[
          { value: "manager", label: "در انتظار مدیر" }, { value: "pending", label: "در انتظار" }, { value: "approved", label: "تأییدشده" },
          { value: "rejected", label: "ردشده" }, { value: "expired", label: "منقضی" }, { value: "", label: "همه" },
        ]} />
      <ErrorAlert error={q.error} />
      <RequestsTable rows={q.data ?? []} loading={q.isLoading} mode="all" onChanged={() => refresh("access-requests")} />
      <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>تصمیم دربارهٔ هر درخواست با مدیران دسترسی همان مورد است (صفحهٔ «دسترسی و جانشینی» آن‌ها).</Typography.Paragraph>
    </>
  );
}

function Reviews() {
  const { can } = useAuth();
  const [status, setStatus] = useState("open");
  const [open, setOpen] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);
  const q = useQuery({ queryKey: ["admin-access-reviews", status], queryFn: () => api.get<any[]>("/admin/access-reviews", { status }) });
  const refresh = useRefresh();
  return (
    <>
      <Space style={{ marginBottom: 12 }}>
        {can("manage_security") && <Button type="primary" icon={<PlusOutlined />} onClick={() => setCreating(true)}>بازبینی جدید</Button>}
        <Radio.Group value={status} onChange={(e) => setStatus(e.target.value)} optionType="button"
          options={[{ value: "open", label: "باز" }, { value: "completed", label: "کامل‌شده" }, { value: "", label: "همه" }]} />
        <ExportButton path="/admin/access-reviews/export" query={{ status }} />
      </Space>
      <ReviewsTable rows={q.data ?? []} loading={q.isLoading} onOpen={setOpen}
        onCancel={can("manage_security") ? (id) => run(() => api.post(`/admin/access-reviews/${id}/cancel`), "لغو شد.", () => refresh("admin-access-reviews")) : undefined} />
      <ReviewDrawer id={open} onClose={() => setOpen(null)} />
      <CreateReview open={creating} onClose={() => setCreating(false)} onCreated={(id) => { setCreating(false); refresh("admin-access-reviews"); setOpen(id); }} />
    </>
  );
}

export function SecurablePicker({ value, onChange }: { value?: string; onChange?: (v: string) => void }) {
  const [q, setQ] = useState("");
  const list = useQuery({ queryKey: ["admin-securables", q], queryFn: () => api.get<any[]>("/admin/access/securables", { q }) });
  return (
    <Select showSearch filterOption={false} onSearch={setQ} value={value} onChange={onChange} placeholder="جستجوی فضای کاری، فرم، فرایند…" style={{ minWidth: 320 }}
      loading={list.isFetching}
      options={(list.data ?? []).map((s) => ({
        value: s.id,
        label: `${SECURABLE_TYPES[s.type] ?? s.type}: ${s.title ?? "—"}${s.workspaceName && s.type !== "workspace" ? ` (${s.workspaceName})` : ""}${s.inherits ? " — ارث‌بر" : ""}`,
      }))} />
  );
}

function CreateReview({ open, onClose, onCreated }: { open: boolean; onClose: () => void; onCreated: (id: string) => void }) {
  const [form] = Form.useForm();
  const kind = Form.useWatch("kind", form) ?? "securable";
  const groups = useQuery({ queryKey: ["admin-groups-options"], queryFn: () => api.get<any>("/admin/groups", { pageSize: 500, kind: "local" }), enabled: open });
  const submit = async (v: any) => {
    const r = await run(() => api.post<{ id: string }>("/admin/access-reviews", { ...v, reviewerId: (v.reviewer as Principal).id }), "بازبینی ساخته و به بازبین سپرده شد.");
    if (r) { form.resetFields(); onCreated(r.id); }
  };
  return (
    <Drawer title="بازبینی دسترسی جدید" open={open} onClose={onClose} size={640} destroyOnHidden extra={<Button type="primary" onClick={() => form.submit()}>ساخت</Button>}>
      <Form form={form} layout="vertical" onFinish={submit} initialValues={{ kind: "securable", defaultDecision: null, autoApply: false }}>
        <Form.Item name="kind" label="موضوع">
          <Radio.Group options={[{ value: "securable", label: "دسترسی‌های یک مورد" }, { value: "group", label: "اعضای یک گروه" }]} />
        </Form.Item>
        {kind === "securable" ? (
          <Form.Item name="securableId" label="مورد" rules={[{ required: true }]} extra="اگر مورد دسترسی‌ها را به ارث می‌برد، دسترسی‌های محل تعریف آن بازبینی می‌شود.">
            <SecurablePicker />
          </Form.Item>
        ) : (
          <Form.Item name="groupId" label="گروه محلی" rules={[{ required: true }]}>
            <Select showSearch optionFilterProp="label" options={((groups.data?.items ?? []) as any[]).map((g) => ({ value: g.id, label: g.name }))} />
          </Form.Item>
        )}
        <Form.Item name="name" label="عنوان (اختیاری)"><Input /></Form.Item>
        <Form.Item name="reviewer" label="بازبین" rules={[{ required: true }]}><PrincipalPicker types={["user"]} /></Form.Item>
        <Form.Item name="dueAt" label="مهلت"><JalaliDateInput /></Form.Item>
        <Form.Item name="defaultDecision" label="موارد بی‌تصمیم هنگام پایان">
          <Radio.Group options={[{ value: null, label: "باید همه تصمیم داشته باشند" }, { value: "keep", label: "نگه‌داشتن" }, { value: "remove", label: "حذف" }]} />
        </Form.Item>
        <Form.Item name="autoApply" valuePropName="checked"><Checkbox>پس از مهلت خودکار اعمال شود</Checkbox></Form.Item>
        <Form.Item name="description" label="توضیح برای بازبین"><Input.TextArea rows={2} /></Form.Item>
      </Form>
    </Drawer>
  );
}

// ------------------------------------------------------------------------------------------ reports
function PrincipalReport() {
  const [who, setWho] = useState<Principal | null>(null);
  return (
    <>
      <PrincipalPicker types={["user", "group", "org_unit", "role"]} value={who} onChange={setWho} placeholder="کاربر، گروه، واحد یا سمت" style={{ minWidth: 360 }} />
      <div style={{ marginTop: 16 }}>
        {who?.id ? <AccessReport key={`${who.type}:${who.id}`} type={who.type as any} id={who.id} /> : <Empty description="گیرنده‌ای انتخاب کنید تا همهٔ دسترسی‌هایش را ببینید" />}
      </div>
    </>
  );
}

const SEVERITY: Record<string, { label: string; color: string }> = { high: { label: "زیاد", color: "red" }, medium: { label: "متوسط", color: "orange" } };

function Oversharing() {
  const [largeGroup, setLargeGroup] = useState(100);
  const [uniqueLimit, setUniqueLimit] = useState(50);
  const [perms, setPerms] = useState<{ id: string; title: string } | null>(null);
  const [workspace, setWorkspace] = useState<any | null>(null);
  const q = useQuery({ queryKey: ["oversharing", largeGroup, uniqueLimit], queryFn: () => api.get<any>("/admin/access/oversharing", { largeGroup, uniqueLimit }) });
  const d = q.data;
  const securable = (s: any) => (
    <>
      <Tag>{SECURABLE_TYPES[s.type] ?? s.type}</Tag>
      <a onClick={() => setPerms({ id: s.id, title: s.title ?? "" })}>{s.title ?? "—"}</a>
      {s.sensitivity && s.sensitivity !== "internal" && <Tag color="red" style={{ marginInlineStart: 4 }}>{s.sensitivity}</Tag>}
      {s.workspaceName && <div className="muted" style={{ fontSize: 12 }}>{s.workspaceName}</div>}
    </>
  );
  const grantColumns = (withPeople: boolean) => [
    { title: "شدت", width: 80, render: (_: unknown, r: any) => <Tag color={SEVERITY[r.severity]?.color}>{SEVERITY[r.severity]?.label}</Tag> },
    { title: "مورد", render: (_: unknown, r: any) => securable(r.securable) },
    { title: "گیرنده", render: (_: unknown, r: any) => <>{PRINCIPAL_TYPES[r.principal.type]} «{r.principal.name}»{withPeople && r.people !== null && <span className="muted"> ({faNum(r.people)} نفر)</span>}</> },
    { title: "سطح", dataIndex: "level" },
    { title: "ارث‌بران", dataIndex: "inheritedCount", render: (v: number) => faNum(v) },
  ];
  return (
    <>
      <Space wrap style={{ marginBottom: 12 }}>
        <span>گروه بزرگ از</span><InputNumber min={1} value={largeGroup} onChange={(v) => setLargeGroup(v ?? 100)} /><span>نفر</span>
        <span>سقف دسترسی اختصاصی هر فضای کاری</span><InputNumber min={1} value={uniqueLimit} onChange={(v) => setUniqueLimit(v ?? 50)} />
        <ExportButton path="/admin/access/oversharing/export" query={{ largeGroup, uniqueLimit }} />
      </Space>
      <ErrorAlert error={q.error} />
      {d && (
        <>
          <Row gutter={[12, 12]} style={{ marginBottom: 12 }}>
            {[
              ["باز برای همه", d.summary.everyone], ["گروه/واحد بزرگ", d.summary.largeGroups], ["دسترسی مستقیم کاربر", d.summary.directGrants],
              ["فضای کاری بیش از سقف", d.summary.workspacesOverLimit], ["دسترسی بی‌صاحب", d.summary.orphaned], ["منقضی و باقی‌مانده", d.summary.expired],
            ].map(([t, v]) => (
              <Col key={t as string} xs={12} md={8} lg={4}><Card size="small"><Statistic title={t as string} value={v as number} formatter={(n) => faNum(Number(n))} styles={{ content: { color: (v as number) > 0 ? "#cf1322" : undefined } }} /></Card></Col>
            ))}
          </Row>
          <Collapse defaultActiveKey={["everyone", "large"]} items={[
            { key: "everyone", label: `موارد باز برای «همهٔ کاربران» (${faNum(d.everyone.length)})`, children: <Table size="small" rowKey="assignmentId" dataSource={d.everyone} pagination={{ pageSize: 20, hideOnSinglePage: true }} columns={grantColumns(false)} /> },
            { key: "large", label: `دسترسی گروه‌ها و واحدهای بزرگ (${faNum(d.large.length)})`, children: <Table size="small" rowKey="assignmentId" dataSource={d.large} pagination={{ pageSize: 20, hideOnSinglePage: true }} columns={grantColumns(true)} /> },
            {
              key: "unique", label: "دسترسی‌های اختصاصی در هر فضای کاری",
              children: (
                <Table size="small" rowKey={(r: any) => r.workspaceId ?? "none"} dataSource={d.unique} pagination={false}
                  onRow={(r: any) => ({ onClick: () => setWorkspace(r), style: { cursor: "pointer" } })}
                  columns={[
                    { title: "فضای کاری", render: (_, r: any) => r.workspaceName ?? <span className="muted">بیرون از فضای کاری</span> },
                    { title: "موارد اختصاصی", render: (_, r: any) => <>{faNum(r.uniqueItems)}{r.overLimit && <Tag color="red" style={{ marginInlineStart: 6 }}>بیش از سقف</Tag>}</> },
                    { title: "همهٔ موارد", dataIndex: "securables", render: (v) => faNum(v) },
                  ]} />
              ),
            },
            {
              key: "direct", label: `دسترسی مستقیم به کاربران (${faNum(d.summary.directGrants)})`,
              children: (
                <>
                  <Space wrap style={{ marginBottom: 8 }}>{(d.directByWorkspace as any[]).map((w) => <Tag key={w.workspaceId ?? "none"}>{w.workspaceName ?? "بیرون از فضای کاری"}: {faNum(w.grants)}</Tag>)}</Space>
                  <Table size="small" rowKey="assignmentId" dataSource={d.direct} pagination={{ pageSize: 20, hideOnSinglePage: true }} columns={grantColumns(false)} />
                </>
              ),
            },
            {
              key: "orphaned", label: `دسترسی‌های بی‌صاحب (${faNum(d.orphaned.length)})`,
              children: (
                <Table size="small" rowKey="assignmentId" dataSource={d.orphaned} pagination={{ pageSize: 20, hideOnSinglePage: true }} columns={[
                  { title: "مورد", render: (_, r: any) => securable({ id: r.securableId, type: r.securableType, title: r.securableTitle, workspaceName: r.workspaceName }) },
                  { title: "گیرنده", render: (_, r: any) => <>{PRINCIPAL_TYPES[r.principalType]} «{r.principalName ?? "—"}»</> },
                  { title: "مشکل", dataIndex: "problem", render: (p) => <Tag color="red">{p === "disabled" ? "غیرفعال" : p === "deleted" ? "حذف‌شده" : "ناموجود"}</Tag> },
                  { title: "سطح", dataIndex: "level" },
                ]} />
              ),
            },
            {
              key: "expired", label: `دسترسی‌های منقضی (${faNum(d.expired.length)})`,
              children: (
                <Table size="small" rowKey="assignmentId" dataSource={d.expired} pagination={{ pageSize: 20, hideOnSinglePage: true }} columns={[
                  { title: "مورد", render: (_, r: any) => securable({ id: r.securableId, type: r.securableType, title: r.securableTitle }) },
                  { title: "گیرنده", render: (_, r: any) => <>{PRINCIPAL_TYPES[r.principalType]} «{r.principalName}»</> },
                  { title: "سطح", dataIndex: "level" },
                  { title: "پایان", render: (_, r: any) => <When value={r.validTo} time={false} /> },
                ]} />
              ),
            },
          ]} />
        </>
      )}
      {perms && <PermissionsPanel securableId={perms.id} open onClose={() => setPerms(null)} title={`دسترسی‌های «${perms.title}»`} />}
      <UniqueDrawer workspace={workspace} onClose={() => setWorkspace(null)} onOpen={(id, title) => setPerms({ id, title })} />
    </>
  );
}

function UniqueDrawer({ workspace, onClose, onOpen }: { workspace: any | null; onClose: () => void; onOpen: (id: string, title: string) => void }) {
  const q = useQuery({ queryKey: ["unique", workspace?.workspaceId], queryFn: () => api.get<any[]>("/admin/access/unique", { workspaceId: workspace?.workspaceId }), enabled: !!workspace });
  return (
    <Drawer title={`دسترسی‌های اختصاصی ${workspace?.workspaceName ? `«${workspace.workspaceName}»` : ""}`} open={!!workspace} onClose={onClose} size={860} destroyOnHidden
      extra={<ExportButton path="/admin/access/unique/export" query={{ workspaceId: workspace?.workspaceId }} />}>
      <Table size="small" rowKey="id" loading={q.isLoading} dataSource={q.data ?? []} pagination={{ pageSize: 30 }}
        onRow={(r: any) => ({ onClick: () => onOpen(r.id, r.title ?? ""), style: { cursor: "pointer" } })}
        columns={[
          { title: "مورد", render: (_, r: any) => <><Tag>{SECURABLE_TYPES[r.type] ?? r.type}</Tag>{r.title}</> },
          { title: "والد", dataIndex: "parentTitle" },
          { title: "دسترسی‌ها", dataIndex: "assignments", render: (v) => faNum(v) },
          { title: "مستقیم به کاربر", dataIndex: "userGrants", render: (v) => faNum(v) },
          { title: "ارث‌بران", dataIndex: "inheritedBy", render: (v) => faNum(v) },
        ]} />
    </Drawer>
  );
}

// ------------------------------------------------------------------------------------------ separation of duties
function Sod() {
  const { can } = useAuth();
  const rules = useQuery({ queryKey: ["sod-rules"], queryFn: () => api.get<any[]>("/admin/sod/rules") });
  const violations = useQuery({ queryKey: ["sod-violations"], queryFn: () => api.get<any[]>("/admin/sod/violations") });
  const refresh = useRefresh();
  const [form] = Form.useForm();
  const after = () => refresh("sod-rules", "sod-violations");
  const side = (p?: Principal) => (p ? { type: p.type, id: p.id } : null);
  return (
    <>
      {can("manage_security") && (
        <Card size="small" title="قاعدهٔ تازه" style={{ marginBottom: 16 }}>
          <Form form={form} layout="vertical" initialValues={{ enforcement: "block" }} onFinish={async (v) => {
            const l = side(v.left), r = side(v.right);
            const ok = await run(() => api.post("/admin/sod/rules", { name: v.name, leftType: l?.type, leftId: l?.id, rightType: r?.type, rightId: r?.id, enforcement: v.enforcement, description: v.description }), "قاعده ثبت شد.", after);
            if (ok) form.resetFields();
          }}>
            <Form.Item name="name" label="نام قاعده" rules={[{ required: true }]}><Input placeholder="ثبت و تأیید پرداخت" /></Form.Item>
            <Space wrap>
              <Form.Item name="left" label="سوی اول (سمت یا گروه)" rules={[{ required: true }]}><PrincipalPicker types={["role", "group"]} /></Form.Item>
              <Form.Item name="right" label="سوی دوم (سمت یا گروه)" rules={[{ required: true }]}><PrincipalPicker types={["role", "group"]} /></Form.Item>
            </Space>
            <Form.Item name="enforcement" label="اجرا">
              <Radio.Group options={[{ value: "block", label: "جلوگیری" }, { value: "warn", label: "فقط هشدار (ثبت در رویدادنگار)" }]} />
            </Form.Item>
            <Form.Item name="description" label="توضیح"><Input /></Form.Item>
            <Button type="primary" htmlType="submit">ثبت قاعده</Button>
          </Form>
        </Card>
      )}
      <Table size="small" rowKey="id" loading={rules.isLoading} dataSource={rules.data ?? []} pagination={false} locale={{ emptyText: "قاعده‌ای تعریف نشده است" }}
        columns={[
          { title: "قاعده", dataIndex: "name" },
          { title: "دو سو", render: (_, r: any) => <>{PRINCIPAL_TYPES[r.leftType]} «{r.leftName}» × {PRINCIPAL_TYPES[r.rightType]} «{r.rightName}»</> },
          { title: "اجرا", dataIndex: "enforcement", render: (e) => (e === "block" ? <Tag color="red">جلوگیری</Tag> : <Tag color="orange">هشدار</Tag>) },
          { title: "", width: 70, render: (_, r: any) => can("manage_security") && <Popconfirm title="قاعده حذف شود؟" onConfirm={() => run(() => api.del(`/admin/sod/rules/${r.id}`), "حذف شد.", after)}><Button size="small" type="link" danger>حذف</Button></Popconfirm> },
        ]} />
      <Space style={{ marginTop: 16, marginBottom: 8, width: "100%", justifyContent: "space-between" }}>
        <Typography.Title level={5} style={{ margin: 0 }}>نقض‌های کنونی</Typography.Title>
        <ExportButton path="/admin/sod/violations/export" />
      </Space>
      {(violations.data ?? []).length === 0 ? (
        <Empty description="کسی هم‌زمان هر دو سوی یک قاعده را ندارد" />
      ) : (
        (violations.data as any[]).map((v) => (
          <Alert key={v.rule.id} type={v.rule.enforcement === "block" ? "error" : "warning"} showIcon style={{ marginBottom: 8 }}
            title={`«${v.rule.name}»: ${(v.users as any[]).map((u) => u.displayName).join("، ")}`} />
        ))
      )}
    </>
  );
}

// ------------------------------------------------------------------------------------------ delegations
function AdminDelegations() {
  const { can } = useAuth();
  const [active, setActive] = useState(true);
  const q = useQuery({ queryKey: ["admin-delegations", active], queryFn: () => api.get<any[]>("/admin/delegations", { active }) });
  const refresh = useRefresh();
  return (
    <>
      {can("manage_users") && (
        <Card size="small" title="جانشینی به نمایندگی از دیگری" style={{ marginBottom: 16 }}>
          <DelegationForm admin onSaved={() => refresh("admin-delegations")} />
        </Card>
      )}
      <Checkbox checked={active} onChange={(e) => setActive(e.target.checked)} style={{ marginBottom: 8 }}>فقط جاری و آینده</Checkbox>
      <DelegationList rows={q.data ?? []} loading={q.isLoading}
        onRevoke={can("manage_users") ? (id) => run(() => api.del(`/admin/delegations/${id}`), "لغو شد.", () => refresh("admin-delegations")) : undefined} />
    </>
  );
}
