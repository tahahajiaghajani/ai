import { useState } from "react";
import {
  Alert, Button, Card, Checkbox, Col, Collapse, Descriptions, Form, Input, InputNumber, Popconfirm, Radio, Row, Select, Space, Table, Tabs, Tag, Typography,
} from "antd";
import { MinusCircleOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useSearchParams } from "react-router";
import { api, type Paged } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { SENSITIVITY } from "@/components/PermissionsPanel";
import { DateInput as JalaliDateInput } from "../components/DateInput";
import { faNum } from "@/lib/persian";
import { ErrorAlert, JsonView, OrgUnitSelect, SecretInput, SettingsForm, When, run, showSecret, useRefresh } from "../shared";

export default function SecurityPage() {
  const { can, canAny } = useAuth();
  const [params, setParams] = useSearchParams();
  const items = [
    ...(can("manage_security") ? [
      { key: "policy", label: "سیاست امنیتی", children: <Policy /> },
      { key: "directory", label: "Active Directory", children: <Directory /> },
    ] : []),
    ...(canAny(["manage_security", "manage_users"]) ? [{ key: "sessions", label: "نشست‌ها", children: <Sessions /> }] : []),
    ...(canAny(["integrations", "manage_security"]) ? [{ key: "tokens", label: "توکن‌های API", children: <Tokens /> }] : []),
  ];
  const tab = params.get("tab") ?? items[0]?.key;
  return (
    <div className="page">
      <PageHeader title="امنیت و ورود" />
      <Tabs activeKey={tab} onChange={(k) => setParams({ tab: k }, { replace: true })} destroyOnHidden items={items} />
    </div>
  );
}

// ------------------------------------------------------------------------------------------ policy
function Policy() {
  return (
    <>
      <SettingsForm section="security" title="گذرواژه، قفل حساب و نشست"
        transformIn={(v) => ({ ...v, ipAllowList: (v.ipAllowList ?? []).join("\n") })}
        transformOut={(v) => ({ ...v, ipAllowList: String(v.ipAllowList ?? "").split(/[\s,،]+/).map((s: string) => s.trim()).filter(Boolean) })}>
        <Row gutter={16}>
          <Col xs={24} md={8}><Form.Item name="passwordMinLength" label="کمترین طول گذرواژه"><InputNumber min={8} max={64} /></Form.Item></Col>
          <Col xs={24} md={16}>
            <Form.Item label="گذرواژه باید داشته باشد">
              <Space wrap>
                <Form.Item name="passwordRequireDigit" valuePropName="checked" noStyle><Checkbox>عدد</Checkbox></Form.Item>
                <Form.Item name="passwordRequireUpper" valuePropName="checked" noStyle><Checkbox>حرف بزرگ لاتین</Checkbox></Form.Item>
                <Form.Item name="passwordRequireSymbol" valuePropName="checked" noStyle><Checkbox>نماد</Checkbox></Form.Item>
              </Space>
            </Form.Item>
          </Col>
          <Col xs={24} md={8}><Form.Item name="passwordMaxAgeDays" label="عمر گذرواژه (روز، ۰ = بی‌پایان)"><InputNumber min={0} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="lockoutThreshold" label="قفل پس از چند تلاش ناموفق"><InputNumber min={0} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="lockoutMinutes" label="مدت قفل (دقیقه)"><InputNumber min={1} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="sessionIdleMinutes" label="پایان نشست پس از بی‌کاری (دقیقه)"><InputNumber min={5} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="sessionMaxHours" label="بیشترین عمر نشست (ساعت)"><InputNumber min={1} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="maxSessionsPerUser" label="نشست هم‌زمان هر نفر"><InputNumber min={1} /></Form.Item></Col>
        </Row>
        <Form.Item name="mfaRequired" label="ورود دومرحله‌ای (TOTP)">
          <Radio.Group options={[{ value: "none", label: "اختیاری" }, { value: "admins", label: "الزامی برای مدیران سامانه" }, { value: "all", label: "الزامی برای همه" }]} />
        </Form.Item>
        <Form.Item name="allowLocalLogin" valuePropName="checked" extra="با خاموش کردن، فقط حساب‌های دامنه و مدیران سامانه (برای اضطرار) وارد می‌شوند.">
          <Checkbox>ورود با حساب محلی مجاز است</Checkbox>
        </Form.Item>
        <Form.Item name="separationOfDuties" valuePropName="checked" extra="مدیر سامانه ساختار و امنیت را مدیریت می‌کند ولی داده‌های کسب‌وکار را فقط با دسترسی صریح می‌بیند.">
          <Checkbox>تفکیک وظایف مدیران سامانه</Checkbox>
        </Form.Item>
        <Form.Item name="makerChecker" valuePropName="checked" extra="آغازکنندهٔ پرونده نمی‌تواند همان پرونده را تأیید کند (اصل چهار چشم).">
          <Checkbox>کنترل دوگانه در فرایندها</Checkbox>
        </Form.Item>
        <Form.Item name="ipAllowList" label="نشانی‌های مجاز برای ورود (هر سطر یک IP یا CIDR؛ خالی = همه)">
          <Input.TextArea rows={3} className="ltr" placeholder={"10.0.0.0/8\n192.168.10.25"} />
        </Form.Item>
      </SettingsForm>
      <SettingsForm section="identity" title="درخواست دسترسی و توکن‌ها">
        <Form.Item name="accessRequestsEnabled" valuePropName="checked"><Checkbox>کاربران می‌توانند برای موارد درخواست دسترسی دهند</Checkbox></Form.Item>
        <Form.Item name="accessRequestsManagerFirst" valuePropName="checked" extra="بدون مدیر، درخواست مستقیم به مدیران دسترسی مورد می‌رود.">
          <Checkbox>نخست مدیر درخواست‌کننده تأیید کند</Checkbox>
        </Form.Item>
        <Form.Item name="accessRequestExpiryDays" label="مهلت تصمیم دربارهٔ درخواست (روز، ۰ = بی‌پایان)"><InputNumber min={0} max={3650} /></Form.Item>
        <Space wrap>
          <Form.Item name="apiTokenDefaultDays" label="عمر پیش‌فرض توکن API (روز)"><InputNumber min={1} /></Form.Item>
          <Form.Item name="apiTokenMaxDays" label="بیشترین عمر توکن (روز، ۰ = بی‌پایان مجاز)"><InputNumber min={0} /></Form.Item>
        </Space>
      </SettingsForm>
      <SharingPolicy />
    </>
  );
}

