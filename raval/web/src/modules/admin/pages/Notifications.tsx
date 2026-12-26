import { useEffect, useMemo, useState } from "react";
import { Alert, Button, Card, Checkbox, Col, Drawer, Form, Input, InputNumber, Popconfirm, Radio, Row, Select, Space, Table, Tabs, Tag, Typography, message } from "antd";
import { useQuery } from "@tanstack/react-query";
import { useSearchParams } from "react-router";
import { api } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import { formatJalali } from "@/lib/jalali";
import { ErrorAlert, SecretInput, SettingsForm, When, run, timeRule, TimeInput, useRefresh } from "../shared";

export default function NotificationsPage() {
  const [params, setParams] = useSearchParams();
  return (
    <div className="page">
      <PageHeader title="اعلان‌ها" />
      <Tabs activeKey={params.get("tab") ?? "delivery"} onChange={(k) => setParams({ tab: k }, { replace: true })} destroyOnHidden items={[
        { key: "delivery", label: "ایمیل و پیامک", children: <Delivery /> },
        { key: "templates", label: "قالب‌ها", children: <Templates /> },
        { key: "test", label: "ارسال آزمایشی", children: <TestSend /> },
        { key: "log", label: "گزارش ارسال", children: <Log /> },
      ]} />
    </div>
  );
}

function Delivery() {
  return (
    <Row gutter={16}>
      <Col xs={24} xl={14}>
        <SettingsForm section="notifications" title="ایمیل (SMTP) و درگاه پیامک">
          <Form.Item name="emailEnabled" valuePropName="checked"><Checkbox>ارسال ایمیل</Checkbox></Form.Item>
          <Row gutter={12}>
            <Col xs={24} md={12}><Form.Item name="smtpHost" label="سرور SMTP"><Input className="ltr" placeholder="mail.bank.local" /></Form.Item></Col>
            <Col xs={12} md={6}><Form.Item name="smtpPort" label="درگاه"><InputNumber min={1} max={65535} /></Form.Item></Col>
            <Col xs={12} md={6}><Form.Item name="smtpSsl" valuePropName="checked" label="رمزنگاری"><Checkbox>SSL/TLS</Checkbox></Form.Item></Col>
            <Col xs={24} md={12}><Form.Item name="smtpUser" label="نام کاربری SMTP"><Input className="ltr" /></Form.Item></Col>
            <Col xs={24} md={12}><Form.Item name="smtpPassword" label="گذرواژهٔ SMTP"><SecretInput /></Form.Item></Col>
            <Col xs={24} md={12}><Form.Item name="fromAddress" label="نشانی فرستنده"><Input className="ltr" placeholder="raval@bank.local" /></Form.Item></Col>
            <Col xs={24} md={12}><Form.Item name="fromName" label="نام فرستنده"><Input /></Form.Item></Col>
          </Row>
          <Form.Item name="smsEnabled" valuePropName="checked"><Checkbox>ارسال پیامک</Checkbox></Form.Item>
          <Form.Item name="smsUrlTemplate" label="نشانی درگاه پیامک" extra="{mobile}، {text} و {apikey} جایگزین می‌شوند.">
            <Input className="ltr" placeholder="https://sms.bank.local/send?to={mobile}&text={text}&key={apikey}" />
          </Form.Item>
          <Row gutter={12}>
            <Col xs={12} md={8}><Form.Item name="smsMethod" label="روش"><Select options={[{ value: "GET", label: "GET" }, { value: "POST", label: "POST" }]} /></Form.Item></Col>
            <Col xs={24} md={16}><Form.Item name="smsApiKey" label="کلید درگاه پیامک"><SecretInput /></Form.Item></Col>
          </Row>
        </SettingsForm>
      </Col>
      <Col xs={24} xl={10}>
        <SettingsForm section="notify_delivery" title="جزئیات ارسال">
          <Form.Item name="smsBodyTemplate" label="بدنهٔ درخواست POST پیامک (اختیاری)"><Input.TextArea rows={2} className="ltr" placeholder='{"to":"{mobile}","message":"{text}"}' /></Form.Item>
          <Form.Item name="smsContentType" label="نوع بدنه">
            <Radio.Group options={[{ value: "application/x-www-form-urlencoded", label: "فرم" }, { value: "application/json", label: "JSON" }]} />
          </Form.Item>
          <Form.Item name="smsApiKeyHeader" label="سرآیند کلید (اختیاری)"><Input className="ltr" placeholder="X-API-Key" /></Form.Item>
          <Form.Item name="smsSuccessText" label="متن نشانهٔ موفقیت در پاسخ درگاه (اختیاری)"><Input className="ltr" /></Form.Item>
          <Form.Item name="smsMaxLength" label="بیشترین طول پیامک"><InputNumber min={20} max={2000} /></Form.Item>
          <Space wrap>
            <Form.Item name="smsQuietStart" label="بدون پیامک از" rules={[{ ...timeRule, required: false }]}><TimeInput /></Form.Item>
            <Form.Item name="smsQuietEnd" label="تا" rules={[{ ...timeRule, required: false }]}><TimeInput /></Form.Item>
          </Space>
          <Form.Item name="emailFooter" label="پانوشت ایمیل"><Input /></Form.Item>
          <Space wrap>
            <Form.Item name="emailAttachments" valuePropName="checked" label="فایل گزارش‌های زمان‌بندی‌شده"
              tooltip="در ارسال‌هایی که پیوست را خواسته‌اند؛ خاموش: ایمیل فقط پیوند فایل را دارد.">
              <Checkbox>پیوست به ایمیل</Checkbox>
            </Form.Item>
            <Form.Item name="emailAttachmentMaxMb" label="سقف پیوست (مگابایت)"><InputNumber min={1} max={50} /></Form.Item>
          </Space>
          <Form.Item name="timeoutSeconds" label="مهلت ارسال (ثانیه)"><InputNumber min={5} max={120} /></Form.Item>
        </SettingsForm>
      </Col>
    </Row>
  );
}

