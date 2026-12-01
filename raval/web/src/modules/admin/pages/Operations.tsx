import { useState } from "react";
import { Alert, Button, Card, Checkbox, Col, Form, Input, InputNumber, Popconfirm, Row, Select, Space, Table, Tabs, Tag, Typography } from "antd";
import { ReloadOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useSearchParams } from "react-router";
import { api } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import { ErrorAlert, HEALTH, JsonView, Ltr, SettingsForm, TimeInput, When, bytes, run, timeRule, useRefresh } from "../shared";

export default function OperationsPage() {
  const { can, canAny } = useAuth();
  const [params, setParams] = useSearchParams();
  const items = [
    ...(can("health") ? [{ key: "health", label: "سلامت سامانه", children: <Health /> }] : []),
    ...(canAny(["backups", "health"]) ? [{ key: "backup", label: "پشتیبان‌گیری", children: <Backups /> }] : []),
    ...(canAny(["retention", "health"]) ? [{ key: "retention", label: "نگهداشت داده", children: <Retention /> }] : []),
    ...(can("manage_system") ? [
      { key: "storage", label: "فایل‌ها", children: <Storage /> },
      { key: "general", label: "تنظیمات عمومی", children: <General /> },
    ] : []),
  ];
  return (
    <div className="page">
      <PageHeader title="عملیات و پشتیبان" />
      <Tabs activeKey={params.get("tab") ?? items[0]?.key} onChange={(k) => setParams({ tab: k }, { replace: true })} destroyOnHidden items={items} />
    </div>
  );
}

function Health() {
  const q = useQuery({ queryKey: ["admin-health"], queryFn: () => api.get<any>("/admin/health"), refetchInterval: 30_000 });
  const d = q.data;
  return (
    <>
      <ErrorAlert error={q.error} />
      {d && (
        <>
          <Space wrap style={{ marginBottom: 12 }}>
            <Tag color={HEALTH[d.status]?.color} style={{ fontSize: 14, padding: "2px 10px" }}>وضعیت کلی: {HEALTH[d.status]?.label}</Tag>
            <span className="muted">نسخهٔ <Ltr>{d.version}</Ltr> · {d.machine} · روشن از {faNum(Math.round(d.uptimeSeconds / 3600))} ساعت پیش</span>
            <Button size="small" icon={<ReloadOutlined />} onClick={() => q.refetch()} loading={q.isFetching}>بررسی دوباره</Button>
          </Space>
          <Row gutter={[12, 12]}>
            {(d.checks as any[]).map((c) => (
              <Col key={c.key} xs={24} md={12} xl={8}>
                <Card size="small" title={<Space>{c.name}<Tag color={HEALTH[c.status]?.color}>{HEALTH[c.status]?.label}</Tag></Space>}
                  styles={{ header: { borderInlineStart: `4px solid ${c.status === "ok" ? "#52c41a" : c.status === "warning" ? "#faad14" : "#ff4d4f"}` } }}>
                  <Typography.Paragraph style={{ marginBottom: 4 }}>{c.message}</Typography.Paragraph>
                  {c.key === "db" && c.data && <span className="muted">PostgreSQL <Ltr>{c.data.version}</Ltr> · {faNum(c.data.connections)} اتصال</span>}
                  {c.key === "queue" && c.data && (
                    <div>{(c.data.lanes as any[]).filter((l) => l.due > 0 || l.failed > 0).map((l) => <Tag key={l.lane}>{l.lane}: {faNum(l.due)} در صف، {faNum(l.failed)} ناموفق</Tag>)}</div>
                  )}
                </Card>
              </Col>
            ))}
          </Row>
        </>
      )}
    </>
  );
}

const BACKUP_STATUS: Record<string, { label: string; color: string }> = {
  running: { label: "در حال ساخت", color: "processing" },
  ok: { label: "موفق", color: "green" },
  failed: { label: "ناموفق", color: "red" },
  deleted: { label: "حذف‌شده", color: "default" },
};

