import { useEffect, useState } from "react";
import {
  Alert, Button, Checkbox, Descriptions, Drawer, Dropdown, Empty, Form, Input, Modal, Popconfirm, Radio, Result, Select, Space, Spin, Steps,
  Table, Tabs, Tag, Typography, Upload, message, theme,
} from "antd";
import { DownloadOutlined, ImportOutlined, PlusOutlined, UploadOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useSearchParams } from "react-router";
import { api, errorMessage, type Paged } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { validMobile, validNationalCode } from "@/lib/validators";
import { faNum } from "@/lib/persian";
import { AccessReport } from "../components/AccessReport";
import { AttributesEditor } from "../components/AttributesEditor";
import { canActOn } from "../containment";
import { importCommitParams, importFileProblem, usersExportUrl } from "../usersExport";
import { ErrorAlert, GROUP_KINDS, GROUP_KIND_COLORS, Ltr, OrgUnitSelect, UserStatusTags, When, run, showSecret, useRefresh } from "../shared";

const STATUS_FILTERS = [
  { value: "", label: "همه" },
  { value: "active", label: "فعال" },
  { value: "disabled", label: "غیرفعال" },
  { value: "locked", label: "قفل‌شده" },
  { value: "admin", label: "مدیران سامانه" },
  { value: "mfa", label: "با ورود دومرحله‌ای" },
];

export default function UsersPage() {
  const { can } = useAuth();
  const [params, setParams] = useSearchParams();
  const [q, setQ] = useState("");
  const [status, setStatus] = useState(params.get("status") ?? "");
  const [source, setSource] = useState("");
  const [unit, setUnit] = useState<string | null>(null);
  const [subtree, setSubtree] = useState(true);
  const [page, setPage] = useState(1);
  const [creating, setCreating] = useState(false);
  const [importing, setImporting] = useState(false);
  const selected = params.get("user");
  const list = useQuery({
    queryKey: ["admin-users", q, status, source, unit, subtree, page],
    queryFn: () => api.get<Paged<any>>("/admin/users", { q, status, source, orgUnitId: unit, subtree, page, pageSize: 50 }),
  });
  const open = (id: string | null) => {
    const p = new URLSearchParams(params);
    if (id) p.set("user", id);
    else p.delete("user");
    setParams(p, { replace: true });
  };
  const exportUrl = (format: "xlsx" | "csv") => usersExportUrl(format, { q, status, unit, subtree });

  return (
    <div className="page">
      <PageHeader
        title="کاربران"
        actions={can("manage_users") && (
          <>
            <Button type="primary" icon={<PlusOutlined />} onClick={() => setCreating(true)}>کاربر جدید</Button>
            <Dropdown
              menu={{
                items: [
                  { key: "import", icon: <ImportOutlined />, label: "ورود از اکسل یا CSV", onClick: () => setImporting(true) },
                  { key: "xlsx", icon: <DownloadOutlined />, label: "خروجی اکسل", onClick: () => (location.href = exportUrl("xlsx")) },
                  { key: "csv", icon: <DownloadOutlined />, label: "خروجی CSV", onClick: () => (location.href = exportUrl("csv")) },
                ],
              }}
            >
              <Button>ورود و خروجی</Button>
            </Dropdown>
          </>
        )}
      />
      <Space wrap style={{ marginBottom: 12 }}>
        <Input.Search allowClear placeholder="نام، نام کاربری، کد ملی، شماره پرسنلی…" style={{ width: 300 }} onSearch={(v) => { setQ(v); setPage(1); }} />
        <Select value={status} onChange={(v) => { setStatus(v); setPage(1); }} options={STATUS_FILTERS} style={{ width: 170 }} />
        <Select value={source} onChange={(v) => { setSource(v); setPage(1); }} style={{ width: 150 }}
          options={[{ value: "", label: "همهٔ منابع" }, { value: "local", label: "حساب محلی" }, { value: "ldap", label: "Active Directory" }]} />
        <OrgUnitSelect value={unit} onChange={(v) => { setUnit(v); setPage(1); }} />
        {unit && <Checkbox checked={subtree} onChange={(e) => setSubtree(e.target.checked)}>با زیرواحدها</Checkbox>}
      </Space>
      <ErrorAlert error={list.error} />
      <Table
        size="small"
        rowKey="id"
        loading={list.isLoading}
        dataSource={list.data?.items ?? []}
        onRow={(r: any) => ({ onClick: () => open(r.id), style: { cursor: "pointer" } })}
        pagination={{ current: page, pageSize: 50, total: list.data?.total ?? 0, onChange: setPage, showTotal: (t) => `${faNum(t)} کاربر`, showSizeChanger: false }}
        columns={[
          { title: "نام", render: (_, u: any) => <Space orientation="vertical" size={0}><span>{u.displayName}</span><Typography.Text type="secondary" className="ltr" style={{ fontSize: 12 }}>{u.username}</Typography.Text></Space> },
          { title: "واحد", dataIndex: "orgUnitName", render: (v) => v ?? <span className="muted">—</span> },
          { title: "سمت", dataIndex: "title", responsive: ["lg"] },
          { title: "وضعیت", render: (_, u: any) => <UserStatusTags u={u} /> },
          { title: "آخرین ورود", render: (_, u: any) => <When value={u.lastLoginAt} />, responsive: ["md"] },
        ]}
      />
      {selected && <UserDrawer id={selected} onClose={() => open(null)} />}
      <CreateUser open={creating} onClose={() => setCreating(false)} onCreated={(id) => { setCreating(false); open(id); }} />
      <ImportUsers open={importing} onClose={() => setImporting(false)} />
    </div>
  );
}