const SAMPLE: Record<string, string> = {
  title: "درخواست وام شمارهٔ ۱۴۰۵-۱۲", body: "پرونده برای تأیید شما ارسال شد.", link: "https://raval.bank.local/tasks/12", name: "زهرا نوری",
  username: "z.nouri", org: "بانک نمونه", app: "روال", kind: "task.assigned", date: "۱۴۰۵/۰۹/۱۰ ۱۰:۳۰",
};
const render = (t?: string) => (t ?? "").replace(/\{\{\s*([\w.]+)\s*\}\}/g, (_, k) => SAMPLE[k] ?? "");

function Templates() {
  const q = useQuery({ queryKey: ["notification-templates"], queryFn: () => api.get<any>("/admin/notifications/templates") });
  const [editing, setEditing] = useState<any | null>(null);
  const refresh = useRefresh();
  return (
    <>
      <Space style={{ marginBottom: 12 }}>
        <Select placeholder="افزودن قالب برای…" style={{ width: 320 }} value={null}
          onChange={(k) => setEditing({ kind: k, name: (q.data?.kinds ?? []).find((x: any) => x.kind === k)?.name, email: true, sms: false, mandatory: false })}
          options={(q.data?.kinds ?? []).map((k: any) => ({ value: k.kind, label: k.name ? `${k.name} (${k.kind})` : k.kind }))} />
      </Space>
      <ErrorAlert error={q.error} />
      <Table size="small" rowKey="kind" loading={q.isLoading} dataSource={q.data?.templates ?? []} pagination={false}
        columns={[
          { title: "نوع اعلان", render: (_, t: any) => <>{t.name ?? t.kind}<div className="muted ltr" style={{ fontSize: 12 }}>{t.kind}</div></> },
          { title: "پیش‌فرض", render: (_, t: any) => <>{t.email && <Tag>ایمیل</Tag>}{t.sms && <Tag>پیامک</Tag>}{t.mandatory && <Tag color="red">اجباری</Tag>}</> },
          { title: "موضوع ایمیل", dataIndex: "emailSubject", render: (v) => v ?? <span className="muted">از قالب پیش‌فرض</span> },
          { title: "تغییر", render: (_, t: any) => <When value={t.updatedAt} /> },
          {
            title: "",
            width: 150,
            render: (_, t: any) => (
              <Space>
                <Button size="small" onClick={() => setEditing(t)}>ویرایش</Button>
                {t.kind !== "*" && (
                  <Popconfirm title="قالب حذف شود؟ قالب پیش‌فرض به کار می‌رود." onConfirm={() => run(() => api.del(`/admin/notifications/templates/${encodeURIComponent(t.kind)}`), "حذف شد.", () => refresh("notification-templates"))}>
                    <Button size="small" danger>حذف</Button>
                  </Popconfirm>
                )}
              </Space>
            ),
          },
        ]} />
      <TemplateEditor template={editing} onClose={() => setEditing(null)} onSaved={() => { setEditing(null); refresh("notification-templates"); }} />
    </>
  );
}

