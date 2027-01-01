import { useState } from "react";
import {
  Alert, Button, Card, Checkbox, Col, Collapse, Descriptions, Form, Input, InputNumber, Popconfirm, Radio, Row, Select, Space, Table, Tabs, Tag, Typography,
} from "antd";
import { MinusCircleOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useSearchParams } from "react-router";
import { api, type Paged } from "@/app/api";
import { useAuth } from "@/app/auth";
import { isWeb } from "@/app/edition";
import { DEMO_QUERY_KEY } from "@/app/demo/demo";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { SENSITIVITY } from "@/components/PermissionsPanel";
import { DateInput as JalaliDateInput } from "../components/DateInput";
import { network } from "@/lib/conditions";
import { faNum } from "@/lib/persian";
import { ErrorAlert, JsonView, OrgUnitSelect, SecretInput, SettingsForm, When, run, showSecret, useRefresh } from "../shared";

export default function SecurityPage() {
  const { can, canAny } = useAuth();
  const [params, setParams] = useSearchParams();
  const items = [
    ...(can("manage_security") ? [
      { key: "policy", label: "سیاست امنیتی", children: <Policy /> },
      // the web edition does not reach the organisation's own network
      ...(isWeb() ? [] : [{ key: "directory", label: "Active Directory", children: <Directory /> }]),
      { key: "emergency", label: "دسترسی اضطراری", children: <Emergency /> },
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
        transformIn={(v) => ({
          ...v,
          ipAllowList: (v.ipAllowList ?? []).join("\n"),
          passwordBannedWords: (v.passwordBannedWords ?? []).join("\n"),
          networkRules: (v.networkRules ?? []).map(ruleIn),
        })}
        transformOut={(v) => ({
          ...v,
          ipAllowList: lines(v.ipAllowList),
          passwordBannedWords: String(v.passwordBannedWords ?? "").split(/[\n,،]+/).map((s: string) => s.trim()).filter(Boolean),
          networkRules: (v.networkRules ?? []).map(ruleOut),
        })}>
        <Row gutter={16}>
          <Col xs={24} md={8}><Form.Item name="passwordMinLength" label="کمترین طول گذرواژه"><InputNumber min={8} max={64} /></Form.Item></Col>
          <Col xs={24} md={16}>
            <Form.Item label="گذرواژه باید داشته باشد">
              <Space wrap>
                <Form.Item name="passwordRequireDigit" valuePropName="checked" noStyle><Checkbox>عدد</Checkbox></Form.Item>
                <Form.Item name="passwordRequireUpper" valuePropName="checked" noStyle><Checkbox>حرف بزرگ لاتین</Checkbox></Form.Item>
                <Form.Item name="passwordRequireLower" valuePropName="checked" noStyle><Checkbox>حرف کوچک لاتین</Checkbox></Form.Item>
                <Form.Item name="passwordRequireSymbol" valuePropName="checked" noStyle><Checkbox>نماد</Checkbox></Form.Item>
              </Space>
            </Form.Item>
          </Col>
          <Col xs={24} md={8}><Form.Item name="passwordMaxAgeDays" label="عمر گذرواژه (روز، ۰ = بی‌پایان)"><InputNumber min={0} max={3650} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="passwordMinAgeDays" label="کمترین عمر گذرواژه (روز، ۰ = بی‌درنگ)"><InputNumber min={0} max={30} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="passwordExpiryWarningDays" label="هشدار پیش از پایان عمر (روز)"><InputNumber min={0} max={90} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="passwordHistoryCount" label="گذرواژه‌های پیشینِ تکرارنشدنی"><InputNumber min={0} max={24} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="lockoutThreshold" label="قفل پس از چند تلاش ناموفق"><InputNumber min={3} max={20} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="lockoutMinutes" label="مدت قفل (دقیقه)"><InputNumber min={1} max={1440} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="sessionIdleMinutes" label="پایان نشست پس از بی‌کاری (دقیقه)"><InputNumber min={5} max={1440} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="sessionMaxHours" label="بیشترین عمر نشست (ساعت)"><InputNumber min={1} max={168} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="maxSessionsPerUser" label="نشست هم‌زمان هر نفر"><InputNumber min={1} max={50} /></Form.Item></Col>
          <Col xs={24} md={8}><Form.Item name="emergencySessionMinutes" label="عمر نشست حساب اضطراری (دقیقه)"><InputNumber min={5} max={240} /></Form.Item></Col>
        </Row>
        <Form.Item name="passwordBannedWords" label="واژه‌های ممنوع در گذرواژه (هر سطر یک واژه، مثل نام بانک)"
          extra="گذرواژه‌های رایج، الگوهای صفحه‌کلید و واژه‌های فارسیِ تایپ‌شده با صفحه‌کلید لاتین همیشه پذیرفته نمی‌شوند.">
          <Input.TextArea rows={2} placeholder={"mellat\nملت"} />
        </Form.Item>
        <Form.Item name="mfaRequired" label="ورود دومرحله‌ای (TOTP)"
          extra="«مدیران» یعنی مدیران سامانه و هر کس، مستقیم یا از راه گروه و نقش، حقی برای مدیریت سامانه، کاربران یا امنیت یا دیدن رویدادنگار دارد (مثل مدیر امنیت، پشتیبان کاربران و حسابرس).">
          <Radio.Group options={[{ value: "none", label: "اختیاری" }, { value: "admins", label: "الزامی برای مدیران" }, { value: "all", label: "الزامی برای همه" }]} />
        </Form.Item>
        <Form.Item name="apiTokensCarryMfa" valuePropName="checked"
          extra="برای کسانی که ورود دومرحله‌ای برایشان الزامی است؛ توکنی که بدون آن ساخته شده هرگز پذیرفته نمی‌شود.">
          <Checkbox>توکن API ساخته‌شده پس از ورود دومرحله‌ای پذیرفته شود</Checkbox>
        </Form.Item>
        {/* the web edition has no accounts but its own, and no demo ones (below) */}
        {!isWeb() && (
          <Form.Item name="allowLocalLogin" valuePropName="checked" extra="با خاموش کردن، فقط حساب‌های دامنه، مدیران سامانه و حساب‌های اضطراری وارد می‌شوند.">
            <Checkbox>ورود با حساب محلی مجاز است</Checkbox>
          </Form.Item>
        )}
        <Form.Item name="separationOfDuties" valuePropName="checked" extra="مدیر سامانه ساختار و امنیت را مدیریت می‌کند ولی داده‌های کسب‌وکار را فقط با دسترسی صریح می‌بیند.">
          <Checkbox>تفکیک وظایف مدیران سامانه</Checkbox>
        </Form.Item>
        <Form.Item name="makerChecker" valuePropName="checked" extra="آغازکنندهٔ پرونده نمی‌تواند همان پرونده را تأیید کند (اصل چهار چشم).">
          <Checkbox>کنترل دوگانه در فرایندها</Checkbox>
        </Form.Item>
        <Form.Item name="ipAllowList" label="نشانی‌های مجاز (هر سطر یک IP یا CIDR؛ خالی = همه)" rules={[{ validator: readableNetworks }]}
          extra={isWeb() ? "در ورود و در هر درخواست نشست‌ها و توکن‌های API بررسی می‌شود؛ فقط نشانی‌های ثابت اینترنت را بنویسید."
            : "در ورود و در هر درخواست نشست‌ها و توکن‌های API بررسی می‌شود؛ خود کارگزار (localhost) همیشه راه دارد."}>
          <Input.TextArea rows={3} className="ltr" placeholder={"10.0.0.0/8\n192.168.10.25"} />
        </Form.Item>
        <NetworkRules />
      </SettingsForm>
      <SettingsForm section="identity" title="درخواست دسترسی و توکن‌ها">
        <Form.Item name="accessRequestsEnabled" valuePropName="checked"><Checkbox>کاربران می‌توانند برای موارد درخواست دسترسی دهند</Checkbox></Form.Item>
        <Form.Item name="accessRequestsManagerFirst" valuePropName="checked" extra="بدون مدیر، درخواست مستقیم به مدیران دسترسی مورد می‌رود.">
          <Checkbox>نخست مدیر درخواست‌کننده تأیید کند</Checkbox>
        </Form.Item>
        <Form.Item name="accessRequestExpiryDays" label="مهلت تصمیم دربارهٔ درخواست (روز، ۰ = بی‌پایان)"><InputNumber min={0} max={3650} /></Form.Item>
        <Space wrap>
          <Form.Item name="apiTokenDefaultDays" label="عمر پیش‌فرض توکن API (روز)"><InputNumber min={1} max={365} /></Form.Item>
          <Form.Item name="apiTokenMaxDays" label="بیشترین عمر توکن (روز)"><InputNumber min={1} max={365} /></Form.Item>
          <Form.Item name="apiTokenExpiryWarningDays" label="هشدار پیش از پایان عمر توکن (روز)"><InputNumber min={0} max={30} /></Form.Item>
        </Space>
      </SettingsForm>
      <SharingPolicy />
      {!isWeb() && <DemoPolicy />}
    </>
  );
}

/** Demo mode (docs/spec/DEMO.md §3): the demo accounts sign in with one click and switch between one another in the
 *  header; the sign-in page and the header ask the server again once it is saved. */
function DemoPolicy() {
  const refresh = useRefresh();
  return (
    <SettingsForm section="demo" title="حالت نمایشی" onSaved={() => refresh(DEMO_QUERY_KEY[0])}>
      <Form.Item name="enabled" valuePropName="checked"
        extra="حساب‌های نمایشی (ساختهٔ دادهٔ نمایشی) بی‌گذرواژه وارد می‌شوند و از سرصفحه میانشان جابه‌جا می‌شوید؛ در به‌کارگیری واقعی خاموش بماند.">
        <Checkbox>حالت نمایشی روشن است</Checkbox>
      </Form.Item>
      <Form.Item name="notice" label="متن نوار «نسخهٔ نمایشی»" rules={[{ max: 200, message: "متن اعلان حداکثر ۲۰۰ نویسه است." }]}>
        <Input maxLength={200} placeholder="مثلاً همهٔ نام‌ها و داده‌ها ساختگی‌اند." />
      </Form.Item>
    </SettingsForm>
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

/** Whom a network rule names on the page: every administrator, or a person, group, role or unit. */
type RuleWhoValue = "admins" | Principal | null;

/** A rule as the server keeps it (SecuritySettings.NetworkRules) ↔ as the form edits it. */
const ruleIn = (r: any) => ({
  name: r.name,
  who: r.principalType === "admins" ? "admins" : r.principalId ? { type: r.principalType, id: r.principalId, name: r.principalName ?? r.principalId } : null,
  networks: (r.networks ?? []).join("\n"),
});
const ruleOut = (r: any) => {
  const who: RuleWhoValue = r.who ?? null;
  const principal = who && who !== "admins" ? who : null;
  return {
    name: String(r.name ?? "").trim(),
    principalType: who === "admins" ? "admins" : principal?.type ?? "group",
    principalId: principal?.id ?? null,
    principalName: principal?.name ?? null,
    networks: lines(r.networks),
  };
};

/** The entries of a list of networks that name none, as the server reads them (lib/conditions: network). */
const readableNetworks = async (_: unknown, v: unknown) => {
  const bad = lines(v).filter((x) => network(x) === null);
  if (bad.length) throw new Error(`نشانی یا بازهٔ شبکهٔ نامعتبر: ${bad.join("، ")}`);
};

/**
 * Networks some people work from, on top of the allow list (SecuritySettings.NetworkRules): everyone a rule names —
 * all administrators, or a person, the members of a group, the holders of a role, the people of a unit and the units
 * below it — signs in and works only from its networks; several rules naming someone narrow it further.
 */
function NetworkRules() {
  return (
    <Form.List name="networkRules">
      {(fields, { add, remove }) => (
        <Form.Item label="قاعده‌های شبکه" extra="کسانی که قاعده نام می‌برد فقط از شبکه‌های آن وارد می‌شوند و کار می‌کنند؛ مثلاً مدیران فقط از واحد امنیت.">
          {fields.map((f) => (
            <Card size="small" key={f.key} style={{ marginBottom: 8 }}
              extra={<Button type="text" danger size="small" icon={<MinusCircleOutlined />} onClick={() => remove(f.name)}>حذف</Button>}>
              <Form.Item name={[f.name, "name"]} label="نام قاعده" rules={[{ required: true, whitespace: true, message: "نام قاعده را بنویسید" }]}>
                <Input maxLength={100} placeholder="مدیران فقط از واحد امنیت" />
              </Form.Item>
              <Form.Item name={[f.name, "who"]} label="برای" rules={[{ required: true, message: "کسانی را که قاعده دربر می‌گیرد انتخاب کنید" }]}>
                <RuleWho />
              </Form.Item>
              <Form.Item name={[f.name, "networks"]} label="شبکه‌های مجاز (هر سطر یک IP یا CIDR)"
                rules={[{ required: true, whitespace: true, message: "دست‌کم یک نشانی یا شبکه بنویسید" }, { validator: readableNetworks }]}>
                <Input.TextArea rows={2} className="ltr" placeholder={"10.20.0.0/16"} />
              </Form.Item>
            </Card>
          ))}
          <Button icon={<PlusOutlined />} onClick={() => add({ name: "", who: "admins", networks: "" })}>افزودن قاعده</Button>
        </Form.Item>
      )}
    </Form.List>
  );
}

/** «همهٔ مدیران», or someone picked (null while nobody is picked yet). */
function RuleWho({ value, onChange }: { value?: RuleWhoValue; onChange?: (v: RuleWhoValue) => void }) {
  const admins = value === "admins";
  return (
    <Space wrap>
      <Radio.Group value={admins ? "admins" : "principal"} onChange={(e) => onChange?.(e.target.value === "admins" ? "admins" : null)}
        options={[{ value: "admins", label: "همهٔ مدیران" }, { value: "principal", label: "کاربر، گروه، سمت یا واحد" }]} />
      {!admins && (
        <PrincipalPicker types={["group", "role", "org_unit", "user"]} value={value ?? null} onChange={(p: Principal | null) => onChange?.(p)} />
      )}
    </Space>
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
      {s?.insecure && (
        <Alert type={s.insecureAcknowledged ? "warning" : "error"} showIcon style={{ marginBottom: 12 }} title={s.insecureAcknowledged
          ? "اتصال به سرور دامنه امن نیست (برای محیط آزمایشی پذیرفته شده است)."
          : "اتصال به سرور دامنه امن نیست؛ تا LDAPS یا StartTLS با بررسی گواهی برگزیده یا ناامن بودن آن صریحاً پذیرفته نشود، این بخش ذخیره نمی‌شود."} />
      )}
      {(s?.failing as any[] | undefined)?.map((f) => (
        <Alert key={f.server} type="warning" showIcon style={{ marginBottom: 12 }}
          title={<>سرور <span className="ltr">{f.server}</span> پاسخ نداد؛ تا دوباره پاسخ دهد، پس از سرورهای دیگر پرسیده می‌شود.</>} description={f.reason} />
      ))}
      {s && (
        <Card size="small" style={{ marginBottom: 16 }}>
          <Space wrap size="large">
            <span>وضعیت: {s.enabled ? <Tag color="green">فعال</Tag> : <Tag>خاموش</Tag>}</span>
            {(s.servers as string[] | undefined)?.length ? <span>سرورها: {(s.servers as string[]).map((x) => <Tag key={x} className="ltr">{x}</Tag>)}</span> : null}
            <span>کاربران دامنه: {faNum(s.activeUsers)} فعال از {faNum(s.users)}</span>
            <span>گروه‌های دامنه: {faNum(s.groups)}</span>
            <span>آخرین همگام‌سازی: {s.lastRun ? <><Tag color={s.lastRun.status === "ok" ? "green" : s.lastRun.status === "failed" ? "red" : "blue"}>{s.lastRun.status}</Tag><When value={s.lastRun.startedAt} /></> : "—"}</span>
            <Button disabled={!s.enabled} onClick={() => run(() => api.post("/admin/directory/sync"), "همگام‌سازی در صف قرار گرفت.", () => setTimeout(() => refresh("directory-status", "directory-runs"), 3000))}>همگام‌سازی اکنون</Button>
          </Space>
        </Card>
      )}
      <Row gutter={16}>
        <Col xs={24} xl={15}>
          <SettingsForm section="directory" title="اتصال و نگاشت" form={form} onSaved={() => refresh("directory-status")}
            // the acknowledgement goes with an unprotected connection: a protected one saves it off, so going back to plain
            // LDAP later asks again
            transformOut={(v) => ({ ...v, allowInsecureConnection: insecureDirectory(v) && v.allowInsecureConnection === true })}>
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

/** The usual port of each connection security: the port follows the choice while it is one of these. */
const directoryPorts: Record<string, number> = { ldaps: 636, starttls: 389, none: 389 };

/** Plain LDAP, or TLS without checking the server's certificate: saved only when acknowledged (as the server requires). */
function insecureDirectory(v: { security?: string; validateCertificate?: boolean }) {
  return v.security === "none" || v.validateCertificate === false;
}

function DirectoryFields({ groups }: { groups: any[] }) {
  const form = Form.useFormInstance();
  const security = Form.useWatch("security", form);
  const validateCertificate = Form.useWatch("validateCertificate", form);
  const insecure = insecureDirectory({ security, validateCertificate });
  const securityChanged = (next: string) => {
    const port = form.getFieldValue("port");
    if (port == null || Object.values(directoryPorts).includes(port)) form.setFieldValue("port", directoryPorts[next]);
  };
  return (
    <>
      <Form.Item name="enabled" valuePropName="checked"><Checkbox>ورود با حساب‌های Active Directory / LDAP</Checkbox></Form.Item>
      <Row gutter={12}>
        <Col xs={24} md={12}><Form.Item name="host" label="سرور (نام یا IP)"><Input className="ltr" placeholder="dc1.bank.local" /></Form.Item></Col>
        <Col xs={12} md={5}><Form.Item name="port" label="درگاه"><InputNumber min={1} max={65535} className="ltr" /></Form.Item></Col>
        <Col xs={12} md={7}>
          <Form.Item name="security" label="رمزنگاری">
            <Select onChange={securityChanged} options={[
              { value: "ldaps", label: "LDAPS (636)" }, { value: "starttls", label: "StartTLS (389)" }, { value: "none", label: "بدون رمزنگاری (ناامن)" },
            ]} />
          </Form.Item>
        </Col>
      </Row>
      <Form.Item name="fallbackHosts" label="سرورهای جایگزین"
        extra="اگر سرور بالا پاسخ ندهد، به ترتیب از این سرورها پرسیده می‌شود؛ درگاه هر سرور را می‌توان پس از «:» نوشت.">
        <Select mode="tags" className="ltr" tokenSeparators={[",", "،", " ", "\n"]} notFoundContent={null} placeholder="dc2.bank.local" />
      </Form.Item>
      <Form.Item name="validateCertificate" valuePropName="checked"><Checkbox disabled={security === "none"}>بررسی گواهی سرور</Checkbox></Form.Item>
      {insecure && (
        <>
          <Alert type="error" showIcon style={{ marginBottom: 12 }} title={security === "none"
            ? "بدون رمزنگاری، گذرواژهٔ هر کسی که وارد می‌شود و گذرواژهٔ حساب سرویس خوانا از شبکه می‌گذرد."
            : "بدون بررسی گواهی، هر کسی در مسیر شبکه می‌تواند خود را سرور دامنه جا بزند و گذرواژه‌ها را بگیرد."} />
          <Form.Item name="allowInsecureConnection" valuePropName="checked" rules={[{
            validator: (_, v) => (v ? Promise.resolve() : Promise.reject(new Error("اتصال ناامن فقط با این تأیید ذخیره می‌شود."))),
          }]}>
            <Checkbox>می‌دانم این اتصال امن نیست و فقط در محیط آزمایشی به کار می‌رود</Checkbox>
          </Form.Item>
        </>
      )}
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
        <Form.Item name="syncIntervalMinutes"><InputNumber min={15} max={10080} addonAfter="دقیقه" /></Form.Item>
      </Space>
      <Form.Item name="disableMissingUsers" valuePropName="checked"><Checkbox>غیرفعال‌سازی حساب‌هایی که در دامنه نیستند یا غیرفعال شده‌اند</Checkbox></Form.Item>
      <Form.Item name="ssoEnabled" valuePropName="checked" extra="مرورگرهای عضو دامنه با Kerberos/NTLM بدون گذرواژه وارد می‌شوند.">
        <Checkbox>ورود یکپارچهٔ ویندوز (SSO)</Checkbox>
      </Form.Item>
    </>
  );
}

// ------------------------------------------------------------------------------------------ emergency access
type EmergencyAccount = {
  id: string; username: string; displayName: string; status: string; locked: boolean; mfaEnabled: boolean;
  sealedAt?: string | null; sealedByName?: string | null; usedAt?: string | null; usedSinceSealed: boolean; openSessions: number;
};

/** Break-glass accounts (EmergencyAccess on the server): system administrators designate, seal and release them; a
 * sealed password is shown once, to print and seal. */
function Emergency() {
  const list = useQuery({
    queryKey: ["emergency-accounts"],
    queryFn: () => api.get<{ items: EmergencyAccount[]; canManage: boolean; sessionMinutes: number }>("/admin/emergency"),
  });
  const refresh = useRefresh();
  const [pick, setPick] = useState<Principal | null>(null);
  const manage = list.data?.canManage === true;
  const seal = async (a: EmergencyAccount) => {
    const r = await run(() => api.post<{ password: string }>(`/admin/emergency/${a.id}/seal`));
    if (r) {
      showSecret(`گذرواژهٔ حساب اضطراری «${a.username}»`, r.password,
        "آن را چاپ کنید، در پاکت مهر و موم کنید و در گاوصندوق بگذارید؛ هر گذرواژهٔ دیگری که برای این حساب گذاشته شود مهر و موم را می‌شکند.");
      await refresh("emergency-accounts");
    }
  };
  return (
    <>
      <ErrorAlert error={list.error} />
      {list.data && (
        <Typography.Paragraph type="secondary">
          حساب اضطراری از هر نشانی و حتی با ورود محلی بسته وارد می‌شود؛ هر ورودش به مسئولان امنیت و ممیزان اعلام می‌شود و نشستش {faNum(list.data.sessionMinutes)} دقیقه است.
        </Typography.Paragraph>
      )}
      {manage && (
        <Space wrap style={{ marginBottom: 12 }}>
          <PrincipalPicker types={["user"]} value={pick} onChange={(p: Principal | null) => setPick(p)} placeholder="حساب محلی" style={{ width: 280 }} />
          <Popconfirm title="این حساب از هر نشانی و حتی با ورود محلی بسته وارد شود؟ نشست‌ها و توکن‌های API آن بسته می‌شود." disabled={!pick}
            onConfirm={() => run(() => api.post("/admin/emergency", { userId: pick?.id }), "حساب اضطراری شد؛ اکنون گذرواژه‌اش را مهر و موم کنید.", () => {
              setPick(null);
              return refresh("emergency-accounts");
            })}>
            <Button type="primary" disabled={!pick}>تعیین حساب اضطراری</Button>
          </Popconfirm>
        </Space>
      )}
      <Table size="small" rowKey="id" loading={list.isLoading} dataSource={list.data?.items ?? []} pagination={false}
        locale={{ emptyText: "حساب اضطراری تعیین نشده است" }}
        columns={[
          { title: "حساب", render: (_, a: EmergencyAccount) => <>{a.displayName}<div className="muted ltr" style={{ fontSize: 12 }}>{a.username}</div></> },
          { title: "گذرواژه", render: (_, a: EmergencyAccount) => !a.sealedAt ? <Tag color="red">مهر و موم نشده</Tag>
            : a.usedSinceSealed ? <Tag color="orange">پس از مهر و موم به کار رفته</Tag>
            : <Space size={4}><Tag color="green">مهر و موم</Tag><span className="muted" style={{ fontSize: 12 }}>{a.sealedByName} · <When value={a.sealedAt} time={false} /></span></Space> },
          { title: "وضعیت", render: (_, a: EmergencyAccount) => (
            <Space size={4} wrap>
              {a.status !== "active" && <Tag color="red">غیرفعال</Tag>}
              {a.locked && <Tag color="volcano">قفل</Tag>}
              {a.mfaEnabled && <Tag color="blue">ورود دومرحله‌ای</Tag>}
              {a.openSessions > 0 && <Tag color="gold">{faNum(a.openSessions)} نشست باز</Tag>}
            </Space>
          ) },
          { title: "آخرین ورود اضطراری", render: (_, a: EmergencyAccount) => <When value={a.usedAt} /> },
          ...(manage ? [{ title: "", width: 210, render: (_: unknown, a: EmergencyAccount) => (
            <Space size={4}>
              <Popconfirm title="گذرواژهٔ تازه ساخته شود؟ گذرواژهٔ فعلی و نشست‌های این حساب بی‌درنگ از کار می‌افتند." onConfirm={() => seal(a)}>
                <Button size="small" type={a.sealedAt && !a.usedSinceSealed ? "default" : "primary"}>مهر و موم تازه</Button>
              </Popconfirm>
              <Popconfirm title="این حساب دیگر اضطراری نباشد؟ نشست‌هایش بسته می‌شود و سیاست شبکه دربارهٔ آن هم اعمال می‌شود."
                onConfirm={() => run(() => api.del(`/admin/emergency/${a.id}`), "حساب از حساب‌های اضطراری برداشته شد.", () => refresh("emergency-accounts"))}>
                <Button size="small" danger>آزاد کردن</Button>
              </Popconfirm>
            </Space>
          ) }] : []),
        ]} />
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
const lines = (v: unknown) => String(v ?? "").split(/[\s,،]+/).map((s) => s.trim()).filter(Boolean);

/** A new token, always a service account's: a person's own token would be a credential of their rights apart from their
 * sign-in, and whoever may make one holds a privileged right (the server refuses it). */
function TokenForm({ onCreated }: { onCreated: () => void }) {
  const [form] = Form.useForm();
  const scopes = useQuery({ queryKey: ["token-scopes"], queryFn: () => api.get<any[]>("/admin/api-tokens/scopes") });
  const submit = async (v: any) => {
    const r = await run(() => api.post<{ token: string }>("/admin/api-tokens", {
      name: v.name, description: v.description, scopes: v.scopes ?? [], expiresAt: v.expiresAt ?? null, allowedNetworks: lines(v.allowedNetworks),
      userId: (v.user as Principal | undefined)?.id,
    }));
    if (r) {
      showSecret("توکن API ساخته شد", r.token, "این توکن را در سامانهٔ مقصد در سرآیند Authorization: Bearer قرار دهید.");
      form.resetFields();
      onCreated();
    }
  };
  return (
    <Form form={form} layout="vertical" onFinish={submit} style={{ maxWidth: 640 }}>
      <Form.Item name="user" label="حساب سرویس" rules={[{ required: true, message: "حساب سرویسی را که توکن از آن اوست انتخاب کنید" }]}
        extra="توکن API فقط برای «حساب سرویس» ساخته می‌شود، نه برای اشخاص."><PrincipalPicker types={["user"]} /></Form.Item>
      <Form.Item name="name" label="نام" rules={[{ required: true }]}><Input placeholder="همگام‌سازی منابع انسانی" /></Form.Item>
      <Form.Item name="scopes" label="دامنه‌ها" rules={[{ required: true, message: "دست‌کم یک دامنه انتخاب کنید" }]}>
        <Select mode="multiple" options={(scopes.data ?? []).map((s) => ({ value: s.code, label: `${s.name} — ${s.description}` }))} />
      </Form.Item>
      <Form.Item name="expiresAt" label="انقضا (خالی = عمر پیش‌فرض)"><JalaliDateInput /></Form.Item>
      <Form.Item name="allowedNetworks" label="نشانی‌های مجاز (هر سطر یک IP یا CIDR؛ خالی = هر جا که سیاست امنیتی اجازه دهد)">
        <Input.TextArea rows={2} className="ltr" placeholder="10.20.0.0/16" />
      </Form.Item>
      <Form.Item name="description" label="توضیح"><Input /></Form.Item>
      <Button type="primary" htmlType="submit">ساخت توکن</Button>
    </Form>
  );
}

/** A new secret for a token (the old one stops at once), shown once. */
export async function rotateToken(url: string, after: () => unknown) {
  const r = await run(() => api.post<{ token: string }>(url));
  if (r) {
    showSecret("کلید تازهٔ توکن", r.token, "کلید پیشین دیگر کار نمی‌کند؛ این کلید را در سامانهٔ مقصد جایگزین کنید.");
    await after();
  }
}

export function TokensTable({ rows, loading, onRevoke, onRotate }: {
  rows: any[]; loading?: boolean; onRevoke: (id: string) => void; onRotate?: (id: string) => void;
}) {
  const STATE: Record<string, { label: string; color: string }> = { active: { label: "فعال", color: "green" }, expired: { label: "منقضی", color: "orange" }, revoked: { label: "باطل", color: "red" } };
  return (
    <Table size="small" rowKey="id" loading={loading} dataSource={rows} pagination={{ pageSize: 20, hideOnSinglePage: true }} locale={{ emptyText: "توکنی نیست" }}
      columns={[
        { title: "نام", render: (_, t: any) => <>{t.name}{t.description && <div className="muted" style={{ fontSize: 12 }}>{t.description}</div>}</> },
        { title: "صاحب", render: (_, t: any) => <>{t.userName}{t.isService && <Tag color="cyan" style={{ marginInlineStart: 6 }}>سرویس</Tag>}</> },
        // a token made before scopes were required reaches nothing but its own state
        { title: "دامنه", render: (_, t: any) => ((t.scopes as string[]).length ? (t.scopes as string[]).map((s) => <Tag key={s}>{s}</Tag>) : <Tag color="red">بی‌دامنه</Tag>) },
        { title: "نشانی‌های مجاز", responsive: ["lg"], render: (_, t: any) => ((t.allowedNetworks as string[] | undefined)?.length
          ? <span className="ltr">{(t.allowedNetworks as string[]).join("، ")}</span> : <span className="muted">سیاست امنیتی</span>) },
        { title: "ورود دومرحله‌ای", responsive: ["xl"], render: (_, t: any) => (t.mfaVerified ? <Tag color="green">دارد</Tag> : <Tag>ندارد</Tag>) },
        { title: "انقضا", render: (_, t: any) => <When value={t.expiresAt} time={false} /> },
        { title: "آخرین استفاده", render: (_, t: any) => <When value={t.lastUsedAt} /> },
        { title: "وضعیت", render: (_, t: any) => <Tag color={STATE[t.state]?.color}>{STATE[t.state]?.label}</Tag> },
        { title: "", width: 170, render: (_, t: any) => t.state === "active" && (
          <Space size={4}>
            {onRotate && (t.scopes as string[]).length > 0 && (
              <Popconfirm title="کلید تازه ساخته شود؟ کلید فعلی بی‌درنگ از کار می‌افتد." onConfirm={() => onRotate(t.id)}>
                <Button size="small">کلید تازه</Button>
              </Popconfirm>
            )}
            <Popconfirm title="توکن باطل شود؟ سامانه‌هایی که از آن استفاده می‌کنند قطع می‌شوند." onConfirm={() => onRevoke(t.id)}>
              <Button size="small" danger>ابطال</Button>
            </Popconfirm>
          </Space>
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
          <TokenForm onCreated={() => refresh("admin-tokens")} />
        </Card>
      )}
      <TokensTable rows={list.data ?? []} loading={list.isLoading}
        onRevoke={(id) => run(() => api.del(`/admin/api-tokens/${id}`), "توکن باطل شد.", () => refresh("admin-tokens"))}
        onRotate={can("integrations") ? (id) => rotateToken(`/admin/api-tokens/${id}/rotate`, () => refresh("admin-tokens")) : undefined} />
    </>
  );
}

