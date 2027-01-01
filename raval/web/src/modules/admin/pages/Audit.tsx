import { useState } from "react";
import { Alert, AutoComplete, Button, Card, Col, Drawer, Dropdown, Input, Row, Space, Table, Tag, Typography, Upload, message } from "antd";
import { DownloadOutlined, FileProtectOutlined, SafetyOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, type Paged } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { DateInput as JalaliDateInput } from "../components/DateInput";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { SettingChanges } from "@/components/SettingsHistory";
import { ErrorAlert, JsonView, Ltr, When, run, useRefresh } from "../shared";

/** Persian names of the common audit actions (others show their code). */
const ACTIONS: Record<string, string> = {
  "auth.login": "ورود", "auth.login_failed": "ورود ناموفق", "auth.locked": "قفل حساب", "auth.login_flood": "تلاش‌های پرشمار برای ورود", "auth.password_changed": "تغییر گذرواژه",
  "auth.demo_signin": "ورود نمایشی", "auth.demo_switch": "تغییر کاربر نمایشی",
  "user.created": "ساخت کاربر", "user.updated": "ویرایش کاربر", "user.disabled": "غیرفعال‌سازی کاربر", "user.enabled": "فعال‌سازی کاربر",
  "user.deleted": "حذف کاربر", "user.password_reset": "بازنشانی گذرواژه", "user.mfa_reset": "بازنشانی ورود دومرحله‌ای", "user.unlocked": "باز کردن قفل",
  "user.imported": "ورود گروهی کاربران", "user.exported": "خروجی کاربران",
  "group.created": "ساخت گروه", "group.members_added": "افزودن عضو", "group.member_removed": "حذف عضو", "group.deleted": "حذف گروه",
  "permissions.granted": "دادن دسترسی", "permissions.revoked": "گرفتن دسترسی", "permissions.inheritance_broken": "قطع وراثت", "permissions.inheritance_restored": "بازگرداندن وراثت",
  "permissions.shared": "اشتراک‌گذاری مورد", "permissions.share_revoked": "لغو اشتراک", "permissions.sensitivity_changed": "تغییر طبقه‌بندی",
  "access_request.created": "درخواست دسترسی", "access_request.approved": "تأیید درخواست دسترسی", "access_request.rejected": "رد درخواست دسترسی",
  "access_review.created": "ساخت بازبینی", "access_review.completed": "پایان بازبینی", "delegation.created": "جانشینی", "delegation.revoked": "لغو جانشینی",
  "delegation.refused": "جانشینی ردشده",
  "api_token.created": "ساخت توکن API", "api_token.revoked": "ابطال توکن API", "settings.changed": "تغییر تنظیمات", "settings.restored": "بازگردانی نسخهٔ تنظیمات", "backup.completed": "پشتیبان‌گیری",
  "backup.failed": "خطای پشتیبان‌گیری", "audit.verified": "بررسی زنجیره", "audit.exported": "خروجی رویدادنگار", "audit.pruned": "بایگانی رویدادنگار",
  "audit.keyed": "آغاز زنجیرهٔ کلیددار", "audit.head_exported": "دریافت سرآیند زنجیره", "audit.heads_set_aside": "کنار گذاشتن سرآیندهای پیشین",
  "sod.warning": "هشدار تفکیک وظایف", "sod.exported": "خروجی نقض تفکیک وظایف", "access_report.exported": "خروجی گزارش دسترسی",
  "sod.blocked": "جلوگیری تفکیک وظایف", "sod.excepted": "گذر با استثنای تفکیک وظایف", "sod.violation_found": "نقض تازهٔ تفکیک وظایف",
  "sod.violation_resolved": "رفع نقض تفکیک وظایف", "sod.rule_created": "ساخت قاعدهٔ تفکیک وظایف", "sod.rule_changed": "ویرایش قاعدهٔ تفکیک وظایف",
  "sod.rule_deleted": "حذف قاعدهٔ تفکیک وظایف", "sod.exception_created": "پذیرش استثنای تفکیک وظایف", "sod.exception_revoked": "لغو استثنای تفکیک وظایف",
  "access_review.exported": "خروجی بازبینی دسترسی", "access_request.endorsed": "تأیید مدیرِ درخواست‌دهنده", "access_request.expired": "انقضای درخواست دسترسی",
  "directory.synced": "همگام‌سازی دامنه", "file.downloaded": "دریافت فایل",
  "auth.emergency_login": "ورود با حساب اضطراری", "user.emergency_designated": "تعیین حساب اضطراری", "user.emergency_sealed": "مهر و موم حساب اضطراری",
  "user.emergency_released": "آزاد کردن حساب اضطراری", "auth.password_reset_cli": "بازنشانی گذرواژه از خط فرمان", "settings.reset_cli": "بازگرداندن سیاست امنیتی از خط فرمان",
  "auth.mfa_enabled": "فعال کردن ورود دومرحله‌ای", "auth.mfa_disabled": "خاموش کردن ورود دومرحله‌ای", "auth.mfa_replaced": "جایگزینی برنامهٔ احراز هویت",
  "auth.mfa_recovery_code_used": "ورود با کد بازیابی", "auth.mfa_recovery_codes_created": "ساخت کدهای بازیابی",
};