/** Who may share items (SharePoint «Share») and with whom, for how long, and which classifications are never shared. */
function SharingPolicy() {
  const { can } = useAuth();
  const groups = useQuery({
    queryKey: ["admin-groups-options-all"],
    queryFn: () => api.get<Paged<any>>("/admin/groups", { pageSize: 500 }),
    enabled: can("manage_groups"),
  });
  return (
    <SettingsForm section="sharing" title="اشتراک‌گذاری موارد">
      <Form.Item name="enabled" valuePropName="checked">
        <Checkbox>دارندگان دسترسی «اشتراک‌گذاری» موارد (رکورد، سند، پوشه، پرونده) را به اشتراک می‌گذارند</Checkbox>
      </Form.Item>
      <Form.Item name="sharersGroupId" label="فقط اعضای این گروه (خالی = همهٔ دارندگان)">
        <Select allowClear showSearch optionFilterProp="label" loading={groups.isLoading} style={{ maxWidth: 360 }}
          options={(groups.data?.items ?? []).map((g: any) => ({ value: g.id, label: g.name }))} />
      </Form.Item>
      <Form.Item name="allowEveryone" valuePropName="checked"><Checkbox>اشتراک با «همه» مجاز است</Checkbox></Form.Item>
      <Space wrap>
        <Form.Item name="maxGroupSize" label="بزرگ‌ترین گروه، واحد یا سمت (نفر؛ ۰ = فقط افراد)"><InputNumber min={0} /></Form.Item>
        <Form.Item name="defaultDays" label="مدت پیش‌فرض اشتراک (روز؛ ۰ = بی‌پایان)"><InputNumber min={0} /></Form.Item>
        <Form.Item name="maxDays" label="بیشترین مدت اشتراک (روز؛ ۰ = بی‌سقف)"><InputNumber min={0} /></Form.Item>
      </Space>
      <Form.Item name="blockedSensitivities" label="طبقه‌بندی‌هایی که به اشتراک گذاشته نمی‌شوند (مورد یا یکی از والدهایش)">
        <Checkbox.Group options={Object.entries(SENSITIVITY).map(([value, label]) => ({ value, label }))} />
      </Form.Item>
    </SettingsForm>
  );
}