function TemplateEditor({ template, onClose, onSaved }: { template: any | null; onClose: () => void; onSaved: () => void }) {
  const [form] = Form.useForm();
  const values = Form.useWatch([], form) ?? {};
  useEffect(() => {
    if (template) form.setFieldsValue({ name: template.name, email: template.email, sms: template.sms, mandatory: template.mandatory, emailSubject: template.emailSubject, emailBody: template.emailBody, smsText: template.smsText });
  }, [template]);
  const save = (v: any) => run(() => api.put(`/admin/notifications/templates/${encodeURIComponent(template.kind)}`, v), "قالب ذخیره شد.", onSaved);
  const vars = useMemo(() => Object.keys(SAMPLE).map((k) => `{{${k}}}`).join("  "), []);
  return (
    <Drawer title={template ? `قالب «${template.name ?? template.kind}»` : ""} open={!!template} onClose={onClose} size={760} destroyOnHidden
      extra={<Button type="primary" onClick={() => form.submit()}>ذخیره</Button>}>
      <Alert type="info" showIcon style={{ marginBottom: 12 }} title={<>متغیرها: <span className="ltr">{vars}</span> و داده‌های اعلان با <span className="ltr">{"{{data.نام}}"}</span></>} />
      <Form form={form} layout="vertical" onFinish={save}>
        <Form.Item name="name" label="نام نمایشی"><Input /></Form.Item>
        <Space wrap>
          <Form.Item name="email" valuePropName="checked"><Checkbox>ایمیل به‌طور پیش‌فرض</Checkbox></Form.Item>
          <Form.Item name="sms" valuePropName="checked"><Checkbox>پیامک به‌طور پیش‌فرض</Checkbox></Form.Item>
          <Form.Item name="mandatory" valuePropName="checked"><Checkbox>اجباری (کاربر نمی‌تواند خاموش کند)</Checkbox></Form.Item>
        </Space>
        <Form.Item name="emailSubject" label="موضوع ایمیل"><Input placeholder="{{title}}" /></Form.Item>
        <Form.Item name="emailBody" label="متن ایمیل"><Input.TextArea rows={5} placeholder={"{{name}} گرامی،\n{{body}}\n{{link}}"} /></Form.Item>
        <Form.Item name="smsText" label="متن پیامک"><Input.TextArea rows={2} placeholder="{{app}}: {{title}}" /></Form.Item>
      </Form>
      <Card size="small" title="پیش‌نمایش با دادهٔ نمونه">
        <Typography.Paragraph strong>{render(values.emailSubject || "{{title}}")}</Typography.Paragraph>
        <Typography.Paragraph style={{ whiteSpace: "pre-wrap" }}>{render(values.emailBody || "{{name}} گرامی،\n\n{{body}}\n\n{{link}}")}</Typography.Paragraph>
        <Typography.Text type="secondary">پیامک: {render(values.smsText || "{{app}}: {{title}}")}</Typography.Text>
      </Card>
    </Drawer>
  );
}

