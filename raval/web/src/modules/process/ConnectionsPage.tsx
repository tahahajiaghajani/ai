// «اتصال‌های سرویس»: named connections of service tasks — a base URL and the credentials sent to it (basic or bearer
// authentication, secret headers, secret values read as {{secret.name}}, a client certificate, a pinned server
// certificate), kept encrypted on the server and never shown again. Integration administrators create and change them and
// give designers the right to use them («طراحی فرایند» on the connection); models only name them.
import { useEffect, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Alert, App, Button, Checkbox, Col, Empty, Form, Input, Modal, Popconfirm, Radio, Row, Space, Spin, Table, Tag, Typography, Upload } from "antd";
import { DeleteOutlined, EditOutlined, MinusCircleOutlined, PlusOutlined, SafetyCertificateOutlined, TeamOutlined, UploadOutlined } from "@ant-design/icons";
import { api, ApiError, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { faNum } from "@/lib/persian";
import { SECRET_MASK, type ProcessConnection } from "./api";
import { DateText } from "./shared";

export const AUTH_LABEL: Record<ProcessConnection["authType"], string> = { none: "بدون احراز هویت", basic: "نام کاربری و گذرواژه", bearer: "توکن (Bearer)" };

/** The same scheme, host and port (the server keeps a stored secret only for the destination it was typed for). */
export function sameOrigin(a?: string | null, b?: string | null): boolean {
  try {
    const x = new URL(a ?? ""), y = new URL(b ?? "");
    return x.protocol === y.protocol && x.hostname.toLowerCase() === y.hostname.toLowerCase() && x.port === y.port;
  } catch {
    return false;
  }
}

export function ConnectionsPage() {
  const { can } = useAuth();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const manage = can("integrations");
  const list = useQuery({ queryKey: ["process-connections"], queryFn: () => api.get<ProcessConnection[]>("/process-connections") });
  const [editing, setEditing] = useState<string | null>(null);
  const [access, setAccess] = useState<ProcessConnection | null>(null);
  const remove = async (c: ProcessConnection) => {
    try {
      await api.del(`/process-connections/${c.id}`);
      message.success(`اتصال «${c.title}» حذف شد.`);
      qc.invalidateQueries({ queryKey: ["process-connections"] });
      qc.invalidateQueries({ queryKey: ["process-reference"] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <div className="page">
      <PageHeader title="اتصال‌های سرویس" subtitle="نشانی و اعتبارنامهٔ سرویس‌هایی که کارهای سرویس فرایندها فرا می‌خوانند؛ اعتبارنامه‌ها رمزشده روی سرور می‌مانند و دیگر نمایش داده نمی‌شوند."
        actions={manage && <Button type="primary" icon={<PlusOutlined />} onClick={() => setEditing("new")}>اتصال تازه</Button>} />
      {list.error && <Alert type="error" title={errorMessage(list.error)} style={{ marginBottom: 12 }} />}
      <Table<ProcessConnection> size="small" rowKey="id" loading={list.isLoading} dataSource={list.data ?? []} pagination={false}
        locale={{ emptyText: <Empty description="اتصالی نیست" /> }}
        columns={[
          {
            title: "عنوان", dataIndex: "title",
            render: (t: string, r) => <div>{t}{r.description && <div className="muted" style={{ fontSize: 12 }}>{r.description}</div>}</div>,
          },
          { title: "نام (در مدل)", dataIndex: "name", render: (n: string) => <span className="ltr">{n}</span> },
          { title: "نشانی پایه", dataIndex: "baseUrl", render: (u: string) => <span className="ltr">{u}</span> },
          {
            title: "اعتبارنامه‌ها", key: "secrets",
            render: (_, r) => (
              <Space size={4} wrap>
                <Tag>{AUTH_LABEL[r.authType]}</Tag>
                {r.headers.length > 0 && <Tag>{faNum(r.headers.length)} سرآیند</Tag>}
                {r.values.length > 0 && <Tag>{faNum(r.values.length)} مقدار محرمانه</Tag>}
                {r.certificate && <Tag icon={<SafetyCertificateOutlined />}>گواهی کارخواه</Tag>}
                {r.serverThumbprint && <Tag>گواهی سرور سنجاق‌شده</Tag>}
              </Space>
            ),
          },
          { title: "به‌روزرسانی", dataIndex: "updatedAt", render: (v: string) => <DateText value={v} withTime={false} /> },
          {
            title: "", key: "actions", width: 120,
            render: (_, r) => r.canManage ? (
              <Space size={0}>
                <Button type="text" size="small" icon={<EditOutlined />} title="ویرایش" aria-label="ویرایش" onClick={() => setEditing(r.id)} />
                <Button type="text" size="small" icon={<TeamOutlined />} title="چه کسانی از آن استفاده کنند" aria-label="دسترسی‌ها" onClick={() => setAccess(r)} />
                <Popconfirm title={`اتصال «${r.title}» حذف شود؟`} description="اتصالی که فرایندی آن را به کار می‌برد حذف نمی‌شود."
                  okText="حذف" cancelText="انصراف" okButtonProps={{ danger: true }} onConfirm={() => remove(r)}>
                  <Button type="text" size="small" danger icon={<DeleteOutlined />} title="حذف" aria-label="حذف" />
                </Popconfirm>
              </Space>
            ) : r.canUse ? <Tag color="green">قابل استفاده</Tag> : null,
          },
        ]} />
      {editing && <ConnectionModal id={editing === "new" ? null : editing} onClose={() => setEditing(null)} />}
      {access && (
        <PermissionsPanel securableId={access.securableId} open onClose={() => setAccess(null)}
          title={`اتصال «${access.title}» — طراحانی که «طراحی فرایند» دارند آن را در مدل‌ها به کار می‌برند`} />
      )}
    </div>
  );
}

interface Pair { name: string; value: string }
interface ConnectionForm {
  name?: string;
  title?: string;
  description?: string;
  baseUrl?: string;
  authType: ProcessConnection["authType"];
  username?: string;
  password?: string;
  token?: string;
  headers?: Pair[];
  values?: Pair[];
  pfxPassword?: string;
  removeCertificate?: boolean;
  serverThumbprint?: string;
}

const toForm = (c: ProcessConnection): ConnectionForm => ({
  name: c.name, title: c.title, description: c.description ?? undefined, baseUrl: c.baseUrl, authType: c.authType,
  username: c.username ?? undefined, password: c.password ?? undefined, token: c.token ?? undefined,
  headers: c.headers.map((h) => ({ ...h })), values: c.values.map((v) => ({ ...v })), serverThumbprint: c.serverThumbprint ?? undefined,
});

const readBase64 = (file: File) => new Promise<string>((resolve, reject) => {
  const r = new FileReader();
  r.onload = () => resolve(String(r.result).split(",")[1] ?? "");
  r.onerror = () => reject(r.error);
  r.readAsDataURL(file);
});

/** Field errors the server names that are form fields here (headers, values and the certificate are shown above the form). */
const FIELDS = ["name", "title", "baseUrl", "authType", "username", "password", "token", "serverThumbprint"];

function ConnectionModal({ id, onClose }: { id: string | null; onClose: () => void }) {
  const qc = useQueryClient();
  const { message } = App.useApp();
  const existing = useQuery({ queryKey: ["process-connection", id], queryFn: () => api.get<ProcessConnection>(`/process-connections/${id}`), enabled: !!id, gcTime: 0 });
  const [form] = Form.useForm<ConnectionForm>();
  const authType = Form.useWatch("authType", form) ?? "none";
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [moved, setMoved] = useState(false);
  const [pfx, setPfx] = useState<{ name: string; data: string } | null>(null);
  const current = existing.data;

  useEffect(() => { if (current) form.setFieldsValue(toForm(current)); }, [current, form]);

  // a stored secret is kept only for its own destination: once the base URL moves to another host, every secret is typed again
  const onValuesChange = (changed: Partial<ConnectionForm>) => {
    if (!current || changed.baseUrl === undefined) return;
    const away = !sameOrigin(current.baseUrl, changed.baseUrl);
    if (away === moved) return;
    setMoved(away);
    const v = form.getFieldsValue();
    const swap = (x?: string) => (away ? (x === SECRET_MASK ? "" : x) : x === "" ? SECRET_MASK : x);
    const stored = (list: Pair[], kept: { name: string }[]) => list.map((p) => (away || kept.some((k) => k.name === p.name) ? { ...p, value: swap(p.value) ?? "" } : p));
    form.setFieldsValue({
      password: current.password ? swap(v.password) : v.password,
      token: current.token ? swap(v.token) : v.token,
      headers: stored(v.headers ?? [], current.headers),
      values: stored(v.values ?? [], current.values),
    });
  };

  const submit = async (v: ConnectionForm) => {
    setBusy(true);
    setError(null);
    try {
      const body = {
        name: v.name, title: v.title, description: v.description, baseUrl: v.baseUrl, authType: v.authType,
        username: v.authType === "basic" ? v.username : null, password: v.authType === "basic" ? v.password : null, token: v.authType === "bearer" ? v.token : null,
        headers: (v.headers ?? []).filter((h) => h.name), values: (v.values ?? []).filter((x) => x.name),
        certificate: pfx ? { pfx: pfx.data, password: v.pfxPassword || null } : v.removeCertificate ? { remove: true } : null,
        serverThumbprint: v.serverThumbprint || null,
      };
      if (id) await api.put(`/process-connections/${id}`, body);
      else await api.post("/process-connections", body);
      message.success(id ? "اتصال ذخیره شد." : "اتصال ساخته شد.");
      qc.invalidateQueries({ queryKey: ["process-connections"] });
      qc.invalidateQueries({ queryKey: ["process-reference"] });
      onClose();
    } catch (e) {
      if (e instanceof ApiError && e.errors)
        form.setFields(Object.entries(e.errors).filter(([k]) => FIELDS.includes(k)).map(([k, errors]) => ({ name: k as keyof ConnectionForm, errors })));
      setError(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const secretRule = { required: true, message: "مقدار لازم است" };
  const pairs = (field: "headers" | "values", namePlaceholder: string, pattern: RegExp, patternMessage: string) => (
    <Form.List name={field}>
      {(rows, { add, remove }) => (
        <>
          {rows.map((row) => (
            <Row key={row.key} gutter={8} align="top">
              <Col span={10}>
                <Form.Item name={[row.name, "name"]} rules={[{ required: true, message: "نام لازم است" }, { pattern, message: patternMessage }]}>
                  <Input className="ltr" placeholder={namePlaceholder} />
                </Form.Item>
              </Col>
              <Col flex={1}>
                <Form.Item name={[row.name, "value"]} rules={[secretRule]}>
                  <Input.Password className="ltr" placeholder="مقدار محرمانه" autoComplete="new-password" />
                </Form.Item>
              </Col>
              <Col flex="32px"><Button type="text" icon={<MinusCircleOutlined />} aria-label="برداشتن" onClick={() => remove(row.name)} /></Col>
            </Row>
          ))}
          <Button type="dashed" size="small" icon={<PlusOutlined />} onClick={() => add({ name: "", value: "" })}>افزودن</Button>
        </>
      )}
    </Form.List>
  );

  return (
    <Modal title={id ? `اتصال «${current?.title ?? "…"}»` : "اتصال تازه"} open onCancel={onClose} onOk={() => form.submit()} okText={id ? "ذخیره" : "ساخت"} cancelText="انصراف"
      confirmLoading={busy} width={720} destroyOnHidden>
      {id && existing.isLoading ? <Spin /> : (
        <Form<ConnectionForm> form={form} layout="vertical" onFinish={submit} onValuesChange={onValuesChange} initialValues={{ authType: "none", headers: [], values: [] }}>
          {error && <Alert type="error" showIcon title={error} style={{ marginBottom: 12 }} />}
          {moved && <Alert type="warning" showIcon style={{ marginBottom: 12 }} title="نشانی پایه به میزبان دیگری می‌رود؛ همهٔ اعتبارنامه‌ها (و گواهی کارخواه) را دوباره وارد کنید." />}
          <Row gutter={12}>
            <Col span={12}><Form.Item name="title" label="عنوان" rules={[{ required: true, message: "عنوان لازم است" }]}><Input /></Form.Item></Col>
            <Col span={12}>
              <Form.Item name="name" label="نام لاتین (در مدل به آن ارجاع می‌شود)" rules={[{ required: true, pattern: /^[a-z][a-z0-9_-]{1,60}$/, message: "حروف کوچک لاتین، عدد، - و _" }]}>
                <Input className="ltr" disabled={!!id} />
              </Form.Item>
            </Col>
          </Row>
          <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
          <Form.Item name="baseUrl" label="نشانی پایه" extra="اعتبارنامه‌ها فقط به نشانی‌های زیر این نشانی فرستاده می‌شوند." rules={[{ required: true, message: "نشانی پایه لازم است" }]}>
            <Input className="ltr" placeholder="https://esb.bank.local/api" />
          </Form.Item>
          <Form.Item name="authType" label="احراز هویت">
            <Radio.Group options={(Object.keys(AUTH_LABEL) as ProcessConnection["authType"][]).map((k) => ({ value: k, label: AUTH_LABEL[k] }))} />
          </Form.Item>
          {authType === "basic" && (
            <Row gutter={12}>
              <Col span={12}><Form.Item name="username" label="نام کاربری" rules={[{ required: true, message: "نام کاربری لازم است" }]}><Input className="ltr" autoComplete="off" /></Form.Item></Col>
              <Col span={12}><Form.Item name="password" label="گذرواژه" rules={[secretRule]}><Input.Password className="ltr" autoComplete="new-password" /></Form.Item></Col>
            </Row>
          )}
          {authType === "bearer" && <Form.Item name="token" label="توکن" rules={[secretRule]}><Input.Password className="ltr" autoComplete="new-password" /></Form.Item>}
          <Typography.Text strong>سرآیندهای محرمانه</Typography.Text>
          <div className="muted" style={{ fontSize: 12, marginBottom: 6 }}>با هر فراخوانی فرستاده می‌شوند (مانند X-Api-Key).</div>
          {pairs("headers", "X-Api-Key", /^[A-Za-z0-9][A-Za-z0-9-]{0,59}$/, "حرف و عدد لاتین و -")}
          <div style={{ marginTop: 12 }}><Typography.Text strong>مقدارهای محرمانه</Typography.Text></div>
          <div className="muted" style={{ fontSize: 12, marginBottom: 6 }}>در نشانی، سرآیندها، بدنه یا پاکت SOAP کار با {"{{secret.نام}}"} خوانده می‌شوند.</div>
          {pairs("values", "wsPassword", /^[A-Za-z_][A-Za-z0-9_]{0,39}$/, "حرف لاتین، عدد و _ (با حرف شروع شود)")}
          <div style={{ marginTop: 16 }}><Typography.Text strong>گواهی کارخواه (TLS دوطرفه)</Typography.Text></div>
          {current?.certificate && !pfx && (
            <div style={{ margin: "6px 0" }}>
              <Tag icon={<SafetyCertificateOutlined />}><span className="ltr">{current.certificate.subject}</span></Tag>
              <span className="muted" style={{ fontSize: 12 }}>اعتبار تا <DateText value={current.certificate.notAfter} withTime={false} /></span>
              <Form.Item name="removeCertificate" valuePropName="checked" noStyle><Checkbox style={{ marginInlineStart: 12 }}>حذف گواهی</Checkbox></Form.Item>
            </div>
          )}
          <Row gutter={12} align="middle" style={{ marginTop: 6 }}>
            <Col>
              <Upload accept=".pfx,.p12" showUploadList={false} beforeUpload={(f) => { readBase64(f).then((data) => setPfx({ name: f.name, data })); return false; }}>
                <Button icon={<UploadOutlined />}>{pfx ? pfx.name : current?.certificate ? "جایگزینی با فایل PFX" : "بارگذاری فایل PFX"}</Button>
              </Upload>
            </Col>
            {pfx && <Col flex={1}><Form.Item name="pfxPassword" noStyle><Input.Password className="ltr" placeholder="گذرواژهٔ فایل PFX" autoComplete="new-password" /></Form.Item></Col>}
          </Row>
          <Form.Item name="serverThumbprint" label="اثر انگشت گواهی سرور (اختیاری)" style={{ marginTop: 16 }}
            extra="SHA-256 گواهی سرور، برای سرویسی با گواهی خودامضا یا صادرشده از مرجع داخلی که سرور آن را نمی‌شناسد.">
            <Input className="ltr" placeholder="AB:CD:…" />
          </Form.Item>
          {current?.usedBy && current.usedBy.length > 0 && (
            <>
              <Typography.Text strong>فرایندهایی که آن را به کار می‌برند</Typography.Text>
              <ul style={{ marginTop: 6 }}>
                {current.usedBy.map((u) => (
                  <li key={u.processId}>
                    {u.name}
                    {u.versions.length > 0 && <span className="muted"> — نسخهٔ {u.versions.map((n) => faNum(n)).join("، ")}</span>}
                    {u.draft && <Tag style={{ marginInlineStart: 6 }}>پیش‌نویس</Tag>}
                  </li>
                ))}
              </ul>
            </>
          )}
        </Form>
      )}
    </Modal>
  );
}