// ------------------------------------------------------------------------------------------ directory
function Directory() {
  const status = useQuery({ queryKey: ["directory-status"], queryFn: () => api.get<any>("/admin/directory/status") });
  const runs = useQuery({ queryKey: ["directory-runs"], queryFn: () => api.get<any[]>("/admin/directory/runs") });
  const groups = useQuery({ queryKey: ["admin-groups-options-local"], queryFn: () => api.get<Paged<any>>("/admin/groups", { kind: "local", pageSize: 500 }) });
  const refresh = useRefresh();
  const [form] = Form.useForm();
  const [testUser, setTestUser] = useState("");
  const [test, setTest] = useState<any>(null);
  const [testing, setTesting] = useState(false);
  const s = status.data;
  const runTest = async () => {
    setTesting(true);
    const settings = { ...form.getFieldsValue(true) };
    setTest(await run(() => api.post("/admin/directory/test", { settings, username: testUser || null })));
    setTesting(false);
  };
  return (
    <>
      {s && (
        <Card size="small" style={{ marginBottom: 16 }}>
          <Space wrap size="large">
            <span>وضعیت: {s.enabled ? <Tag color="green">فعال</Tag> : <Tag>خاموش</Tag>}</span>
            <span>کاربران دامنه: {faNum(s.activeUsers)} فعال از {faNum(s.users)}</span>
            <span>گروه‌های دامنه: {faNum(s.groups)}</span>
            <span>آخرین همگام‌سازی: {s.lastRun ? <><Tag color={s.lastRun.status === "ok" ? "green" : s.lastRun.status === "failed" ? "red" : "blue"}>{s.lastRun.status}</Tag><When value={s.lastRun.startedAt} /></> : "—"}</span>
            <Button disabled={!s.enabled} onClick={() => run(() => api.post("/admin/directory/sync"), "همگام‌سازی در صف قرار گرفت.", () => setTimeout(() => refresh("directory-status", "directory-runs"), 3000))}>همگام‌سازی اکنون</Button>
          </Space>
        </Card>
      )}
      <Row gutter={16}>
        <Col xs={24} xl={15}>
          <SettingsForm section="directory" title="اتصال و نگاشت" form={form} onSaved={() => refresh("directory-status")}>
            <DirectoryFields groups={groups.data?.items ?? []} />
          </SettingsForm>
        </Col>
        <Col xs={24} xl={9}>
          <Card size="small" title="آزمون اتصال (با تنظیمات همین فرم)" style={{ marginBottom: 16 }}>
            <Space.Compact style={{ width: "100%", marginBottom: 8 }}>
              <Input className="ltr" placeholder="نام کاربری نمونه (اختیاری)" value={testUser} onChange={(e) => setTestUser(e.target.value)} />
              <Button type="primary" loading={testing} onClick={runTest}>آزمون</Button>
            </Space.Compact>
            {test && (
              <>
                {(test.warnings as string[]).map((w, i) => <Alert key={i} type="warning" showIcon title={w} style={{ marginBottom: 6 }} />)}
                {(test.steps as any[]).map((st, i) => (
                  <div key={i} style={{ marginBottom: 4 }}>
                    <Tag color={st.ok ? "green" : "red"}>{st.ok ? "موفق" : "ناموفق"}</Tag>{st.name} <span className="muted">({faNum(st.ms)} ms)</span>
                    {st.message && <div className="muted" style={{ fontSize: 12 }}>{st.message}</div>}
                  </div>
                ))}
                {test.person && (
                  <Descriptions size="small" column={1} style={{ marginTop: 8 }} title="کاربر نمونه" items={[
                    { key: "u", label: "نام کاربری", children: test.person.username },
                    { key: "n", label: "نام", children: test.person.displayName },
                    { key: "m", label: "ایمیل", children: test.person.email ?? "—" },
                    { key: "t", label: "عنوان", children: test.person.title ?? "—" },
                    { key: "d", label: "اداره", children: test.person.department ?? "—" },
                    { key: "g", label: "عضو گروه‌ها", children: (test.person.memberOf as string[]).join("، ") || "—" },
                  ]} />
                )}
                {(test.users as any[]).length > 0 && (
                  <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
                    نمونهٔ کاربران: {(test.users as any[]).map((u) => u.displayName ?? u.username).join("، ")}
                  </Typography.Paragraph>
                )}
              </>
            )}
          </Card>
          <Card size="small" title="تاریخچهٔ همگام‌سازی">
            <Table size="small" rowKey="id" dataSource={runs.data ?? []} pagination={{ pageSize: 8, hideOnSinglePage: true }}
              expandable={{ expandedRowRender: (r: any) => (r.error ? <Alert type="error" title={r.error} /> : <JsonView value={r.stats} />) }}
              columns={[
                { title: "زمان", render: (_, r: any) => <When value={r.startedAt} /> },
                { title: "نوع", dataIndex: "trigger", render: (t) => (t === "manual" ? "دستی" : "زمان‌بندی") },
                { title: "نتیجه", dataIndex: "status", render: (st) => <Tag color={st === "ok" ? "green" : st === "failed" ? "red" : "blue"}>{st}</Tag> },
              ]} />
          </Card>
        </Col>
      </Row>
    </>
  );
}