function Backups() {
  const { can } = useAuth();
  const q = useQuery({ queryKey: ["admin-backups"], queryFn: () => api.get<any>("/admin/backups"), refetchInterval: (query) => ((query.state.data as any)?.items ?? []).some((b: any) => b.status === "running") ? 3000 : 30_000 });
  const refresh = useRefresh();
  const [jobId, setJobId] = useState<string | null>(null);
  const d = q.data;
  return (
    <Row gutter={16}>
      <Col xs={24} xl={9}>
        {can("backups") && (
          <SettingsForm section="backup" title="زمان‌بندی">
            <Form.Item name="enabled" valuePropName="checked"><Checkbox>پشتیبان‌گیری شبانهٔ خودکار</Checkbox></Form.Item>
            <Form.Item name="at" label="ساعت (به وقت تهران)" rules={[timeRule]}><TimeInput /></Form.Item>
            <Form.Item name="keepDays" label="نگهداری (روز)"><InputNumber min={1} max={3650} /></Form.Item>
            <Form.Item name="path" label="پوشهٔ پشتیبان (خالی = پوشهٔ backups داده‌ها)" extra="بهتر است دیسک یا مسیر شبکهٔ دیگری باشد."><Input className="ltr" /></Form.Item>
          </SettingsForm>
        )}
        <Card size="small" title="بازیابی">
          <Typography.Paragraph>بازیابی روی سرور و با خط فرمان انجام می‌شود (سرویس روال متوقف می‌شود):</Typography.Paragraph>
          <pre className="ltr" style={{ background: "#f7f7f9", padding: 8, borderRadius: 6 }}>raval restore "&lt;backup.dump&gt;"</pre>
          <Typography.Paragraph type="secondary" style={{ marginBottom: 0 }}>کنار هر فایل پشتیبان یک فایل json با مشخصات آن است. فایل‌های پیوست در پوشهٔ blobs کنار پشتیبان‌ها نگهداری می‌شوند.</Typography.Paragraph>
        </Card>
      </Col>
      <Col xs={24} xl={15}>
        <Card size="small" title="پشتیبان‌ها"
          extra={can("backups") && (
            <Button type="primary" onClick={async () => { const r = await run(() => api.post<any>("/admin/backups/run"), "پشتیبان‌گیری در صف قرار گرفت.", () => refresh("admin-backups")); if (r) setJobId(r.jobId); }}>
              پشتیبان‌گیری اکنون
            </Button>
          )}>
          <ErrorAlert error={q.error} />
          {d && <Typography.Paragraph type="secondary">پوشه: <Ltr>{d.folder}</Ltr> · فضای آزاد: {bytes(d.freeBytes)} · <Ltr>{d.pgDump}</Ltr></Typography.Paragraph>}
          {jobId && <Alert type="info" showIcon closable onClose={() => setJobId(null)} title="پشتیبان‌گیری آغاز شد؛ وضعیت در فهرست زیر به‌روز می‌شود." style={{ marginBottom: 8 }} />}
          <Table size="small" rowKey="id" loading={q.isLoading} dataSource={d?.items ?? []} pagination={{ pageSize: 15, hideOnSinglePage: true }}
            expandable={{ rowExpandable: (b: any) => !!b.error, expandedRowRender: (b: any) => <Alert type="error" title={b.error} /> }}
            columns={[
              { title: "زمان", render: (_, b: any) => <When value={b.startedAt} /> },
              { title: "نوع", dataIndex: "kind", render: (k) => (k === "manual" ? "دستی" : "شبانه") },
              { title: "وضعیت", render: (_, b: any) => <Tag color={BACKUP_STATUS[b.status]?.color}>{BACKUP_STATUS[b.status]?.label}</Tag> },
              { title: "حجم", render: (_, b: any) => bytes(b.sizeBytes) },
              { title: "فایل‌های تازه", render: (_, b: any) => (b.blobsCopied === null ? "—" : `${faNum(b.blobsCopied)} (${bytes(b.blobsBytes)})`) },
              { title: "مدت", render: (_, b: any) => (b.durationMs ? `${faNum(Math.round(b.durationMs / 1000))} ثانیه` : "—") },
              { title: "فایل", render: (_, b: any) => b.fileName && <Ltr>{b.fileName}</Ltr> },
              {
                title: "",
                width: 70,
                render: (_, b: any) => can("backups") && b.status === "ok" && (
                  <Popconfirm title="فایل این پشتیبان حذف شود؟" onConfirm={() => run(() => api.del(`/admin/backups/${b.id}`), "حذف شد.", () => refresh("admin-backups"))}>
                    <Button size="small" type="link" danger>حذف</Button>
                  </Popconfirm>
                ),
              },
            ]} />
        </Card>
      </Col>
    </Row>
  );
}