// ------------------------------------------------------------------------------------------ create
function profileRules() {
  return {
    username: [{ required: true, message: "نام کاربری لازم است" }, { pattern: /^[A-Za-z0-9][A-Za-z0-9._@-]{1,63}$/, message: "حرف و عدد لاتین و . _ - @" }],
    displayName: [{ required: true, message: "نام نمایشی لازم است" }],
    email: [{ type: "email" as const, message: "ایمیل درست نیست" }],
    mobile: [{ validator: (_: unknown, v: string) => (!v || validMobile(v) ? Promise.resolve() : Promise.reject("شمارهٔ همراه درست نیست")) }],
    nationalCode: [{ validator: (_: unknown, v: string) => (!v || validNationalCode(v) ? Promise.resolve() : Promise.reject("کد ملی معتبر نیست")) }],
  };
}

function ProfileFields({ editing, source }: { editing?: boolean; source?: string }) {
  const { me } = useAuth();
  const rules = profileRules();
  return (
    <>
      <Space wrap style={{ width: "100%" }} styles={{ item: { minWidth: 240, flex: 1 } }}>
        <Form.Item name="username" label="نام کاربری" rules={rules.username}><Input className="ltr" disabled={editing && source === "ldap"} /></Form.Item>
        <Form.Item name="displayName" label="نام و نام خانوادگی" rules={rules.displayName}><Input /></Form.Item>
      </Space>
      <Space wrap style={{ width: "100%" }} styles={{ item: { minWidth: 240, flex: 1 } }}>
        <Form.Item name="email" label="ایمیل" rules={rules.email}><Input className="ltr" /></Form.Item>
        <Form.Item name="mobile" label="شمارهٔ همراه" rules={rules.mobile}><Input className="ltr" placeholder="09121234567" /></Form.Item>
      </Space>
      <Space wrap style={{ width: "100%" }} styles={{ item: { minWidth: 240, flex: 1 } }}>
        <Form.Item name="nationalCode" label="کد ملی" rules={rules.nationalCode}><Input className="ltr" maxLength={10} /></Form.Item>
        <Form.Item name="employeeNo" label="شمارهٔ پرسنلی"><Input className="ltr" /></Form.Item>
      </Space>
      <Form.Item name="title" label="عنوان شغلی"><Input /></Form.Item>
      <Space wrap style={{ width: "100%" }} styles={{ item: { minWidth: 240, flex: 1 } }}>
        <Form.Item name="orgUnitId" label="واحد سازمانی"><OrgUnitSelect /></Form.Item>
        <Form.Item name="manager" label="مدیر مستقیم"><PrincipalPicker types={["user"]} placeholder="جستجوی مدیر" /></Form.Item>
      </Space>
      {me.user.isSystemAdmin && (
        <Form.Item name="isSystemAdmin" valuePropName="checked" extra="مدیر سامانه همهٔ دسترسی‌ها را دارد (با «تفکیک وظایف» فقط مدیریت، بدون داده‌های کسب‌وکار).">
          <Checkbox>مدیر سامانه</Checkbox>
        </Form.Item>
      )}
    </>
  );
}