function DirectoryFields({ groups }: { groups: any[] }) {
  return (
    <>
      <Form.Item name="enabled" valuePropName="checked"><Checkbox>ورود با حساب‌های Active Directory / LDAP</Checkbox></Form.Item>
      <Row gutter={12}>
        <Col xs={24} md={12}><Form.Item name="host" label="سرور (نام یا IP)"><Input className="ltr" placeholder="dc1.bank.local" /></Form.Item></Col>
        <Col xs={12} md={5}><Form.Item name="port" label="درگاه"><InputNumber min={1} max={65535} className="ltr" /></Form.Item></Col>
        <Col xs={12} md={7}>
          <Form.Item name="security" label="رمزنگاری">
            <Select options={[{ value: "ldaps", label: "LDAPS (636)" }, { value: "starttls", label: "StartTLS" }, { value: "none", label: "بدون رمزنگاری" }]} />
          </Form.Item>
        </Col>
      </Row>
      <Form.Item name="validateCertificate" valuePropName="checked"><Checkbox>بررسی گواهی سرور</Checkbox></Form.Item>
      <Row gutter={12}>
        <Col xs={24} md={14}><Form.Item name="bindDn" label="حساب سرویس (DN، UPN یا DOMAIN\user)"><Input className="ltr" placeholder="CN=svc-raval,OU=Service,DC=bank,DC=local" /></Form.Item></Col>
        <Col xs={24} md={10}><Form.Item name="bindPassword" label="گذرواژهٔ حساب سرویس"><SecretInput /></Form.Item></Col>
      </Row>
      <Form.Item name="baseDn" label="مسیر پایهٔ جستجو (Base DN)"><Input className="ltr" placeholder="DC=bank,DC=local" /></Form.Item>
      <Row gutter={12}>
        <Col xs={24} md={12}><Form.Item name="userBaseDn" label="مسیر کاربران (اختیاری)"><Input className="ltr" /></Form.Item></Col>
        <Col xs={24} md={12}><Form.Item name="groupBaseDn" label="مسیر گروه‌ها (اختیاری)"><Input className="ltr" /></Form.Item></Col>
        <Col xs={24} md={12}><Form.Item name="userFilter" label="فیلتر کاربران"><Input className="ltr" /></Form.Item></Col>
        <Col xs={24} md={12}><Form.Item name="groupFilter" label="فیلتر گروه‌ها"><Input className="ltr" /></Form.Item></Col>
        <Col xs={12} md={6}><Form.Item name="domain" label="دامنهٔ NetBIOS"><Input className="ltr" placeholder="BANK" /></Form.Item></Col>
        <Col xs={12} md={6}><Form.Item name="upnSuffix" label="پسوند UPN"><Input className="ltr" placeholder="bank.local" /></Form.Item></Col>
        <Col xs={24} md={12}><Form.Item name="timeoutSeconds" label="مهلت پاسخ (ثانیه)"><InputNumber min={3} max={120} /></Form.Item></Col>
      </Row>
      <Collapse size="small" style={{ marginBottom: 16 }} items={[{
        key: "map",
        label: "نگاشت ویژگی‌ها",
        children: (
          <Row gutter={12}>
            {[
              ["username", "نام کاربری"], ["displayName", "نام نمایشی"], ["email", "ایمیل"], ["mobile", "موبایل"], ["title", "عنوان شغلی"],
              ["department", "اداره"], ["manager", "مدیر"], ["employeeId", "شماره پرسنلی"], ["nationalCode", "کد ملی"], ["uniqueId", "شناسهٔ یکتا"],
              ["memberOf", "عضویت در گروه‌ها"], ["groupName", "نام گروه"], ["groupMember", "اعضای گروه"],
            ].map(([k, l]) => (
              <Col key={k} xs={12} md={8}><Form.Item name={["attributes", k]} label={l}><Input className="ltr" /></Form.Item></Col>
            ))}
          </Row>
        ),
      }]} />
      <Typography.Title level={5}>گروه‌ها و واحدها</Typography.Title>
      <Form.Item name="importGroups" valuePropName="checked" extra="گروه‌های دامنه با اعضا و تودرتویی‌شان، فقط‌خواندنی، در روال ساخته می‌شوند.">
        <Checkbox>وارد کردن گروه‌های دامنه</Checkbox>
      </Form.Item>
      <Form.List name="groupMappings">
        {(fields, { add, remove }) => (
          <Card size="small" title="نگاشت گروه دامنه به گروه روال" style={{ marginBottom: 16 }}
            extra={<Button size="small" icon={<PlusOutlined />} onClick={() => add({ directoryGroup: "" })}>نگاشت</Button>}>
            {fields.length === 0 && <span className="muted">نگاشتی تعریف نشده است.</span>}
            {fields.map((f) => (
              <Space key={f.key} align="baseline" wrap>
                <Form.Item name={[f.name, "directoryGroup"]} rules={[{ required: true, message: "نام یا DN" }]}><Input className="ltr" placeholder="Loan Officers یا CN=…" style={{ width: 260 }} /></Form.Item>
                <span>←</span>
                <Form.Item name={[f.name, "groupId"]} rules={[{ required: true, message: "گروه" }]}>
                  <Select showSearch optionFilterProp="label" placeholder="گروه محلی روال" style={{ width: 240 }} options={groups.map((g) => ({ value: g.id, label: g.name }))} />
                </Form.Item>
                <MinusCircleOutlined onClick={() => remove(f.name)} />
              </Space>
            ))}
          </Card>
        )}
      </Form.List>
      <Form.Item name="mapDepartments" valuePropName="checked" extra="اداره (department) واحد سازمانی را تعیین می‌کند: نگاشت صریح، وگرنه واحدی با همان نام یا کد.">
        <Checkbox>تعیین واحد سازمانی از روی اداره</Checkbox>
      </Form.Item>
      <Form.List name="unitMappings">
        {(fields, { add, remove }) => (
          <Card size="small" title="نگاشت اداره به واحد" style={{ marginBottom: 16 }} extra={<Button size="small" icon={<PlusOutlined />} onClick={() => add({ department: "" })}>نگاشت</Button>}>
            {fields.length === 0 && <span className="muted">نگاشتی تعریف نشده است.</span>}
            {fields.map((f) => (
              <Space key={f.key} align="baseline" wrap>
                <Form.Item name={[f.name, "department"]} rules={[{ required: true }]}><Input placeholder="نام اداره در دامنه" style={{ width: 220 }} /></Form.Item>
                <span>←</span>
                <Form.Item name={[f.name, "orgUnitId"]} rules={[{ required: true }]}><OrgUnitSelect allowClear={false} /></Form.Item>
                <MinusCircleOutlined onClick={() => remove(f.name)} />
              </Space>
            ))}
          </Card>
        )}
      </Form.List>
      <Form.Item name="defaultUnitId" label="واحد پیش‌فرض (اداره‌های بی‌نگاشت)"><OrgUnitSelect /></Form.Item>
      <Typography.Title level={5}>همگام‌سازی و ورود</Typography.Title>
      <Form.Item name="createUsersOnLogin" valuePropName="checked"><Checkbox>ساخت حساب در نخستین ورود</Checkbox></Form.Item>
      <Space wrap align="baseline">
        <Form.Item name="syncEnabled" valuePropName="checked"><Checkbox>همگام‌سازی زمان‌بندی‌شده هر</Checkbox></Form.Item>
        <Form.Item name="syncIntervalMinutes"><InputNumber min={15} addonAfter="دقیقه" /></Form.Item>
      </Space>
      <Form.Item name="disableMissingUsers" valuePropName="checked"><Checkbox>غیرفعال‌سازی حساب‌هایی که در دامنه نیستند یا غیرفعال شده‌اند</Checkbox></Form.Item>
      <Form.Item name="ssoEnabled" valuePropName="checked" extra="مرورگرهای عضو دامنه با Kerberos/NTLM بدون گذرواژه وارد می‌شوند.">
        <Checkbox>ورود یکپارچهٔ ویندوز (SSO)</Checkbox>
      </Form.Item>
    </>
  );
}