/** What a chain check found, in one line (a check against a kept head names it). */
function verdict(v: any) {
  if (!v.ok) return `زنجیره سالم نیست: ${v.message}${v.brokenAtSeq ? ` (ردیف ${faNum(v.brokenAtSeq)})` : ""}`;
  const against = v.head ? ` و با سرآیند ردیف ${faNum(v.head.seq)} (${formatJalali(v.head.at, true)}) می‌خواند` : "";
  return `زنجیره سالم است${against}: ${faNum(v.checked)} رویداد بررسی شد${v.fromSeq ? ` (از نقطهٔ بایگانی ${faNum(v.fromSeq)})` : ""}.`;
}

/** Checks the log against a chain head file someone kept (POST /admin/audit/chain/head/verify). */
async function checkHead(file: File): Promise<any | undefined> {
  let head: unknown;
  try { head = JSON.parse(await file.text()); }
  catch { message.error("این فایل سرآیند زنجیرهٔ رویدادنگار نیست."); return undefined; }
  return run(() => api.post("/admin/audit/chain/head/verify", head));
}

export default function AuditPage() {
  const [filters, setFilters] = useState<{ q?: string; action?: string; actor?: Principal | null; objectType?: string; objectId?: string; from?: string | null; to?: string | null }>({});
  const [page, setPage] = useState(1);
  const [selected, setSelected] = useState<any | null>(null);
  const [verify, setVerify] = useState<any | null>(null);
  const [verifying, setVerifying] = useState(false);
  const refresh = useRefresh();
  const query = { q: filters.q, action: filters.action, actorId: filters.actor?.id, objectType: filters.objectType, objectId: filters.objectId, from: filters.from, to: filters.to };
  const list = useQuery({ queryKey: ["audit", query, page], queryFn: () => api.get<Paged<any>>("/admin/audit/search", { ...query, page, pageSize: 50 }) });
  const actions = useQuery({ queryKey: ["audit-actions"], queryFn: () => api.get<string[]>("/admin/audit/actions"), staleTime: 300_000 });
  const history = useQuery({ queryKey: ["audit-chain"], queryFn: () => api.get<any>("/admin/audit/chain/history") });
  const set = (patch: Partial<typeof filters>) => { setFilters({ ...filters, ...patch }); setPage(1); };
  const exportUrl = (format: string) => {
    const p = new URLSearchParams({ format });
    Object.entries(query).forEach(([k, v]) => v && p.set(k, String(v)));
    return `/api/admin/audit/export?${p}`;
  };
  return (
    <div className="page">
      <PageHeader title="رویدادنگار"
        actions={
          <>
            <Button icon={<SafetyOutlined />} loading={verifying} onClick={async () => {
              setVerifying(true);
              setVerify(await run(() => api.post("/admin/audit/chain"), undefined, () => refresh("audit-chain")));
              setVerifying(false);
            }}>بررسی سلامت زنجیره</Button>
            <Dropdown menu={{ items: [
              { key: "xlsx", label: "اکسل", onClick: () => (location.href = exportUrl("xlsx")) },
              { key: "csv", label: "CSV", onClick: () => (location.href = exportUrl("csv")) },
            ] }}>
              <Button icon={<DownloadOutlined />}>خروجی</Button>
            </Dropdown>
          </>
        } />
      {verify && (
        <Alert closable onClose={() => setVerify(null)} style={{ marginBottom: 12 }} showIcon type={verify.ok ? "success" : "error"} title={verdict(verify)} />
      )}
      <Row gutter={16}>
        <Col xs={24} xl={18}>
          <Space wrap style={{ marginBottom: 12 }}>
            <Input.Search allowClear placeholder="جستجو در همه‌چیز" style={{ width: 220 }} onSearch={(v) => set({ q: v || undefined })} />
            <AutoComplete allowClear placeholder="رویداد (مثل user.)" style={{ width: 200 }} className="ltr"
              options={(actions.data ?? []).map((a) => ({ value: a, label: `${ACTIONS[a] ?? ""} ${a}` }))} filterOption={(v, o) => !!o?.value.toString().includes(v)}
              onSelect={(v: string) => set({ action: v })} onChange={(v) => !v && set({ action: undefined })} onBlur={(e: any) => set({ action: e.target.value || undefined })} />
            <PrincipalPicker types={["user"]} value={filters.actor ?? null} onChange={(p) => set({ actor: p })} placeholder="انجام‌دهنده" />
            <Input allowClear placeholder="نوع مورد" style={{ width: 120 }} className="ltr" onChange={(e) => set({ objectType: e.target.value || undefined })} />
            <Input allowClear placeholder="شناسهٔ مورد" style={{ width: 200 }} className="ltr" onChange={(e) => set({ objectId: e.target.value || undefined })} />
            {/* a date the person chose: not each whole date typed on the way, each of which searched the log */}
            <JalaliDateInput value={filters.from ?? null} onCommit={(v) => set({ from: v })} placeholder="از تاریخ" />
            <JalaliDateInput value={filters.to ?? null} onCommit={(v) => set({ to: v })} placeholder="تا تاریخ" />
          </Space>
          <ErrorAlert error={list.error} />
          <Table size="small" rowKey="id" loading={list.isLoading} dataSource={list.data?.items ?? []}
            onRow={(r: any) => ({ onClick: () => setSelected(r), style: { cursor: "pointer" } })}
            pagination={{ current: page, pageSize: 50, total: list.data?.total ?? 0, onChange: setPage, showSizeChanger: false, showTotal: (t) => `${faNum(t)} رویداد` }}
            columns={[
              { title: "#", dataIndex: "seq", width: 80, render: (v) => (v ? faNum(v) : <Tag>مهر نشده</Tag>) },
              { title: "زمان", dataIndex: "at", width: 150, render: (v) => formatJalali(v, true) },
              { title: "انجام‌دهنده", dataIndex: "actorName", render: (v) => v ?? <span className="muted">—</span> },
              { title: "رویداد", dataIndex: "action", render: (a) => <>{ACTIONS[a] ?? ""}<div className="muted ltr" style={{ fontSize: 12 }}>{a}</div></> },
              { title: "مورد", render: (_, r: any) => r.objectType && <><Tag>{r.objectType}</Tag><span className="ltr muted" style={{ fontSize: 12 }}>{r.objectId}</span></> },
              { title: "نشانی", dataIndex: "ip", responsive: ["lg"], render: (v) => <Ltr>{v}</Ltr> },
            ]} />
        </Col>
        <Col xs={24} xl={6}>
          <Card size="small" title="زنجیرهٔ ضدجعل">
            {history.data && (
              <>
                <Typography.Paragraph>
                  {faNum(history.data.total)} رویداد · {history.data.unsealed > 0 ? <Tag color="orange">{faNum(history.data.unsealed)} مهر نشده</Tag> : <Tag color="green">همه مهر شده</Tag>}
                  {" "}{history.data.keyed && history.data.switch
                    ? <Tag color="green" title={`از ردیف ${faNum(history.data.switch.seq)}`}>کلیددار</Tag>
                    : <Tag color="orange">بی‌کلید</Tag>}
                </Typography.Paragraph>
                {history.data.blocked && <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={history.data.blocked} />}
                {history.data.keyed && (
                  <Space wrap style={{ marginBottom: 8 }}>
                    <Button size="small" icon={<DownloadOutlined />} href="/api/admin/audit/chain/head" onClick={() => setTimeout(() => refresh("audit-chain"), 1000)}>دریافت سرآیند</Button>
                    <Upload accept=".json,application/json" showUploadList={false} beforeUpload={(f) => {
                      void checkHead(f).then((r) => { if (r) { setVerify(r); refresh("audit-chain"); } });
                      return false;
                    }}>
                      <Button size="small" icon={<FileProtectOutlined />}>بررسی با فایل سرآیند</Button>
                    </Upload>
                  </Space>
                )}
                {(history.data.heads as any[] | undefined)?.[0] && (
                  <Typography.Paragraph type="secondary" style={{ fontSize: 12 }}>
                    آخرین سرآیند: ردیف {faNum(history.data.heads[0].seq)} · <When value={history.data.heads[0].at} /> · {history.data.heads[0].createdByName ?? ""}
                  </Typography.Paragraph>
                )}
                {(history.data.verifications as any[]).slice(0, 8).map((v) => (
                  <div key={v.id} style={{ marginBottom: 4 }}>
                    <Tag color={v.ok ? "green" : "red"}>{v.ok ? "سالم" : "شکسته"}</Tag>
                    <When value={v.at} /> <span className="muted">{v.trigger === "manual" ? `· ${v.actorName ?? ""}` : "· خودکار"}</span>
                  </div>
                ))}
                {(history.data.checkpoints as any[]).length > 0 && (
                  <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
                    بایگانی‌ها: {(history.data.checkpoints as any[]).map((c) => `تا ${faNum(c.seq)} (${faNum(c.rowsRemoved)} رویداد)`).join("، ")}
                  </Typography.Paragraph>
                )}
              </>
            )}
            <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginBottom: 0 }}>
              هر رویداد با کلیدی بیرون از پایگاه داده به رویداد قبلی گره خورده است؛ تغییر، حذف یا بازنویسی هر ردیف در بررسی آشکار می‌شود. سرآیند زنجیره هر شب امضا و نگه داشته می‌شود؛ نسخه‌ای از آن را بیرون از سرور نگه دارید. بررسی خودکار هفتگی است و در صورت خطا به ممیزان اعلان می‌دهد.
            </Typography.Paragraph>
          </Card>
        </Col>
      </Row>
      <Drawer title={selected ? `${ACTIONS[selected.action] ?? selected.action} — ${formatJalali(selected.at, true)}` : ""} open={!!selected} onClose={() => setSelected(null)} size={640}>
        {selected && (
          <>
            <Typography.Paragraph><b>انجام‌دهنده:</b> {selected.actorName ?? "—"} <span className="ltr muted">{selected.actorId}</span></Typography.Paragraph>
            <Typography.Paragraph><b>مورد:</b> <span className="ltr">{selected.objectType} {selected.objectId}</span></Typography.Paragraph>
            <Typography.Paragraph><b>نشانی و مرورگر:</b> <span className="ltr">{selected.ip}</span> <span className="muted ltr" style={{ fontSize: 12 }}>{selected.userAgent}</span></Typography.Paragraph>
            {/* a settings save: what changed, from what to what (a secret only as changed) */}
            {Array.isArray(selected.details?.changes) && <div style={{ marginBottom: 12 }}><SettingChanges changes={selected.details.changes} /></div>}
            <JsonView value={selected.details} />
          </>
        )}
      </Drawer>
    </div>
  );
}