function toInput(v: any) {
  const { manager, ...rest } = v;
  return { ...rest, managerId: manager?.id ?? null };
}

function CreateUser({ open, onClose, onCreated }: { open: boolean; onClose: () => void; onCreated: (id: string) => void }) {
  const [form] = Form.useForm();
  const [saving, setSaving] = useState(false);
  const kind = Form.useWatch("kind", form) ?? "local";
  const pw = Form.useWatch("passwordMode", form) ?? "generate";
  const refresh = useRefresh();
  const submit = async (v: any) => {
    setSaving(true);
    try {
      const body = { ...toInput(v), source: kind === "ldap" ? "ldap" : "local", isService: kind === "service", password: pw === "set" ? v.password : null, mustChangePassword: v.mustChange ?? true };
      const r = await api.post<{ id: string; temporaryPassword?: string }>("/admin/users", body);
      message.success("کاربر ساخته شد.");
      if (r.temporaryPassword) showSecret("گذرواژهٔ موقت", r.temporaryPassword, "این گذرواژه را به‌صورت امن به کاربر بدهید؛ در نخستین ورود باید آن را تغییر دهد.");
      form.resetFields();
      await refresh("admin-users");
      onCreated(r.id);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <Drawer title="کاربر جدید" open={open} onClose={onClose} size={640} destroyOnHidden
      extra={<Button type="primary" loading={saving} onClick={() => form.submit()}>ساخت</Button>}>
      <Form form={form} layout="vertical" onFinish={submit} initialValues={{ kind: "local", passwordMode: "generate", mustChange: true }}>
        <Form.Item name="kind" label="نوع حساب">
          <Radio.Group options={[
            { value: "local", label: "محلی (گذرواژهٔ روال)" },
            { value: "ldap", label: "Active Directory" },
            { value: "service", label: "حساب سرویس (فقط توکن API)" },
          ]} />
        </Form.Item>
        <ProfileFields />
        {kind === "local" && (
          <>
            <Form.Item name="passwordMode" label="گذرواژه">
              <Radio.Group options={[{ value: "generate", label: "ساخت گذرواژهٔ موقت" }, { value: "set", label: "تعیین گذرواژه" }]} />
            </Form.Item>
            {pw === "set" && (
              <>
                <Form.Item name="password" rules={[{ required: true, message: "گذرواژه را وارد کنید" }]}><Input.Password className="ltr" autoComplete="new-password" /></Form.Item>
                <Form.Item name="mustChange" valuePropName="checked"><Checkbox>تغییر گذرواژه در نخستین ورود</Checkbox></Form.Item>
              </>
            )}
          </>
        )}
      </Form>
    </Drawer>
  );
}

// ------------------------------------------------------------------------------------------ detail
function UserDrawer({ id, onClose }: { id: string; onClose: () => void }) {
  const { can, canAny } = useAuth();
  const q = useQuery({ queryKey: ["admin-user", id], queryFn: () => api.get<any>(`/admin/users/${id}`) });
  const u = q.data;
  return (
    <Drawer open onClose={onClose} size={860} destroyOnHidden
      title={u ? <Space>{u.displayName}<Typography.Text type="secondary" className="ltr">{u.username}</Typography.Text></Space> : "کاربر"}>
      <ErrorAlert error={q.error} />
      {q.isLoading && <Spin />}
      {u && (
        <>
          <div style={{ marginBottom: 12 }}><UserStatusTags u={u} /></div>
          {u.status !== "active" && u.statusReason && <Alert type="warning" showIcon title={`غیرفعال: ${u.statusReason}`} style={{ marginBottom: 12 }} />}
          <Tabs
            destroyOnHidden
            items={[
              { key: "profile", label: "مشخصات", children: <ProfileTab u={u} /> },
              { key: "membership", label: "عضویت‌ها و سمت‌ها", children: <MembershipTab u={u} /> },
              ...(canAny(["manage_users", "manage_security"]) ? [{ key: "attributes", label: "ویژگی‌ها (ABAC)", children: <AttributesTab u={u} /> }] : []),
              ...(canAny(["manage_security", "audit_log"]) ? [{ key: "access", label: "دسترسی‌ها", children: <AccessReport type="user" id={u.id} /> }] : []),
              { key: "security", label: "امنیت حساب", children: <SecurityTab u={u} onDeleted={onClose} /> },
            ]}
          />
          {!can("manage_users") && <Typography.Paragraph type="secondary">برای ویرایش مشخصات، دسترسی «مدیریت کاربران» لازم است.</Typography.Paragraph>}
        </>
      )}
    </Drawer>
  );
}

function ProfileTab({ u }: { u: any }) {
  const { can } = useAuth();
  const [form] = Form.useForm();
  const refresh = useRefresh();
  const [saving, setSaving] = useState(false);
  useEffect(() => {
    form.setFieldsValue({ ...u, manager: u.managerId ? { type: "user", id: u.managerId, name: u.managerName } : null });
  }, [u]);
  const save = async (v: any) => {
    setSaving(true);
    await run(() => api.put(`/admin/users/${u.id}`, { ...toInput(v), attributes: null }), "ذخیره شد.", () => refresh("admin-user", "admin-users"));
    setSaving(false);
  };
  return (
    <>
      <Descriptions size="small" column={{ xs: 1, md: 2 }} style={{ marginBottom: 16 }} items={[
        { key: "src", label: "نوع حساب", children: u.source === "ldap" ? "Active Directory" : u.isService ? "سرویس" : "محلی" },
        { key: "path", label: "مسیر واحد", children: (u.orgUnitPath ?? []).join(" ← ") || "—" },
        { key: "login", label: "آخرین ورود", children: <When value={u.lastLoginAt} /> },
        { key: "pwd", label: "تغییر گذرواژه", children: <When value={u.passwordChangedAt} /> },
        ...(u.directoryDn ? [{ key: "dn", label: "DN", children: <Ltr>{u.directoryDn}</Ltr> }] : []),
        ...(u.lastSyncedAt ? [{ key: "sync", label: "همگام‌سازی", children: <When value={u.lastSyncedAt} /> }] : []),
      ]} />
      <Form form={form} layout="vertical" onFinish={save} disabled={!can("manage_users")}>
        <ProfileFields editing source={u.source} />
        {can("manage_users") && <Button type="primary" htmlType="submit" loading={saving}>ذخیره</Button>}
      </Form>
    </>
  );
}

function MembershipTab({ u }: { u: any }) {
  return (
    <>
      <Typography.Title level={5}>گروه‌ها</Typography.Title>
      <Table size="small" rowKey="id" pagination={false} dataSource={u.groups} locale={{ emptyText: "عضو گروهی نیست" }} columns={[
        { title: "گروه", dataIndex: "name" },
        { title: "نوع", dataIndex: "kind", render: (k) => <Tag color={GROUP_KIND_COLORS[k]}>{GROUP_KINDS[k] ?? k}</Tag> },
        { title: "منبع", dataIndex: "source", render: (s) => (s === "ldap" ? <Tag color="purple">دامنه</Tag> : <Tag>دستی</Tag>) },
        { title: "اعتبار تا", dataIndex: "expiresAt", render: (v) => (v ? <When value={v} time={false} /> : "دائمی") },
      ]} />
      <Typography.Paragraph style={{ marginTop: 12 }}>
        <Typography.Text strong>همهٔ گروه‌های مؤثر (تودرتو و پویا): </Typography.Text>
        {(u.effectiveGroups as any[]).length === 0 ? "—" : (u.effectiveGroups as any[]).map((g) => <Tag key={g.id} color={GROUP_KIND_COLORS[g.kind]}>{g.name}</Tag>)}
      </Typography.Paragraph>
      <Typography.Title level={5}>سمت‌ها</Typography.Title>
      <Table size="small" rowKey="id" pagination={false} dataSource={u.roles} locale={{ emptyText: "سمتی ندارد" }} columns={[
        { title: "سمت", dataIndex: "roleName" },
        { title: "واحد", dataIndex: "orgUnitName", render: (v) => v ?? "بدون واحد" },
        { title: "اعتبار تا", dataIndex: "validTo", render: (v) => (v ? <When value={v} time={false} /> : "دائمی") },
      ]} />
      {(u.reports as any[]).length > 0 && (
        <>
          <Typography.Title level={5} style={{ marginTop: 12 }}>زیردستان مستقیم</Typography.Title>
          <Space wrap>{(u.reports as any[]).map((r) => <Tag key={r.id}>{r.displayName}</Tag>)}</Space>
        </>
      )}
      {(u.delegations as any[]).length > 0 && (
        <>
          <Typography.Title level={5} style={{ marginTop: 12 }}>جانشینی‌های جاری</Typography.Title>
          {(u.delegations as any[]).map((d) => (
            <div key={d.id}>«{d.fromName}» ← «{d.toName}»، <When value={d.validFrom} time={false} /> تا <When value={d.validTo} time={false} /></div>
          ))}
        </>
      )}
    </>
  );
}

function AttributesTab({ u }: { u: any }) {
  const refresh = useRefresh();
  const [value, setValue] = useState<Record<string, unknown>>(u.attributes ?? {});
  return (
    <>
      <Typography.Paragraph type="secondary">
        ویژگی‌ها در شرط‌های دسترسی و گروه‌های پویا با <span className="ltr">user.attributes.&lt;نام&gt;</span> به کار می‌روند؛ عنوان شغلی، شمارهٔ پرسنلی و اداره از مشخصات کاربر می‌آیند.
      </Typography.Paragraph>
      <AttributesEditor value={value} onChange={setValue} readOnlyKeys={["title", "employeeNo", "department"]} />
      <Button type="primary" style={{ marginTop: 12 }} onClick={() => run(() => api.put(`/admin/users/${u.id}/attributes`, { attributes: value }), "ویژگی‌ها ذخیره شد.", () => refresh("admin-user", "attribute-keys"))}>
        ذخیرهٔ ویژگی‌ها
      </Button>
    </>
  );
}

function SecurityTab({ u, onDeleted }: { u: any; onDeleted: () => void }) {
  const { can, canAny, me } = useAuth();
  const refresh = useRefresh();
  const [reason, setReason] = useState("");
  const [pwOpen, setPwOpen] = useState(false);
  const after = () => refresh("admin-user", "admin-users");
  const self = me.user.id === u.id;
  // an account with more global rights than the viewer's is theirs to see, not to act on (the server refuses it)
  const actOn = self || canActOn({ isSystemAdmin: me.user.isSystemAdmin, permissions: me.permissions }, u);
  const reset = actOn && canAny(["reset_passwords", "manage_users"]);
  const local = u.source === "local" && !u.isService;
  return (
    <Space orientation="vertical" style={{ width: "100%" }} size="middle">
      <Descriptions size="small" column={1} items={[
        { key: "s", label: "نشست‌های فعال", children: faNum(u.activeSessions) },
        { key: "t", label: "توکن‌های API فعال", children: faNum(u.apiTokens) },
        { key: "f", label: "تلاش ناموفق", children: faNum(u.failedLogins) },
        { key: "m", label: "ورود دومرحله‌ای", children: u.mfaEnabled ? <Tag color="green">فعال</Tag> : <Tag>غیرفعال</Tag> },
      ]} />
      <Space wrap>
        {reset && local && (
          <Popconfirm title="گذرواژهٔ موقت تازه ساخته و همهٔ نشست‌ها بسته شود؟" onConfirm={async () => {
            const r = await run(() => api.post<any>(`/admin/users/${u.id}/reset-password`, {}), undefined, after);
            if (r?.temporaryPassword) showSecret("گذرواژهٔ موقت", r.temporaryPassword, "در نخستین ورود باید تغییر کند.");
          }}>
            <Button>بازنشانی گذرواژه</Button>
          </Popconfirm>
        )}
        {reset && local && <Button onClick={() => setPwOpen(true)}>تعیین گذرواژه</Button>}
        {reset && u.locked && <Button onClick={() => run(() => api.post(`/admin/users/${u.id}/unlock`), "قفل حساب باز شد.", after)}>باز کردن قفل</Button>}
        {actOn && canAny(["reset_passwords", "manage_security"]) && u.mfaEnabled && (
          <Popconfirm title="ورود دومرحله‌ای بازنشانی شود؟ کاربر در ورود بعدی دوباره آن را راه‌اندازی می‌کند." onConfirm={() => run(() => api.post(`/admin/users/${u.id}/reset-mfa`), "بازنشانی شد.", after)}>
            <Button>بازنشانی ورود دومرحله‌ای</Button>
          </Popconfirm>
        )}
        {actOn && canAny(["manage_users", "manage_security"]) && u.activeSessions > 0 && (
          <Popconfirm title="همهٔ نشست‌های این کاربر بسته شود؟" onConfirm={() => run(() => api.post(`/admin/users/${u.id}/revoke-sessions`), "نشست‌ها بسته شد.", after)}>
            <Button>بستن نشست‌ها</Button>
          </Popconfirm>
        )}
      </Space>
      {can("manage_users") && !self && actOn && (
        <Space wrap>
          {u.status === "active" ? (
            <>
              <Input placeholder="دلیل غیرفعال‌سازی" value={reason} onChange={(e) => setReason(e.target.value)} style={{ width: 240 }} />
              <Popconfirm title="حساب غیرفعال و نشست‌ها بسته شود؟" onConfirm={() => run(() => api.post(`/admin/users/${u.id}/disable`, { reason }), "غیرفعال شد.", after)}>
                <Button danger>غیرفعال‌سازی</Button>
              </Popconfirm>
            </>
          ) : (
            <Button onClick={() => run(() => api.post(`/admin/users/${u.id}/enable`, {}), "فعال شد.", after)}>فعال‌سازی</Button>
          )}
          <Popconfirm title="حساب حذف شود؟ دسترسی‌ها، عضویت‌ها و سمت‌هایش هم حذف می‌شود." okButtonProps={{ danger: true }}
            onConfirm={() => run(() => api.del(`/admin/users/${u.id}`), "حذف شد.", async () => { await refresh("admin-users"); onDeleted(); })}>
            <Button danger type="dashed">حذف حساب</Button>
          </Popconfirm>
        </Space>
      )}
      <SetPassword open={pwOpen} onClose={() => setPwOpen(false)} userId={u.id} />
    </Space>
  );
}

function SetPassword({ open, onClose, userId }: { open: boolean; onClose: () => void; userId: string }) {
  const [form] = Form.useForm();
  return (
    <Modal title="تعیین گذرواژه" open={open} onCancel={onClose} onOk={() => form.submit()} destroyOnHidden okText="ذخیره">
      <Form form={form} layout="vertical" initialValues={{ mustChange: true }}
        onFinish={async (v) => { if (await run(() => api.post(`/admin/users/${userId}/reset-password`, v), "گذرواژه تعیین شد.")) onClose(); }}>
        <Form.Item name="password" label="گذرواژهٔ تازه" rules={[{ required: true }]}><Input.Password className="ltr" autoComplete="new-password" /></Form.Item>
        <Form.Item name="mustChange" valuePropName="checked"><Checkbox>تغییر در نخستین ورود</Checkbox></Form.Item>
      </Form>
    </Modal>
  );
}

// ------------------------------------------------------------------------------------------ import
function ImportUsers({ open, onClose }: { open: boolean; onClose: () => void }) {
  const { token } = theme.useToken();
  const [step, setStep] = useState(0);
  const [file, setFile] = useState<File | null>(null);
  const [mode, setMode] = useState("create");
  const [source, setSource] = useState("local");
  const [generate, setGenerate] = useState(true);
  const [preview, setPreview] = useState<any>(null);
  const [result, setResult] = useState<any>(null);
  const [busy, setBusy] = useState(false);
  const refresh = useRefresh();
  const reset = () => { setStep(0); setFile(null); setPreview(null); setResult(null); };
  const doPreview = async () => {
    if (!file) return;
    setBusy(true);
    const fd = new FormData();
    fd.append("file", file, file.name);
    const r = await run(() => api.post<any>("/admin/users/import/preview", fd, { mode }));
    setBusy(false);
    if (r) { setPreview(r); setStep(1); }
  };
  // the commit sends the file the preview read (the server reads it again within the same limits and applies the rows
  // without errors): the rows as JSON repeat every attribute's name on every row and can be many times the file
  const commit = async () => {
    if (!file) return;
    setBusy(true);
    const fd = new FormData();
    fd.append("file", file, file.name);
    const r = await run(() => api.post<any>("/admin/users/import/file", fd, importCommitParams(mode, source, generate)), undefined, () => refresh("admin-users"));
    setBusy(false);
    if (r) { setResult(r); setStep(2); }
  };
  const downloadPasswords = () => {
    const csv = "﻿username,password\n" + (result.passwords as any[]).map((p) => `${p.username},${p.password}`).join("\n");
    const a = document.createElement("a");
    a.href = URL.createObjectURL(new Blob([csv], { type: "text/csv;charset=utf-8" }));
    a.download = "passwords.csv";
    a.click();
  };
  return (
    <Drawer title="ورود کاربران از فایل" open={open} onClose={() => { reset(); onClose(); }} size={980} destroyOnHidden>
      <Steps current={step} style={{ marginBottom: 16 }} items={[{ title: "انتخاب فایل" }, { title: "پیش‌نمایش و بررسی" }, { title: "نتیجه" }]} />
      {step === 0 && (
        <Space orientation="vertical" style={{ width: "100%" }}>
          <Alert type="info" showIcon title="سطر اول فایل نام ستون‌هاست (فارسی یا انگلیسی): نام کاربری، نام نمایشی، ایمیل، موبایل، کد ملی، شماره پرسنلی، سمت، کد واحد، مدیر مستقیم، گروه‌ها، وضعیت، گذرواژه؛ ستون‌های «ویژگی:نام» ویژگی‌های ABAC هستند."
            action={<Button size="small" href="/api/admin/users/import/template" icon={<DownloadOutlined />}>دریافت نمونه</Button>} />
          <Upload.Dragger accept=".xlsx,.csv" maxCount={1} onRemove={() => setFile(null)}
            beforeUpload={(f) => {
              const problem = importFileProblem(f, faNum);
              if (problem) { message.error(problem); return Upload.LIST_IGNORE; }
              setFile(f);
              return false;
            }}>
            <p><UploadOutlined style={{ fontSize: 28 }} /></p>
            <p>فایل اکسل (.xlsx) یا CSV را اینجا بکشید یا انتخاب کنید</p>
          </Upload.Dragger>
          <Radio.Group value={mode} onChange={(e) => setMode(e.target.value)} options={[{ value: "create", label: "فقط ساخت کاربران تازه" }, { value: "upsert", label: "ساخت و به‌روزرسانی (خانهٔ خالی = بدون تغییر)" }]} />
          <Radio.Group value={source} onChange={(e) => setSource(e.target.value)} options={[{ value: "local", label: "حساب محلی" }, { value: "ldap", label: "حساب Active Directory (بدون گذرواژه)" }]} />
          {source === "local" && <Checkbox checked={generate} onChange={(e) => setGenerate(e.target.checked)}>برای کاربرانی که گذرواژه ندارند گذرواژهٔ موقت ساخته شود</Checkbox>}
          <Button type="primary" disabled={!file} loading={busy} onClick={doPreview}>بررسی فایل</Button>
        </Space>
      )}
      {step === 1 && preview && (
        <>
          <Space wrap style={{ marginBottom: 12 }}>
            <Tag color="green">ساخت: {faNum(preview.summary.create)}</Tag>
            <Tag color="blue">به‌روزرسانی: {faNum(preview.summary.update)}</Tag>
            <Tag color="red">خطا: {faNum(preview.summary.errors)}</Tag>
          </Space>
          <Table size="small" rowKey="row" dataSource={preview.rows} pagination={{ pageSize: 50 }} scroll={{ x: true }}
            onRow={(r: any) => ({ style: r.action === "error" ? { background: token.colorErrorBg } : undefined })}
            columns={[
              { title: "سطر", dataIndex: "row", width: 60 },
              { title: "اقدام", dataIndex: "action", width: 100, render: (a) => (a === "error" ? <Tag color="red">خطا</Tag> : a === "update" ? <Tag color="blue">به‌روزرسانی</Tag> : <Tag color="green">ساخت</Tag>) },
              { title: "نام کاربری", render: (_, r: any) => <Ltr>{r.data.username}</Ltr> },
              { title: "نام", render: (_, r: any) => r.data.displayName },
              { title: "واحد", render: (_, r: any) => r.data.orgUnit },
              { title: "خطا و هشدار", render: (_, r: any) => <>{(r.errors as string[]).map((e, i) => <div key={i} style={{ color: token.colorError }}>{e}</div>)}{(r.warnings as string[]).map((w, i) => <div key={`w${i}`} className="muted">{w}</div>)}</> },
            ]} />
          <Space style={{ marginTop: 12 }}>
            <Button onClick={() => setStep(0)}>بازگشت</Button>
            <Button type="primary" loading={busy} disabled={preview.summary.create + preview.summary.update === 0} onClick={commit}>
              اعمال {faNum(preview.summary.create + preview.summary.update)} سطر بدون خطا
            </Button>
          </Space>
        </>
      )}
      {step === 2 && result && (
        <Result status="success" title={`${faNum(result.created)} کاربر ساخته و ${faNum(result.updated)} کاربر به‌روز شد`}
          subTitle={(result.rejected as any[]).length > 0 ? `${faNum(result.rejected.length)} سطر به دلیل خطا اعمال نشد.` : undefined}
          extra={(result.passwords as any[]).length > 0 ? [
            <Alert key="a" type="warning" showIcon title="گذرواژه‌های موقت فقط همین یک بار نمایش داده می‌شوند." style={{ marginBottom: 8 }} />,
            <Button key="d" icon={<DownloadOutlined />} onClick={downloadPasswords}>دریافت فهرست گذرواژه‌های موقت</Button>,
          ] : undefined} />
      )}
      {step === 2 && !result && <Empty />}
    </Drawer>
  );
}

