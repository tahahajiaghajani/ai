import { useState, type ReactNode } from "react";
import { Alert, Button, Card, Checkbox, Col, Descriptions, Form, Input, InputNumber, Popconfirm, Radio, Row, Select, Space, Table, Tabs, Tag, Tooltip, Typography, Upload, message, theme } from "antd";
import { DeleteOutlined, ReloadOutlined, UploadOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { Link, useSearchParams } from "react-router";
import { api } from "@/app/api";
import { useAuth } from "@/app/auth";
import { isWeb } from "@/app/edition";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import { TIER_LABELS } from "@/modules/ai/labels";
import { ErrorAlert, HARDWARE_TIERS, HEALTH, JsonView, Ltr, SettingsForm, TimeInput, When, bytes, run, timeRule, useRefresh } from "../shared";
import { guidePath } from "../guide";
import { useMayRestore } from "../QuickStart";
import { DownloadButton, ExportButton, LastRestore, PACKAGE_KINDS, RestoreFromFile } from "./PackageRestore";

export default function OperationsPage() {
  const { can, canAny } = useAuth();
  const [params, setParams] = useSearchParams();
  const web = isWeb();
  const items = [
    ...(can("health") ? [{ key: "health", label: "سلامت سامانه", children: <Health /> }] : []),
    // settings section «monitoring» (server: MonitoringSettings, Perm.ManageSystem)
    ...(can("manage_system") ? [{ key: "monitoring", label: "پایش و هشدار", children: <Monitoring /> }] : []),
    ...(canAny(["backups", "health"]) ? [{ key: "backup", label: "پشتیبان‌گیری", children: web ? <WebBackups /> : <Backups /> }] : []),
    // the master key's escrow (server: KeyEscrowService): its status for manage_system and health, taking and testing for system administrators
    // (the web edition's key is a variable of its host, and it has no machine of its own)
    ...(!web && canAny(["manage_system", "health"]) ? [{ key: "key", label: "کلید اصلی", children: <MasterKey /> }] : []),
    // the hardware tier (server: HardwareTierService): shown for manage_system and health, changed by manage_system
    ...(!web && canAny(["manage_system", "health"]) ? [{ key: "hardware", label: "سخت‌افزار", children: <Hardware /> }] : []),
    ...(canAny(["retention", "health"]) ? [{ key: "retention", label: "نگهداشت داده", children: <Retention /> }] : []),
    // the settings sections «storage», «general», «forms», «documents», «reports» and «database» (server: Perm.ManageSystem)
    ...(can("manage_system") ? [
      { key: "storage", label: "فایل‌ها", children: <Storage /> },
      { key: "general", label: "تنظیمات عمومی", children: <General /> },
      { key: "forms", label: "فرم‌ها", children: <FormsSettings /> },
      { key: "documents", label: "اسناد", children: <DocumentsSettings /> },
      { key: "reports", label: "گزارش‌ها", children: <ReportsSettings /> },
      { key: "database", label: "پایگاه داده", children: <DatabaseLimits /> },
    ] : []),
  ];
  return (
    <div className="page">
      <PageHeader title="عملیات و پشتیبان" />
      <Tabs activeKey={params.get("tab") ?? items[0]?.key} onChange={(k) => setParams({ tab: k }, { replace: true })} destroyOnHidden items={items} />
    </div>
  );
}

/** A command or an address to copy, on the theme's fill; a long one scrolls inside its card. */
function Command({ children, last }: { children: ReactNode; last?: boolean }) {
  const { token } = theme.useToken();
  return (
    <pre className="ltr" style={{ background: token.colorFillTertiary, padding: 8, borderRadius: token.borderRadiusSM, overflowX: "auto", ...(last ? { marginBottom: 0 } : {}) }}>
      {children}
    </pre>
  );
}

function Health() {
  const { token } = theme.useToken();
  const q = useQuery({ queryKey: ["admin-health"], queryFn: () => api.get<any>("/admin/health"), refetchInterval: 30_000 });
  const d = q.data;
  return (
    <>
      <Alerts />
      <ErrorAlert error={q.error} />
      {d && (
        <>
          <Space wrap style={{ marginBottom: 12 }}>
            <Tag color={HEALTH[d.status]?.color} style={{ fontSize: 14, padding: "2px 10px" }}>وضعیت کلی: {HEALTH[d.status]?.label}</Tag>
            <span className="muted">نسخهٔ <Ltr>{d.version}</Ltr>{!isWeb() && <> · {d.machine} · روشن از {faNum(Math.round(d.uptimeSeconds / 3600))} ساعت پیش</>}</span>
            <Button size="small" icon={<ReloadOutlined />} onClick={() => q.refetch()} loading={q.isFetching}>بررسی دوباره</Button>
          </Space>
          <Row gutter={[12, 12]}>
            {(d.checks as any[]).map((c) => (
              <Col key={c.key} xs={24} md={12} xl={8}>
                <Card size="small" title={<Space>{c.name}<Tag color={HEALTH[c.status]?.color}>{HEALTH[c.status]?.label}</Tag></Space>}
                  styles={{ header: { borderInlineStart: `4px solid ${c.status === "ok" ? token.colorSuccess : c.status === "warning" ? token.colorWarning : token.colorError}` } }}>
                  <Typography.Paragraph style={{ marginBottom: 4 }}>{c.message}</Typography.Paragraph>
                  {c.key === "timer" && c.status !== "ok" && <Link to={guidePath("timer")}>راهنمای راه‌اندازی زمان‌بند</Link>}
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

/** Health alerts (server: HealthAlertService): open ones, and those told or resolved in the last week. */
function Alerts() {
  const q = useQuery({ queryKey: ["admin-alerts"], queryFn: () => api.get<any>("/admin/alerts"), refetchInterval: 60_000 });
  const items: any[] = q.data?.items ?? [];
  if (q.error) return <ErrorAlert error={q.error} />;
  if (!items.length) return null;
  return (
    <Card size="small" title="هشدارها" style={{ marginBottom: 12 }}>
      <Table size="small" rowKey="key" dataSource={items} pagination={{ pageSize: 10, hideOnSinglePage: true }} scroll={{ x: 720 }}
        columns={[
          {
            title: "وضعیت",
            width: 90,
            render: (_, a: any) => (a.severity === "ok" ? <Tag color="green">رفع شد</Tag> : <Tag color={HEALTH[a.severity]?.color}>{HEALTH[a.severity]?.label}</Tag>),
          },
          { title: "هشدار", render: (_, a: any) => <><div>{a.title}</div><div className="muted">{a.message}</div></> },
          { title: "از", render: (_, a: any) => <When value={a.since} /> },
          { title: "آخرین اعلان", render: (_, a: any) => (a.notifiedAt ? <When value={a.notifiedAt} /> : <span className="muted">هنوز اعلان نشده</span>) },
          { title: "آخرین بررسی", render: (_, a: any) => <><When value={a.checkedAt} /> {a.checkedBy && <span className="muted">({a.checkedBy})</span>}</> },
        ]} />
    </Card>
  );
}

/** Settings section «monitoring» (MonitoringSettings): the alerts and the thresholds the health checks share. */
function Monitoring() {
  return (
    <Row gutter={16}>
      <Col xs={24} xl={14}>
        <SettingsForm section="monitoring" title="هشدارهای خودکار">
          <Form.Item name="alertsEnabled" valuePropName="checked" style={{ marginBottom: 4 }}><Checkbox>هشدار به مدیرانی که کار از آن‌ها برمی‌آید</Checkbox></Form.Item>
          <Form.Item name="alertEmail" valuePropName="checked"><Checkbox>فرستادن هشدارها با ایمیل هم</Checkbox></Form.Item>
          <Space wrap size="large">
            <NumberItem name="repeatHours" label="یادآوری مشکلی که ادامه دارد (ساعت)" min={1} max={168} />
            <NumberItem name="queueStuckMinutes" label="انتظار کار در صف تا هشدار (دقیقه)" min={5} max={1440} />
            <NumberItem name="memoryPressureMinutes" label="کمبود حافظه تا هشدار (دقیقه)" min={1} max={1440} />
            <NumberItem name="aiDownMinutes" label="از کار افتادن هوش مصنوعی تا هشدار (دقیقه)" min={1} max={1440} />
            {/* the certificate and the disks of a server of one's own */}
            {!isWeb() && (
              <>
                <NumberItem name="certificateWarnDays" label="هشدار پیش از انقضای گواهی (روز)" min={7} max={365} />
                <NumberItem name="diskWarnPercent" label="کمترین فضای آزاد دیسک (درصد)" min={2} max={50} />
                <NumberItem name="diskWarnGb" label="کمترین فضای آزاد دیسک (گیگابایت)" min={2} max={10_000} />
              </>
            )}
          </Space>
        </SettingsForm>
      </Col>
      <Col xs={24} xl={10}>
        <Card size="small" title="نشانی‌های ابزارهای پایش">
          <Typography.Paragraph style={{ marginBottom: 4 }}>زنده بودن سرور و پایگاه داده (بدون ورود):</Typography.Paragraph>
          <Command>GET /api/health</Command>
          <Typography.Paragraph style={{ marginBottom: 4 }}>آمادهٔ پذیرش درخواست (برای توزیع‌کنندهٔ بار، بدون ورود):</Typography.Paragraph>
          <Command>GET /api/health/ready</Command>
          <Typography.Paragraph style={{ marginBottom: 4 }}>شاخص‌ها به قالب Prometheus، با توکن API یک حساب سرویس که «سلامت سامانه» دارد:</Typography.Paragraph>
          <Command last>GET /api/admin/metrics{"\n"}Authorization: Bearer rv_…</Command>
        </Card>
      </Col>
    </Row>
  );
}

/** The web edition's backup is its database's, taken where the database is: this says so, and where the steps are. */
function WebBackups() {
  return (
    <Card size="small" title="پشتیبان نسخهٔ وب" style={{ maxWidth: 760 }}>
      <Typography.Paragraph>
        همهٔ داده‌ها، فایل‌های پیوست هم، در پایگاه دادهٔ Supabase است؛ پشتیبان هم از همان‌جا گرفته می‌شود. پلن رایگان Supabase پشتیبان خودکار ندارد: هفته‌ای یک بار با <Ltr>pg_dump</Ltr> یک نسخه بگیرید.
      </Typography.Paragraph>
      <Typography.Paragraph>
        رمزهای ذخیره‌شده (کلید هوش مصنوعی، رمز ایمیل و …) فقط با همان مقدار <Ltr>APP_SECRET</Ltr> در Vercel باز می‌شوند؛ نسخه‌ای از آن را جدا از پشتیبان نگه دارید.
      </Typography.Paragraph>
      <Link to={guidePath("backup")}>راهنمای گرفتن و بازگرداندن پشتیبان</Link>
    </Card>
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
  // «خروجی کامل» and «بازگردانی از فایل» (PackageRestore.tsx): a system administrator who manages backups
  const mayRestore = useMayRestore();
  const [params, setParams] = useSearchParams();
  const startRestore = mayRestore ? (({ file: "file", demo: "demo" }) as const)[params.get("restore") ?? ""] : undefined;
  const q = useQuery({ queryKey: ["admin-backups"], queryFn: () => api.get<any>("/admin/backups"), refetchInterval: (query) => ((query.state.data as any)?.items ?? []).some((b: any) => b.status === "running") ? 3000 : 30_000 });
  const refresh = useRefresh();
  const [jobId, setJobId] = useState<string | null>(null);
  const d = q.data;
  return (
    <Row gutter={16}>
      <Col xs={24} xl={9}>
        {can("backups") && (
          <SettingsForm section="backup" title="زمان‌بندی" onSaved={() => refresh("admin-backups")}>
            <Form.Item name="enabled" valuePropName="checked"><Checkbox>پشتیبان‌گیری شبانهٔ خودکار</Checkbox></Form.Item>
            <Form.Item name="at" label="ساعت (به وقت تهران)" rules={[timeRule]}><TimeInput /></Form.Item>
            <Form.Item name="keepDays" label="نگهداری (روز)"><InputNumber min={1} max={3650} /></Form.Item>
            <BackupFolder d={d} />
            <Form.Item name="maxImportGb" label="بیشترین اندازهٔ فایل بازگردانی (گیگابایت)"><InputNumber min={1} max={10240} /></Form.Item>
          </SettingsForm>
        )}
        <Card size="small" title="بازیابی">
          <Typography.Paragraph>بازیابی روی سرور و با خط فرمان انجام می‌شود (سرویس روال متوقف می‌شود):</Typography.Paragraph>
          <Command>raval restore "&lt;backup.dump&gt;"</Command>
          <Typography.Paragraph>روی سرور دیگر، با نسخهٔ امانی کلید اصلی (زبانهٔ «کلید اصلی»):</Typography.Paragraph>
          <Command>raval restore "&lt;backup.dump&gt;" --key-file "&lt;raval-master-key.json&gt;"</Command>
          <Typography.Paragraph>فایل خروجی کامل (<Ltr>.ravbak</Ltr>) هم با «بازگردانی از فایل» یا با خط فرمان بازگردانده می‌شود:</Typography.Paragraph>
          <Command>raval export --out "&lt;file.ravbak&gt;"{"\n"}raval restore "&lt;file.ravbak&gt;"</Command>
          <Typography.Paragraph type="secondary" style={{ marginBottom: 0 }}>کنار هر فایل پشتیبان یک فایل json با مشخصات آن است. فایل‌های پیوست در پوشهٔ blobs کنار پشتیبان‌ها نگهداری می‌شوند.</Typography.Paragraph>
        </Card>
      </Col>
      <Col xs={24} xl={15}>
        <Card size="small" title="پشتیبان‌ها"
          extra={can("backups") && (
            <Space wrap>
              {mayRestore && <ExportButton />}
              {mayRestore && (
                <RestoreFromFile start={startRestore}
                  onClosed={() => setParams((p) => { p.delete("restore"); return p; }, { replace: true })} />
              )}
              <Button type="primary" onClick={async () => { const r = await run(() => api.post<any>("/admin/backups/run"), "پشتیبان‌گیری در صف قرار گرفت.", () => refresh("admin-backups")); if (r) setJobId(r.jobId); }}>
                پشتیبان‌گیری اکنون
              </Button>
            </Space>
          )}>
          <ErrorAlert error={q.error} />
          <LastRestore />
          {d && <Typography.Paragraph type="secondary">پوشه: <Ltr>{d.folder}</Ltr> · فضای آزاد: {bytes(d.freeBytes)} · <Ltr>{d.pgDump}</Ltr></Typography.Paragraph>}
          {d?.keyId && d.keyEscrowed === false && (
            <Alert type="warning" showIcon style={{ marginBottom: 8 }}
              title="از کلید اصلی نسخهٔ امانی گرفته نشده است: پشتیبان‌ها کلید را ندارند و روی سرور دیگری رمزهای ذخیره‌شده را بدون آن باز نمی‌کنند."
              action={<Link to="/admin/ops?tab=key">کلید اصلی</Link>} />
          )}
          {jobId && <Alert type="info" showIcon closable onClose={() => setJobId(null)} title="پشتیبان‌گیری آغاز شد؛ وضعیت در فهرست زیر به‌روز می‌شود." style={{ marginBottom: 8 }} />}
          {/* every column on one line, as wide as its values; the file's name takes what is left (cut in the middle, whole in a
              tooltip), and the actions are icons as wide as they are */}
          <Table size="small" rowKey="id" loading={q.isLoading} dataSource={d?.items ?? []} pagination={{ pageSize: 15, hideOnSinglePage: true }}
            // a failed backup's error opens under its row; with none, no column waits for one
            expandable={(d?.items ?? []).some((b: any) => b.error) ? { rowExpandable: (b: any) => !!b.error, expandedRowRender: (b: any) => <Alert type="error" title={b.error} /> } : undefined}
            columns={[
              { title: "زمان", ...ONE_LINE, render: (_, b: any) => <When value={b.startedAt} /> },
              { title: "نوع", ...ONE_LINE, dataIndex: "kind", render: (k) => (k === "manual" ? "دستی" : k === "export" ? PACKAGE_KINDS.export : "شبانه") },
              { title: "وضعیت", ...ONE_LINE, render: (_, b: any) => <Tag color={BACKUP_STATUS[b.status]?.color}>{BACKUP_STATUS[b.status]?.label}</Tag> },
              { title: "حجم", ...ONE_LINE, render: (_, b: any) => bytes(b.sizeBytes) },
              // their size in a tooltip: «۱۲٬۳۴۵ (۴٫۳ گیگابایت)» would take the file's name's room
              {
                title: "فایل‌های تازه",
                ...ONE_LINE,
                render: (_, b: any) => (b.blobsCopied === null ? "—" : <Tooltip title={bytes(b.blobsBytes)}><span>{faNum(b.blobsCopied)}</span></Tooltip>),
              },
              { title: "مدت", ...ONE_LINE, render: (_, b: any) => (b.durationMs ? `${faNum(Math.round(b.durationMs / 1000))} ثانیه` : "—") },
              {
                title: "فایل",
                // what is left of the table (a cell no wider than nothing grows to it, and its content is cut there), never so
                // little that the time and the kind go out of sight: a narrower box scrolls the table instead
                onCell: () => ({ style: { width: "100%", maxWidth: 0, minWidth: 120 } }),
                render: (_, b: any) => b.fileName && <BackupFileName name={b.fileName} />,
              },
              {
                title: "",
                ...ONE_LINE,
                // at the line's end (its left), where every row's «حذف» falls in the same place
                align: "left",
                render: (_, b: any) => can("backups") && b.status === "ok" && (
                  <Space size={0}>
                    {mayRestore && b.kind === "export" && b.exists && <DownloadButton id={b.id} />}
                    <Popconfirm title="فایل این پشتیبان حذف شود؟" onConfirm={() => run(() => api.del(`/admin/backups/${b.id}`), "حذف شد.", () => refresh("admin-backups"))}>
                      <Tooltip title="حذف">
                        <Button size="small" type="text" danger icon={<DeleteOutlined />}><span className="sr-only">حذف</span></Button>
                      </Tooltip>
                    </Popconfirm>
                  </Space>
                ),
              },
            ]} />
        </Card>
      </Col>
    </Row>
  );
}

/**
 * The backups folder of this server (server: BackupService.FolderOf): raval.json's paths.backups, shown and never changed
 * here — where the service writes, lists and deletes the dumps and exports (a network share too, with the service's
 * Windows account) is the machine's to choose, not the browser's or the database's. One an earlier version stored in these
 * settings is no longer used: shown until the section is saved.
 */
function BackupFolder({ d }: { d?: { folder?: string; machine?: string; earlierFolder?: string | null } }) {
  return (
    <Form.Item label={<>پوشهٔ پشتیبان (<Ltr>paths.backups</Ltr> در raval.json{d?.machine ? <> سرور <Ltr>{d.machine}</Ltr></> : null})</>}>
      {d?.folder && <Command last>{d.folder}</Command>}
      {d?.earlierFolder && (
        <Alert type="warning" showIcon style={{ marginTop: 8 }}
          title="این پوشه، که نسخهٔ پیشین در همین تنظیمات نگه می‌داشت، دیگر به کار نمی‌رود. اگر لازم است آن را در raval.json هر سرور بنویسید؛ با ذخیرهٔ این بخش از تنظیمات پاک می‌شود."
          description={<Command last>{d.earlierFolder}</Command>} />
      )}
    </Form.Item>
  );
}

/** A table column kept on one line, its title too (as wide as its values). */
const ONE_LINE = { onHeaderCell: () => ({ style: { whiteSpace: "nowrap" } }), onCell: () => ({ style: { whiteSpace: "nowrap" } }) } as const;

/**
 * A backup's file name on one line in the room its column has: cut in the middle, «raval-1405…142303.dump», so that its
 * end (the time and the kind, after the last «-») stays in sight next to the start every name shares; the whole name in a
 * tooltip.
 */
function BackupFileName({ name }: { name: string }) {
  const dash = name.lastIndexOf("-");
  const at = dash >= 0 ? dash + 1 : Math.max(name.lastIndexOf("."), 0);
  return (
    <Tooltip title={<span className="ltr">{name}</span>}>
      <span className="ltr backup-file-name" style={{ display: "flex", justifyContent: "flex-end", minWidth: 0, overflow: "hidden" }}>
        <span style={{ minWidth: 0, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{name.slice(0, at)}</span>
        {/* never gives way (shrunk by a fraction of a pixel it would show «…» too); in a box narrower than it, the box
            hides its start */}
        <span style={{ flexShrink: 0, whiteSpace: "nowrap" }}>{name.slice(at)}</span>
      </span>
    </Tooltip>
  );
}

/** Saves text as a file in the browser's downloads. */
function saveText(name: string, text: string) {
  const url = URL.createObjectURL(new Blob([text], { type: "application/json" }));
  const a = document.createElement("a");
  a.href = url;
  a.download = name;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 2000);
}

/**
 * The master key's escrow (server: KeyEscrowService). Backups never hold the key that opens the secrets stored in the
 * database; its escrow is the key encrypted with a passphrase, kept apart from them and given to `raval restore
 * --key-file` on other hardware. Everyone with the tab sees the status; a system administrator signed in here
 * (mayHold) takes and tests escrows. The server never keeps the file.
 */
function MasterKey() {
  const q = useQuery({ queryKey: ["key-escrow"], queryFn: () => api.get<any>("/admin/key-escrow") });
  const refresh = useRefresh();
  const d = q.data;
  const items: any[] = d?.items ?? [];
  const escrowed = items.some((e) => e.current);
  const done = () => refresh("key-escrow", "admin-health", "admin-backups");
  return (
    <Row gutter={16}>
      <Col xs={24} xl={14}>
        <ErrorAlert error={q.error} />
        {d && (
          <Card size="small" title="کلید اصلی" style={{ marginBottom: 12 }}>
            <Typography.Paragraph>شناسهٔ کلید فعلی: <Ltr>{d.keyId ?? "—"}</Ltr> · سرور <Ltr>{d.machine}</Ltr></Typography.Paragraph>
            {escrowed ? (
              <Alert type="success" showIcon title="از کلید فعلی نسخهٔ امانی گرفته شده است." />
            ) : (
              <Alert type="warning" showIcon title="از کلید فعلی نسخهٔ امانی گرفته نشده است."
                description="پشتیبان‌ها کلید اصلی را ندارند: بازیابی روی سرور دیگری رمزهای ذخیره‌شده (ورود دومرحله‌ای، Active Directory، ایمیل، پیامک و هوش مصنوعی) را فقط با نسخهٔ امانی باز می‌کند." />
            )}
          </Card>
        )}
        <Card size="small" title="نسخه‌های امانی">
          <Table size="small" rowKey="id" loading={q.isLoading} dataSource={items} pagination={{ pageSize: 10, hideOnSinglePage: true }}
            columns={[
              { title: "زمان", render: (_, e: any) => <When value={e.createdAt} /> },
              { title: "گیرنده", render: (_, e: any) => e.createdByName ?? "—" },
              { title: "از", render: (_, e: any) => (e.source === "web" ? "صفحهٔ مدیریت" : "خط فرمان") },
              { title: "سرور", render: (_, e: any) => (e.machine ? <Ltr>{e.machine}</Ltr> : "—") },
              { title: "یادداشت", render: (_, e: any) => e.note ?? "—" },
              { title: "کلید", render: (_, e: any) => (e.current ? <Tag color="green">کلید فعلی</Tag> : <Tag>کلید پیشین <Ltr>{e.keyId}</Ltr></Tag>) },
              {
                title: "آزمون",
                render: (_, e: any) => (e.verifiedAt
                  ? <><When value={e.verifiedAt} /> {e.verifiedByName && <span className="muted">({e.verifiedByName})</span>}</>
                  : <span className="muted">آزموده نشده</span>),
              },
            ]} />
        </Card>
      </Col>
      <Col xs={24} xl={10}>
        {d?.mayHold ? (
          <>
            <ExportEscrow min={d.minPassphrase} onDone={done} />
            <VerifyEscrow onDone={done} />
          </>
        ) : d && (
          <Alert type="info" showIcon style={{ marginBottom: 12 }} title="گرفتن و آزمودن نسخهٔ امانی فقط برای مدیر سامانه، با ورود از مرورگر، است." />
        )}
        <Card size="small" title="خط فرمان سرور">
          <Command last>
            {"raval key export --out E:\\Vault\\raval-master-key.json\nraval key verify E:\\Vault\\raval-master-key.json\n"}
            {"raval restore <backup> --key-file E:\\Vault\\raval-master-key.json"}
          </Command>
        </Card>
      </Col>
    </Row>
  );
}

/** A new escrow of the key in use: the passphrase twice and a note on where the file is kept; the file is downloaded. */
function ExportEscrow({ min, onDone }: { min: number; onDone: () => unknown }) {
  const [form] = Form.useForm();
  const [busy, setBusy] = useState(false);
  const submit = async (v: { passphrase: string; note?: string }) => {
    setBusy(true);
    const r = await run(() => api.post<any>("/admin/key-escrow/export", { passphrase: v.passphrase, note: v.note }),
      "نسخهٔ امانی ساخته شد؛ فایل و گذرواژه را جدا از پشتیبان‌ها نگه دارید.", onDone);
    setBusy(false);
    if (r) {
      saveText(r.fileName, JSON.stringify(r.file, null, 2));
      form.resetFields();
    }
  };
  return (
    <Card size="small" title="گرفتن نسخهٔ امانی" style={{ marginBottom: 12 }}>
      <Form form={form} name="escrowExport" layout="vertical" onFinish={submit}>
        <Form.Item name="passphrase" label="گذرواژهٔ فایل"
          rules={[{ required: true, message: "گذرواژه را وارد کنید." }, { min, message: `گذرواژه باید دست‌کم ${faNum(min)} نویسه باشد.` }]}>
          <Input.Password autoComplete="new-password" />
        </Form.Item>
        <Form.Item name="repeat" label="تکرار گذرواژه" dependencies={["passphrase"]}
          rules={[
            { required: true, message: "گذرواژه را دوباره وارد کنید." },
            ({ getFieldValue }) => ({
              validator: (_, v) => (!v || v === getFieldValue("passphrase") ? Promise.resolve() : Promise.reject(new Error("دو گذرواژه یکی نیستند."))),
            }),
          ]}>
          <Input.Password autoComplete="new-password" />
        </Form.Item>
        <Form.Item name="note" label="یادداشت (جای نگهداری فایل)"><Input maxLength={200} /></Form.Item>
        <Button type="primary" htmlType="submit" loading={busy}>گرفتن و دریافت فایل</Button>
      </Form>
    </Card>
  );
}

/** Opens an escrow file with its passphrase on the server: one of the key in use is recorded as tested. */
function VerifyEscrow({ onDone }: { onDone: () => unknown }) {
  const [form] = Form.useForm();
  const [file, setFile] = useState<{ name: string; text: string } | null>(null);
  const [result, setResult] = useState<any>(null);
  const [busy, setBusy] = useState(false);
  const submit = async (v: { passphrase: string }) => {
    if (!file) return;
    setBusy(true);
    const r = await run(() => api.post<any>("/admin/key-escrow/verify", { file: file.text, passphrase: v.passphrase }), undefined, onDone);
    setBusy(false);
    if (r) {
      setResult(r);
      form.resetFields();
    }
  };
  return (
    <Card size="small" title="آزمودن فایل نسخهٔ امانی" style={{ marginBottom: 12 }}>
      <Form form={form} name="escrowVerify" layout="vertical" onFinish={submit}>
        <Form.Item label="فایل" required>
          <Space>
            <Upload accept=".json,application/json" maxCount={1} showUploadList={false}
              beforeUpload={(f) => {
                f.text().then((text) => { setFile({ name: f.name, text }); setResult(null); });
                return false;
              }}>
              <Button icon={<UploadOutlined />}>انتخاب فایل</Button>
            </Upload>
            {file && <Ltr>{file.name}</Ltr>}
          </Space>
        </Form.Item>
        <Form.Item name="passphrase" label="گذرواژهٔ فایل" rules={[{ required: true, message: "گذرواژه را وارد کنید." }]}>
          <Input.Password autoComplete="off" />
        </Form.Item>
        <Button htmlType="submit" loading={busy} disabled={!file}>آزمودن</Button>
      </Form>
      {result && (result.current ? (
        <Alert type="success" showIcon style={{ marginTop: 12 }} title="فایل با این گذرواژه باز شد و کلید اصلی همین سرور را نگه می‌دارد." />
      ) : (
        <Alert type="warning" showIcon style={{ marginTop: 12 }}
          title={<>فایل باز شد اما کلید دیگری (شناسهٔ <Ltr>{result.keyId}</Ltr>) را نگه می‌دارد؛ پشتیبان‌هایی را باز می‌کند که با آن کلید گرفته شده‌اند.</>} />
      ))}
    </Card>
  );
}

const CPU_CLASSES: Record<string, string> = { mobile: "لپ‌تاپی", desktop: "رومیزی", server: "سرور", unknown: "نامعلوم" };
const GPU_CLASSES: Record<string, string> = {
  mobile: "لپ‌تاپی", discrete: "مجزا", integrated: "مجتمع", server: "نمایشگر مدیریتی سرور", virtual: "مجازی", unknown: "نامعلوم", none: "ندارد",
};
/** resources.profile's choices: auto and server decide from the hardware, the rest name a tier. */
const TIER_CHOICES: { value: string; label: string; hint: string }[] = [
  { value: "auto", label: "خودکار", hint: "از روی سخت‌افزار؛ لپ‌تاپ ردهٔ لپ‌تاپ می‌گیرد." },
  { value: "server", label: "سرور", hint: "از روی حافظه و پردازنده‌ها، حتی اگر دستگاه لپ‌تاپ به نظر برسد." },
  ...Object.entries(HARDWARE_TIERS).map(([value, label]) => ({ value, label, hint: "" })),
];
const choiceLabel = (v?: string | null) => TIER_CHOICES.find((c) => c.value === v)?.label ?? v ?? "—";

/** The hardware tier of this server (server: HardwareTierService): what was detected, why the tier, what each tier sizes,
 * and — for system administrators — the change of raval.json's resources.profile. */
function Hardware() {
  const q = useQuery({ queryKey: ["admin-hardware"], queryFn: () => api.get<any>("/admin/hardware") });
  const refresh = useRefresh();
  const d = q.data;
  const hw = d?.hardware;
  const gpus: any[] = hw?.gpus ?? [];
  return (
    <Row gutter={16}>
      <Col xs={24} xl={14}>
        <ErrorAlert error={q.error} />
        {d && (
          <Card size="small" title={<>ردهٔ سخت‌افزار سرور <Ltr>{d.machine}</Ltr></>} style={{ marginBottom: 12 }}>
            {d.pending && (
              <Alert type="warning" showIcon style={{ marginBottom: 12 }}
                title={`در raval.json «${choiceLabel(d.saved)}» ثبت شده و از راه‌اندازی دوبارهٔ سرویس روال به کار می‌رود.`} />
            )}
            {d.environment && (
              <Alert type="info" showIcon style={{ marginBottom: 12 }}
                title={<>رده را متغیر محیطی <Ltr>RAVAL_RESOURCES__PROFILE</Ltr> (<Ltr>{d.environment}</Ltr>) تعیین می‌کند.</>} />
            )}
            <Descriptions size="small" column={1} items={[
              { key: "tier", label: "رده در حال اجرا", children: <><Tag color="blue">{HARDWARE_TIERS[d.tier] ?? d.tier}</Tag> {d.source}</> },
              {
                key: "kind", label: "نوع دستگاه",
                children: <>{hw.kind.laptop ? <Tag color="orange">لپ‌تاپ</Tag> : <Tag>سرور یا رایانهٔ رومیزی</Tag>} {hw.kind.persian}</>,
              },
              { key: "auto", label: "پیشنهاد خودکار", children: `${HARDWARE_TIERS[d.auto] ?? d.auto} (با گزینهٔ «سرور»: ${HARDWARE_TIERS[d.server] ?? d.server})` },
              {
                key: "cpu", label: "پردازنده",
                children: <><Ltr>{hw.cpuName ?? "—"}</Ltr> ({CPU_CLASSES[hw.cpuClass] ?? hw.cpuClass}) · {faNum(hw.logicalCores)} منطقی / {faNum(hw.physicalCores)} فیزیکی</>,
              },
              { key: "ram", label: "حافظه", children: `${faNum(Math.round(hw.totalRamMb / 1024))} گیگابایت` },
              {
                key: "gpu", label: "گرافیک",
                children: gpus.length === 0 ? "ندارد" : gpus.map((g, i) => (
                  <div key={i}><Ltr>{g.name}</Ltr> ({GPU_CLASSES[g.class] ?? g.class}{g.totalMb > 0 ? `، ${faNum(g.totalMb)} مگابایت` : ""})</div>
                )),
              },
              {
                key: "body", label: "بدنه و باتری",
                children: `${d.chassis} · باتری: ${hw.battery ? "دارد" : "ندارد"}${hw.virtual ? " · ماشین مجازی" : ""}`,
              },
            ]} />
          </Card>
        )}
        <Card size="small" title="آنچه هر رده تعیین می‌کند">
          <Table size="small" rowKey="tier" loading={q.isLoading} dataSource={d?.tiers ?? []} pagination={false} scroll={{ x: true }} columns={[
            {
              title: "رده",
              render: (_, t: any) => <>{HARDWARE_TIERS[t.tier] ?? t.tier} {t.tier === d?.tier && <Tag color="blue">در حال اجرا</Tag>}{t.tier === d?.auto && <Tag>پیشنهاد خودکار</Tag>}</>,
            },
            { title: "اتصال پایگاه داده", render: (_, t: any) => faNum(t.dbPoolSize) },
            { title: "کارگر صف", render: (_, t: any) => faNum(t.workers) },
            { title: "اسلات هوش مصنوعی", render: (_, t: any) => faNum(t.aiSlots) },
            { title: "متن هر اسلات", render: (_, t: any) => faNum(t.aiContext) },
            { title: "رشته", render: (_, t: any) => faNum(t.aiThreads) },
            { title: "مدل", render: (_, t: any) => TIER_LABELS[t.modelTier] ?? t.modelTier },
            {
              title: "PostgreSQL",
              render: (_, t: any) => (t.fits ? <Tag color="green">آماده</Tag> : (
                <Tooltip title={`حداکثر اتصال PostgreSQL ${faNum(d?.maxConnections ?? 0)} است؛ این رده با «raval setup --profile ${t.tier}» روی سرور انتخاب می‌شود.`}>
                  <Tag color="orange">با raval setup</Tag>
                </Tooltip>
              )),
            },
          ]} />
        </Card>
      </Col>
      <Col xs={24} xl={10}>
        {d?.mayChange ? (
          <ChangeTier d={d} onDone={() => refresh("admin-hardware", "admin-resources")} />
        ) : d && (
          <Alert type="info" showIcon style={{ marginBottom: 12 }} title="تغییر رده فقط برای مدیر سامانه است." />
        )}
        <Card size="small" title="خط فرمان سرور">
          <Command last>
            {"raval hw\nraval hw --json\nraval setup --profile server"}
          </Command>
        </Card>
      </Col>
    </Row>
  );
}

/** A new resources.profile for raval.json; with the service it restarts at once, otherwise at the next start. */
function ChangeTier({ d, onDone }: { d: any; onDone: () => unknown }) {
  const [profile, setProfile] = useState<string>(d.saved ?? d.configured);
  const [restart, setRestart] = useState<boolean>(!!d.canRestart);
  const [busy, setBusy] = useState(false);
  const fits = (tier: string) => (d.tiers as any[]).find((t) => t.tier === tier)?.fits ?? true;
  const save = async () => {
    setBusy(true);
    const r = await run(() => api.put<any>("/admin/hardware/profile", { profile, restart: d.canRestart && restart }));
    setBusy(false);
    if (!r) return;
    message.success(r.restarting ? "ثبت شد؛ سرویس روال تا چند ثانیهٔ دیگر دوباره راه‌اندازی می‌شود."
      : r.pending ? "ثبت شد؛ از راه‌اندازی دوبارهٔ روال به کار می‌رود." : "ثبت شد.");
    await onDone();
  };
  return (
    <Card size="small" title="تغییر رده" style={{ marginBottom: 12 }}>
      <Radio.Group value={profile} onChange={(e) => setProfile(e.target.value)} disabled={!!d.environment} style={{ display: "flex", flexDirection: "column", gap: 6 }}>
        {TIER_CHOICES.map((c) => (
          <Radio key={c.value} value={c.value} disabled={c.value === "auto" ? !fits(d.auto) : c.value === "server" ? !fits(d.server) : !fits(c.value)}>
            {c.label}
            {c.value === "auto" && <span className="muted"> ({HARDWARE_TIERS[d.auto] ?? d.auto})</span>}
            {c.value === "server" && <span className="muted"> ({HARDWARE_TIERS[d.server] ?? d.server})</span>}
            {c.hint && <div className="muted" style={{ fontSize: 12 }}>{c.hint}</div>}
          </Radio>
        ))}
      </Radio.Group>
      {d.canRestart ? (
        <Checkbox checked={restart} onChange={(e) => setRestart(e.target.checked)} style={{ marginTop: 12 }}>
          پس از ثبت، سرویس روال دوباره راه‌اندازی شود (چند ثانیه در دسترس نیست)
        </Checkbox>
      ) : (
        <Typography.Paragraph type="secondary" style={{ marginTop: 12, marginBottom: 0 }}>
          روال این‌جا به‌صورت سرویس ویندوز اجرا نمی‌شود: رده از راه‌اندازی دوبارهٔ آن به کار می‌رود.
        </Typography.Paragraph>
      )}
      <div style={{ marginTop: 12 }}>
        {/* the choice already in raval.json can still be applied by a restart while it waits for one */}
        <Button type="primary" onClick={save} loading={busy}
          disabled={!!d.environment || (profile === (d.saved ?? d.configured) && !(d.pending && d.canRestart && restart))}>ثبت</Button>
      </div>
    </Card>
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
            <Form.Item name="jobsDoneDays" label="کارهای انجام‌شدهٔ صف"><InputNumber min={0} max={3650} /></Form.Item>
            <Form.Item name="jobsFailedDays" label="کارهای ناموفق صف"><InputNumber min={0} max={3650} /></Form.Item>
            <Form.Item name="notificationsDays" label="اعلان‌ها"><InputNumber min={0} max={3650} /></Form.Item>
            <Form.Item name="aiUsageDays" label="سابقهٔ مصرف هوش مصنوعی"><InputNumber min={0} max={3650} /></Form.Item>
            {/* the web edition has no folder to archive old events in, so it keeps them all */}
            {isWeb() ? (
              <Form.Item label="رویدادنگار"><Typography.Text type="secondary">همیشه نگه داشته می‌شود.</Typography.Text></Form.Item>
            ) : (
              <Form.Item name="auditYears" label="رویدادنگار (سال؛ ۰ = همیشه، پیشنهاد برای بانک‌ها)"
                extra="رویدادهای قدیمی‌تر پیش از حذف در پوشهٔ پشتیبان بایگانی و نقطهٔ بازرسی زنجیره ثبت می‌شود.">
                <InputNumber min={0} max={50} />
              </Form.Item>
            )}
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
  const refresh = useRefresh();
  return (
    <SettingsForm section="storage" title="بارگذاری فایل" onSaved={() => (isWeb() ? undefined : refresh("admin-antivirus"))}
      transformIn={(v) => ({ ...v, blockedExtensions: v.blockedExtensions ?? [] })}>
      <Form.Item name="maxUploadMb" label="بیشترین حجم هر فایل (مگابایت)"><InputNumber min={1} max={10240} /></Form.Item>
      <Form.Item name="blockedExtensions" label="پسوندهای ممنوع">
        <Select mode="tags" tokenSeparators={[",", " ", "،"]} className="ltr" />
      </Form.Item>
      {/* no antivirus runs in the web edition's container */}
      {!isWeb() && <Antivirus />}
    </SettingsForm>
  );
}

/**
 * The antivirus command of this server (server: AntivirusConfig): raval.json's storage.antivirusCommand, shown and never
 * changed here — the program the service runs on every upload is the machine's to choose, not the browser's or the
 * database's. One an earlier version stored in these settings is no longer run: shown until the section is saved.
 */
function Antivirus() {
  const q = useQuery({ queryKey: ["admin-antivirus"], queryFn: () => api.get<{ command: string | null; machine: string; earlier: string | null }>("/admin/antivirus") });
  const d = q.data;
  return (
    <Form.Item label={<>فرمان ضدویروس (<Ltr>storage.antivirusCommand</Ltr> در raval.json{d ? <> سرور <Ltr>{d.machine}</Ltr></> : null})</>}>
      <ErrorAlert error={q.error} />
      {d && (d.command ? <Command last>{d.command}</Command> : <Typography.Text type="secondary">تعیین نشده است؛ فایل‌ها بی اسکن پذیرفته می‌شوند.</Typography.Text>)}
      {d?.earlier && (
        <Alert type="warning" showIcon style={{ marginTop: 8 }}
          title="این فرمان، که نسخهٔ پیشین در همین تنظیمات نگه می‌داشت، دیگر اجرا نمی‌شود. اگر لازم است آن را در raval.json هر سرور بنویسید؛ با ذخیرهٔ این بخش از تنظیمات پاک می‌شود."
          description={<Command last>{d.earlier}</Command>} />
      )}
    </Form.Item>
  );
}

function General() {
  return (
    <SettingsForm section="general" title="سازمان">
      <Form.Item name="orgName" label="نام سازمان" rules={[{ required: true }]}><Input /></Form.Item>
      <Form.Item name="orgNameEn" label="نام لاتین (در برنامهٔ احراز هویت)"><Input className="ltr" /></Form.Item>
      <Form.Item name="publicUrl" label="نشانی عمومی سامانه (در ایمیل‌ها و QR چاپ‌ها)" rules={[{ type: "url", message: "نشانی کامل مانند https://raval.bank.local" }]}><Input className="ltr" placeholder="https://raval.bank.local" /></Form.Item>
      <Form.Item name="supportContact" label="تماس پشتیبانی"><Input /></Form.Item>
      <Form.Item name="loginMessage" label="پیام صفحهٔ ورود"><Input.TextArea rows={2} /></Form.Item>
    </SettingsForm>
  );
}

const required = [{ required: true, message: "مقدار لازم است." }];

/** A number the server needs (an emptied input would not be read as one), within the range the server uses. */
function NumberItem({ name, label, min, max, step, precision = 0 }: { name: string; label: string; min: number; max: number; step?: number; precision?: number }) {
  return (
    <Form.Item name={name} label={label} rules={required}>
      <InputNumber min={min} max={max} step={step} precision={precision} style={{ width: 160 }} />
    </Form.Item>
  );
}

/** Settings section «forms» (FormsSettings): how long after writing a comment on a record its author may change it. */
function FormsSettings() {
  return (
    <SettingsForm section="forms" title="فرم‌ها و رکوردها">
      <Card size="small" type="inner" title="نظرهای رکوردها" style={{ marginBottom: 16 }}>
        <NumberItem name="commentEditMinutes" label="مهلت ویرایش نظر پس از نوشتن آن (دقیقه؛ ۰ = ویرایش بسته است)" min={0} max={10_080} />
      </Card>
    </SettingsForm>
  );
}

/** Settings section «documents» (DocumentSettings): recycle bin, uploads, indexing and answers from documents. */
function DocumentsSettings() {
  return (
    <SettingsForm section="documents" title="اسناد و پرسش از اسناد">
      <Card size="small" type="inner" title="سطل بازیافت و بارگذاری" style={{ marginBottom: 16 }}>
        <Space wrap size="large">
          <NumberItem name="recycleBinDays" label="نگهداری در سطل بازیافت (روز؛ ۰ = همیشه)" min={0} max={3650} />
          <NumberItem name="maxZipEntries" label="بیشترین فایل در یک فایل فشرده" min={1} max={100_000} />
          <NumberItem name="maxZipTotalMb" label="بیشترین حجم بازشدهٔ فایل فشرده (مگابایت)" min={1} max={102_400} />
        </Space>
      </Card>
      <Card size="small" type="inner" title="نمایه‌سازی (فایل‌هایی که از این پس نمایه می‌شوند)" style={{ marginBottom: 16 }}>
        <Space wrap size="large">
          <NumberItem name="chunkTargetTokens" label="اندازهٔ هر بخش (توکن)" min={100} max={4000} />
          <NumberItem name="chunkMaxTokens" label="بیشترین اندازهٔ بخش (توکن)" min={120} max={6000} />
          <NumberItem name="chunkOverlapTokens" label="هم‌پوشانی بخش‌ها (توکن)" min={0} max={1000} />
          <NumberItem name="maxExtractChars" label="بیشترین متن خوانده از یک فایل (نویسه)" min={10_000} max={50_000_000} />
          <NumberItem name="embedBatch" label="متن در هر درخواست بردار معنایی" min={1} max={256} />
        </Space>
      </Card>
      <Card size="small" type="inner" title="پرسش از اسناد" style={{ marginBottom: 16 }}>
        <Space wrap size="large">
          <NumberItem name="ragContextChunks" label="بخش‌های فرستاده به مدل برای هر پاسخ" min={1} max={20} />
          <NumberItem name="ragContextChars" label="بیشترین متن فرستاده به مدل (نویسه)" min={2000} max={200_000} />
          <NumberItem name="minRelevance" label="کمترین ارتباط برای پاسخ (۰ تا ۱)" min={0} max={1} step={0.05} precision={2} />
          <NumberItem name="minVectorSimilarity" label="کمترین شباهت معنایی (وابسته به مدل)" min={0.05} max={0.95} step={0.05} precision={2} />
        </Space>
      </Card>
    </SettingsForm>
  );
}

/** Settings section «database» (server: DatabaseSettings): the server-side time limits of database statements, by path. */
function DatabaseLimits() {
  return (
    <SettingsForm section="database" title="مهلت دستورهای پایگاه داده">
      <Typography.Paragraph type="secondary">
        دستوری که از مهلت خود بگذرد، یا بیش از مهلت منتظر داده‌ای بماند که در دست کار دیگری است، متوقف می‌شود: درخواست پیام «کمی بعد دوباره تلاش کنید» می‌گیرد و کار پس‌زمینه دوباره اجرا می‌شود. مهلت گزارش‌ها در زبانهٔ «گزارش‌ها» است. تغییرها تا ۱۵ ثانیه بعد روی همهٔ سرورها اعمال می‌شوند.
      </Typography.Paragraph>
      <Card size="small" type="inner" title="درخواست‌ها" style={{ marginBottom: 16 }}>
        <Space wrap size="large">
          <NumberItem name="requestSeconds" label="هر دستور (ثانیه)" min={5} max={600} />
          <NumberItem name="requestLockSeconds" label="انتظار برای داده‌ای در دست کار دیگر (ثانیه)" min={1} max={60} />
        </Space>
      </Card>
      <Card size="small" type="inner" title="خروجی، ورود داده و کارهای پس‌زمینه" style={{ marginBottom: 16 }}>
        <Space wrap size="large">
          <NumberItem name="exportSeconds" label="هر دستور خروجی یا ورود داده (ثانیه)" min={30} max={3600} />
          <NumberItem name="jobSeconds" label="هر دستور کار پس‌زمینه (ثانیه)" min={30} max={7200} />
          <NumberItem name="backgroundLockSeconds" label="انتظار برای داده‌ای در دست کار دیگر (ثانیه)" min={1} max={600} />
        </Space>
      </Card>
    </SettingsForm>
  );
}

/** Settings section «reports» (ReportSettings): running reports, AI in reports and the daily insights. */
function ReportsSettings() {
  return (
    <SettingsForm section="reports" title="گزارش‌ها و تحلیل">
      <Card size="small" type="inner" title="اجرای گزارش" style={{ marginBottom: 16 }}>
        <Space wrap size="large">
          <NumberItem name="queryTimeoutSeconds" label="مهلت اجرای هر گزارش (ثانیه)" min={1} max={600} />
          <NumberItem name="maxRows" label="بیشترین ردیف یک گزارش" min={100} max={100_000} />
          <NumberItem name="cacheSeconds" label="نگهداری نتیجهٔ یکسان (ثانیه؛ ۰ = هرگز)" min={0} max={3600} />
        </Space>
      </Card>
      <Card size="small" type="inner" title="هوش مصنوعی و بینش‌ها" style={{ marginBottom: 16 }}>
        <Form.Item name="aiQuestions" valuePropName="checked" style={{ marginBottom: 4 }}><Checkbox>پرسش فارسی از گزارش‌ساز با کمک مدل</Checkbox></Form.Item>
        <Form.Item name="aiNarrative" valuePropName="checked" style={{ marginBottom: 4 }}><Checkbox>روایت گزارش با کمک مدل</Checkbox></Form.Item>
        <Form.Item name="insightsEnabled" valuePropName="checked" style={{ marginBottom: 4 }}><Checkbox>بینش‌های روزانه (پیش‌بینی، ناهنجاری، گلوگاه، خطر SLA، بار کار)</Checkbox></Form.Item>
        <Form.Item name="aiRecommendations" valuePropName="checked"><Checkbox>پیشنهادهای بهبود در بینش‌ها با کمک مدل</Checkbox></Form.Item>
        <Form.Item name="insightsAt" label="ساعت بینش‌های روزانه (به وقت تهران)" rules={[...required, timeRule]}><TimeInput /></Form.Item>
      </Card>
    </SettingsForm>
  );
}