// ------------------------------------------------------------------------------------------ sessions
function Sessions() {
  const { me } = useAuth();
  const [q, setQ] = useState("");
  const [page, setPage] = useState(1);
  const list = useQuery({ queryKey: ["admin-sessions", q, page], queryFn: () => api.get<Paged<any>>("/admin/sessions", { q, page, pageSize: 50 }), refetchInterval: 30_000 });
  const refresh = useRefresh();
  return (
    <>
      <Input.Search allowClear placeholder="نام، نام کاربری یا نشانی" style={{ width: 300, marginBottom: 12 }} onSearch={(v) => { setQ(v); setPage(1); }} />
      <ErrorAlert error={list.error} />
      <Table size="small" rowKey="id" loading={list.isLoading} dataSource={list.data?.items ?? []}
        pagination={{ current: page, pageSize: 50, total: list.data?.total ?? 0, onChange: setPage, showSizeChanger: false }}
        columns={[
          { title: "کاربر", render: (_, s: any) => <>{s.displayName}{s.isSystemAdmin && <Tag color="magenta" style={{ marginInlineStart: 6 }}>مدیر</Tag>}<div className="muted ltr" style={{ fontSize: 12 }}>{s.username}</div></> },
          { title: "آغاز", render: (_, s: any) => <When value={s.createdAt} /> },
          { title: "آخرین فعالیت", render: (_, s: any) => <When value={s.lastSeenAt} /> },
          { title: "نشانی", dataIndex: "ip", render: (v) => <span className="ltr">{v}</span> },
          { title: "مرورگر", dataIndex: "userAgent", ellipsis: true, responsive: ["xl"] },
          // a system administrator's sessions are only a system administrator's to end (the server refuses anyone else)
          { title: "", width: 120, render: (_, s: any) => s.current ? <Tag color="blue">همین نشست</Tag> : s.isSystemAdmin && !me.user.isSystemAdmin ? null : (
            <Popconfirm title="این نشست بسته شود؟" onConfirm={() => run(() => api.del(`/admin/sessions/${s.id}`), "نشست بسته شد.", () => refresh("admin-sessions"))}>
              <Button size="small" danger>بستن</Button>
            </Popconfirm>
          ) },
        ]} />
    </>
  );
}