function TestSend() {
  const [result, setResult] = useState<any>(null);
  const [form] = Form.useForm();
  return (
    <Row gutter={16}>
      <Col xs={24} lg={12}>
        <Card size="small" title="ارسال مستقیم به یک نشانی">
          <Form form={form} layout="vertical" initialValues={{ channel: "email" }} onFinish={async (v) => setResult(await run(() => api.post("/admin/notifications/test", v)))}>
            <Form.Item name="channel"><Radio.Group options={[{ value: "email", label: "ایمیل" }, { value: "sms", label: "پیامک" }]} /></Form.Item>
            <Form.Item name="to" label="گیرنده" rules={[{ required: true }]}><Input className="ltr" placeholder="ops@bank.local یا 0912…" /></Form.Item>
            <Form.Item name="text" label="متن (اختیاری)"><Input.TextArea rows={2} /></Form.Item>
            <Button type="primary" htmlType="submit">ارسال</Button>
          </Form>
          {result && (
            <Alert style={{ marginTop: 12 }} type={result.ok ? "success" : "error"} showIcon
              title={result.ok ? `ارسال شد (${faNum(result.ms)} میلی‌ثانیه)` : `ارسال نشد: ${result.error}`} />
          )}
        </Card>
      </Col>
      <Col xs={24} lg={12}>
        <Card size="small" title="اعلان آزمایشی برای خودم">
          <Typography.Paragraph>
            یک اعلان واقعی از مسیر صف برای خودتان فرستاده می‌شود و با هر راهی که روشن است — هر چه ترجیحات شما باشد، در ساعت‌های سکوت هم — به ایمیل و شمارهٔ همراه نمایهٔ شما هم می‌رسد.
          </Typography.Paragraph>
          <Button onClick={async () => {
            // the server says where it goes, and which channel that is on cannot reach you
            const r = await run(() => api.post<{ complete: boolean; message: string }>("/admin/notifications/test-me"));
            if (r?.complete) message.success(r.message);
            else if (r) message.warning(r.message);
          }}>ارسال اعلان آزمایشی</Button>
        </Card>
      </Col>
    </Row>
  );
}

function Log() {
  const [status, setStatus] = useState("");
  const [channel, setChannel] = useState("");
  const [page, setPage] = useState(1);
  const q = useQuery({ queryKey: ["notification-log", status, channel, page], queryFn: () => api.get<any>("/admin/notifications/deliveries", { status, channel, page, pageSize: 50 }) });
  const STATUS: Record<string, { label: string; color: string }> = { sent: { label: "ارسال شد", color: "green" }, failed: { label: "ناموفق", color: "red" }, skipped: { label: "رد شد", color: "default" } };
  return (
    <>
      <Space wrap style={{ marginBottom: 12 }}>
        <Select value={status} onChange={(v) => { setStatus(v); setPage(1); }} style={{ width: 140 }} options={[{ value: "", label: "همهٔ وضعیت‌ها" }, { value: "sent", label: "ارسال شد" }, { value: "failed", label: "ناموفق" }]} />
        <Select value={channel} onChange={(v) => { setChannel(v); setPage(1); }} style={{ width: 140 }} options={[{ value: "", label: "همهٔ کانال‌ها" }, { value: "email", label: "ایمیل" }, { value: "sms", label: "پیامک" }]} />
        {(q.data?.lastDay ?? []).map((s: any) => <Tag key={`${s.channel}${s.status}`}>{s.channel === "sms" ? "پیامک" : "ایمیل"} {STATUS[s.status]?.label}: {faNum(s.count)}</Tag>)}
      </Space>
      <ErrorAlert error={q.error} />
      <Table size="small" rowKey={(r: any) => `${r.notificationId}${r.channel}`} loading={q.isLoading} dataSource={q.data?.page?.items ?? []}
        pagination={{ current: page, pageSize: 50, total: q.data?.page?.total ?? 0, onChange: setPage, showSizeChanger: false }}
        columns={[
          { title: "زمان", render: (_, r: any) => formatJalali(r.updatedAt, true) },
          { title: "گیرنده", render: (_, r: any) => <>{r.userName}<div className="muted ltr" style={{ fontSize: 12 }}>{r.target}</div></> },
          { title: "اعلان", render: (_, r: any) => <>{r.title}<div className="muted ltr" style={{ fontSize: 12 }}>{r.kind}</div></> },
          { title: "کانال", dataIndex: "channel", render: (c) => (c === "sms" ? "پیامک" : "ایمیل") },
          { title: "وضعیت", render: (_, r: any) => <><Tag color={STATUS[r.status]?.color}>{STATUS[r.status]?.label}</Tag>{r.attempts > 1 && <span className="muted">{faNum(r.attempts)} تلاش</span>}</> },
          { title: "خطا", dataIndex: "lastError", ellipsis: true },
        ]} />
    </>
  );
}