function Retention() {
  const { can } = useAuth();
  const q = useQuery({ queryKey: ["retention-status"], queryFn: () => api.get<any>("/admin/retention/status") });
  const refresh = useRefresh();
  return (
    <Row gutter={16}>
      <Col xs={24} xl={12}>
        {can("retention") && (
          <SettingsForm section="retention" title="مدت نگهداری (روز؛ ۰ = همیشه)">
            <Form.Item name="jobsDoneDays" label="کارهای انجام‌شدهٔ صف"><InputNumber min={0} /></Form.Item>
            <Form.Item name="jobsFailedDays" label="کارهای ناموفق صف"><InputNumber min={0} /></Form.Item>
            <Form.Item name="notificationsDays" label="اعلان‌ها"><InputNumber min={0} /></Form.Item>
            <Form.Item name="aiUsageDays" label="سابقهٔ مصرف هوش مصنوعی"><InputNumber min={0} /></Form.Item>
            <Form.Item name="auditYears" label="رویدادنگار (سال؛ ۰ = همیشه، پیشنهاد برای بانک‌ها)"
              extra="رویدادهای قدیمی‌تر پیش از حذف در پوشهٔ پشتیبان بایگانی و نقطهٔ بازرسی زنجیره ثبت می‌شود.">
              <InputNumber min={0} max={50} />
            </Form.Item>
          </SettingsForm>
        )}
      </Col>
      <Col xs={24} xl={12}>
        <Card size="small" title="اجرای پاک‌سازی" extra={can("retention") && <Button onClick={() => run(() => api.post("/admin/retention/run"), "پاک‌سازی در صف قرار گرفت.", () => setTimeout(() => refresh("retention-status"), 3000))}>اجرا اکنون</Button>}>
          <ErrorAlert error={q.error} />
          {q.data?.lastRun ? (
            <>
              <Typography.Paragraph>آخرین اجرا: <When value={q.data.lastRun.finishedAt} /> <Tag>{q.data.lastRun.status}</Tag></Typography.Paragraph>
              {q.data.lastRun.result && <JsonView value={q.data.lastRun.result} />}
              {q.data.lastRun.lastError && <Alert type="error" title={q.data.lastRun.lastError} />}
            </>
          ) : (
            <Typography.Paragraph type="secondary">هنوز اجرا نشده است (هر شب ساعت ۰۳:۳۰ اجرا می‌شود).</Typography.Paragraph>
          )}
          <Table size="small" rowKey="table" dataSource={q.data?.sizes ?? []} pagination={false} style={{ marginTop: 12 }}
            columns={[{ title: "جدول", dataIndex: "table", render: (v) => <Ltr>{v}</Ltr> }, { title: "ردیف‌ها", dataIndex: "rows", render: (v) => faNum(v) }]} />
        </Card>
      </Col>
    </Row>
  );
}

function Storage() {
  return (
    <SettingsForm section="storage" title="بارگذاری فایل"
      transformIn={(v) => ({ ...v, blockedExtensions: v.blockedExtensions ?? [] })}>
      <Form.Item name="maxUploadMb" label="بیشترین حجم هر فایل (مگابایت)"><InputNumber min={1} max={10240} /></Form.Item>
      <Form.Item name="blockedExtensions" label="پسوندهای ممنوع">
        <Select mode="tags" tokenSeparators={[",", " ", "،"]} className="ltr" />
      </Form.Item>
      <Form.Item name="antivirusCommand" label="فرمان ضدویروس ({file} جایگزین می‌شود؛ خروجی ۰ = پاک)">
        <Input className="ltr" placeholder={'"C:\\Program Files\\Windows Defender\\MpCmdRun.exe" -Scan -ScanType 3 -File {file} -DisableRemediation'} />
      </Form.Item>
    </SettingsForm>
  );
}

function General() {
  return (
    <SettingsForm section="general" title="سازمان">
      <Form.Item name="orgName" label="نام سازمان" rules={[{ required: true }]}><Input /></Form.Item>
      <Form.Item name="orgNameEn" label="نام لاتین (در برنامهٔ احراز هویت)"><Input className="ltr" /></Form.Item>
      <Form.Item name="publicUrl" label="نشانی عمومی سامانه (در ایمیل‌ها)" rules={[{ type: "url", message: "نشانی کامل مانند https://raval.bank.local" }]}><Input className="ltr" placeholder="https://raval.bank.local" /></Form.Item>
      <Form.Item name="supportContact" label="تماس پشتیبانی"><Input /></Form.Item>
      <Form.Item name="loginMessage" label="پیام صفحهٔ ورود"><Input.TextArea rows={2} /></Form.Item>
    </SettingsForm>
  );
}