// ------------------------------------------------------------------------------------------ API tokens
export function TokenForm({ admin, onCreated }: { admin?: boolean; onCreated: () => void }) {
  const [form] = Form.useForm();
  const scopes = useQuery({ queryKey: ["token-scopes"], queryFn: () => api.get<any[]>("/admin/api-tokens/scopes") });
  const submit = async (v: any) => {
    const r = await run(() => api.post<{ token: string }>(admin ? "/admin/api-tokens" : "/me/api-tokens", {
      name: v.name, description: v.description, scopes: v.scopes ?? [], expiresAt: v.expiresAt ?? null, userId: admin ? (v.user as Principal | undefined)?.id : undefined,
    }));
    if (r) {
      showSecret("توکن API ساخته شد", r.token, "این توکن را در سامانهٔ مقصد در سرآیند Authorization: Bearer قرار دهید.");
      form.resetFields();
      onCreated();
    }
  };
  return (
    <Form form={form} layout="vertical" onFinish={submit} style={{ maxWidth: 640 }}>
      {admin && <Form.Item name="user" label="حساب سرویس" extra="توکن برای دیگران فقط روی «حساب سرویس» ساخته می‌شود؛ خالی = برای خودتان."><PrincipalPicker types={["user"]} /></Form.Item>}
      <Form.Item name="name" label="نام" rules={[{ required: true }]}><Input placeholder="همگام‌سازی منابع انسانی" /></Form.Item>
      <Form.Item name="scopes" label="دامنه‌ها (خالی = همهٔ دسترسی‌های صاحب توکن)">
        <Select mode="multiple" options={(scopes.data ?? []).map((s) => ({ value: s.code, label: `${s.name} — ${s.description}` }))} />
      </Form.Item>
      <Form.Item name="expiresAt" label="انقضا (خالی = عمر پیش‌فرض)"><JalaliDateInput /></Form.Item>
      <Form.Item name="description" label="توضیح"><Input /></Form.Item>
      <Button type="primary" htmlType="submit">ساخت توکن</Button>
    </Form>
  );
}

export function TokensTable({ rows, loading, onRevoke }: { rows: any[]; loading?: boolean; onRevoke: (id: string) => void }) {
  const STATE: Record<string, { label: string; color: string }> = { active: { label: "فعال", color: "green" }, expired: { label: "منقضی", color: "orange" }, revoked: { label: "باطل", color: "red" } };
  return (
    <Table size="small" rowKey="id" loading={loading} dataSource={rows} pagination={{ pageSize: 20, hideOnSinglePage: true }} locale={{ emptyText: "توکنی نیست" }}
      columns={[
        { title: "نام", render: (_, t: any) => <>{t.name}{t.description && <div className="muted" style={{ fontSize: 12 }}>{t.description}</div>}</> },
        { title: "صاحب", render: (_, t: any) => <>{t.userName}{t.isService && <Tag color="cyan" style={{ marginInlineStart: 6 }}>سرویس</Tag>}</> },
        { title: "دامنه", render: (_, t: any) => ((t.scopes as string[]).length ? (t.scopes as string[]).map((s) => <Tag key={s}>{s}</Tag>) : <Tag color="orange">همه</Tag>) },
        { title: "انقضا", render: (_, t: any) => (t.expiresAt ? <When value={t.expiresAt} time={false} /> : "بی‌پایان") },
        { title: "آخرین استفاده", render: (_, t: any) => <When value={t.lastUsedAt} /> },
        { title: "وضعیت", render: (_, t: any) => <Tag color={STATE[t.state]?.color}>{STATE[t.state]?.label}</Tag> },
        { title: "", width: 90, render: (_, t: any) => t.state === "active" && (
          <Popconfirm title="توکن باطل شود؟ سامانه‌هایی که از آن استفاده می‌کنند قطع می‌شوند." onConfirm={() => onRevoke(t.id)}>
            <Button size="small" danger>ابطال</Button>
          </Popconfirm>
        ) },
      ]} />
  );
}

function Tokens() {
  const { can } = useAuth();
  const list = useQuery({ queryKey: ["admin-tokens"], queryFn: () => api.get<any[]>("/admin/api-tokens") });
  const refresh = useRefresh();
  return (
    <>
      {can("integrations") && (
        <Card size="small" title="توکن تازه" style={{ marginBottom: 16 }}>
          <TokenForm admin onCreated={() => refresh("admin-tokens")} />
        </Card>
      )}
      <TokensTable rows={list.data ?? []} loading={list.isLoading} onRevoke={(id) => run(() => api.del(`/admin/api-tokens/${id}`), "توکن باطل شد.", () => refresh("admin-tokens"))} />
    </>
  );
}

