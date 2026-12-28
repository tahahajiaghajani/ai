import { useState } from "react";
import { Alert, Button, Drawer, Form, Input, Modal, Popconfirm, Radio, Select, Space, Spin, Table, Tag, Typography } from "antd";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { DateInput as JalaliDateInput } from "./DateInput";
import { faNum } from "@/lib/persian";
import { ErrorAlert, ExportButton, PRINCIPAL_TYPES, SECURABLE_TYPES, When, run, useRefresh } from "../shared";

// ------------------------------------------------------------------------------------------ delegations
const STATES: Record<string, { label: string; color: string }> = {
  active: { label: "جاری", color: "green" },
  scheduled: { label: "آینده", color: "blue" },
  expired: { label: "پایان‌یافته", color: "default" },
  revoked: { label: "لغوشده", color: "red" },
};

export function DelegationList({ rows, loading, onRevoke, me }: { rows: any[]; loading?: boolean; onRevoke?: (id: string) => void; me?: string }) {
  return (
    <Table size="small" rowKey="id" loading={loading} dataSource={rows} pagination={{ pageSize: 20, hideOnSinglePage: true }} locale={{ emptyText: "جانشینی‌ای ثبت نشده است" }}
      columns={[
        { title: "اصیل", render: (_, d: any) => <>{d.fromName}{me && d.fromUser === me && <Tag style={{ marginInlineStart: 6 }}>من</Tag>}</> },
        { title: "جانشین", render: (_, d: any) => <>{d.toName}{me && d.toUser === me && <Tag style={{ marginInlineStart: 6 }}>من</Tag>}</> },
        { title: "از", render: (_, d: any) => <When value={d.validFrom} /> },
        { title: "تا", render: (_, d: any) => <When value={d.validTo} /> },
        { title: "دامنه", render: (_, d: any) => (d.scope?.all ? "همهٔ کارها" : `${faNum((d.scope?.processes ?? []).length)} فرایند`) },
        { title: "وضعیت", render: (_, d: any) => <Tag color={STATES[d.state]?.color}>{STATES[d.state]?.label ?? d.state}</Tag> },
        { title: "دلیل", dataIndex: "reason", responsive: ["lg"] },
        {
          title: "",
          width: 70,
          render: (_, d: any) => onRevoke && (d.state === "active" || d.state === "scheduled") && (!me || d.fromUser === me) && (
            <Popconfirm title="این جانشینی لغو شود؟" onConfirm={() => onRevoke(d.id)}>
              <Button size="small" type="link" danger>لغو</Button>
            </Popconfirm>
          ),
        },
      ]} />
  );
}

/** Out-of-office form: self-service (no "from") or administrative (with "from"). */
export function DelegationForm({ admin, onSaved }: { admin?: boolean; onSaved: () => void }) {
  const [form] = Form.useForm();
  const scope = Form.useWatch("scopeMode", form) ?? "all";
  const processes = useQuery({ queryKey: ["delegation-processes"], queryFn: () => api.get<any[]>("/me/delegations/processes"), enabled: scope === "processes" });
  const submit = async (v: any) => {
    const body = {
      fromUserId: admin ? (v.from as Principal | undefined)?.id : undefined,
      toUserId: (v.to as Principal).id,
      validFrom: v.validFrom ?? new Date().toISOString(),
      validTo: v.validTo,
      scope: v.scopeMode === "processes" ? { processes: v.processes ?? [] } : { all: true },
      reason: v.reason,
    };
    const ok = await run(() => api.post(admin ? "/admin/delegations" : "/me/delegations", body), "جانشینی ثبت شد.");
    if (ok) { form.resetFields(); onSaved(); }
  };
  return (
    <Form form={form} layout="vertical" onFinish={submit} initialValues={{ scopeMode: "all" }} style={{ maxWidth: 640 }}>
      {admin && <Form.Item name="from" label="اصیل (کسی که نیست)" rules={[{ required: true }]}><PrincipalPicker types={["user"]} /></Form.Item>}
      <Form.Item name="to" label="جانشین" rules={[{ required: true, message: "جانشین را انتخاب کنید" }]}><PrincipalPicker types={["user"]} /></Form.Item>
      <Space wrap>
        <Form.Item name="validFrom" label="از (خالی = هم‌اکنون)"><JalaliDateInput withTime /></Form.Item>
        <Form.Item name="validTo" label="تا" rules={[{ required: true, message: "پایان را تعیین کنید" }]}><JalaliDateInput withTime /></Form.Item>
      </Space>
      <Form.Item name="scopeMode" label="دامنه">
        <Radio.Group options={[{ value: "all", label: "همهٔ کارها و تأییدها" }, { value: "processes", label: "فقط فرایندهای انتخابی" }]} />
      </Form.Item>
      {scope === "processes" && (
        <Form.Item name="processes" rules={[{ required: true, message: "دست‌کم یک فرایند" }]}>
          <Select mode="multiple" loading={processes.isLoading} placeholder="فرایندها" optionFilterProp="label" options={(processes.data ?? []).map((p) => ({ value: p.id, label: p.name }))} />
        </Form.Item>
      )}
      <Form.Item name="reason" label="دلیل"><Input placeholder="مرخصی، مأموریت…" /></Form.Item>
      <Button type="primary" htmlType="submit">ثبت جانشینی</Button>
    </Form>
  );
}

// ------------------------------------------------------------------------------------------ access requests
export const REQUEST_STATUS: Record<string, { label: string; color: string }> = {
  manager: { label: "در انتظار مدیر", color: "gold" },
  pending: { label: "در انتظار", color: "blue" },
  approved: { label: "تأییدشده", color: "green" },
  rejected: { label: "ردشده", color: "red" },
  cancelled: { label: "لغوشده", color: "default" },
  expired: { label: "منقضی", color: "default" },
};

/** Waiting for a decision: at the requester's manager (manager-first policy) or at the item's managers. */
const open = (r: any) => r.status === "pending" || r.status === "manager";

export function RequestsTable({ rows, loading, mode, onChanged }: { rows: any[]; loading?: boolean; mode: "mine" | "approvals" | "all"; onChanged: () => void }) {
  const [deciding, setDeciding] = useState<any | null>(null);
  return (
    <>
      <Table size="small" rowKey="id" loading={loading} dataSource={rows} pagination={{ pageSize: 20, hideOnSinglePage: true }} locale={{ emptyText: "درخواستی نیست" }}
        columns={[
          ...(mode !== "mine" ? [{ title: "درخواست‌کننده", render: (_: unknown, r: any) => <>{r.requesterName}{r.requesterUnit && <div className="muted" style={{ fontSize: 12 }}>{r.requesterUnit}</div>}</> }] : []),
          {
            title: "مورد",
            render: (_, r: any) => (
              <>
                <Tag>{SECURABLE_TYPES[r.securableType] ?? r.securableType}</Tag>
                {r.securableTitle ?? <span className="muted">مورد درخواست‌شده</span>}
                {r.workspaceName && <div className="muted" style={{ fontSize: 12 }}>{r.workspaceName}</div>}
              </>
            ),
          },
          { title: "سطح", render: (_, r: any) => <>{r.levelName}{r.grantedLevelName && r.grantedLevelName !== r.levelName && <div className="muted" style={{ fontSize: 12 }}>داده‌شده: {r.grantedLevelName}</div>}</> },
          { title: "دلیل", dataIndex: "reason" },
          { title: "زمان", render: (_, r: any) => <When value={r.createdAt} /> },
          {
            title: "وضعیت",
            render: (_, r: any) => (
              <>
                <Tag color={REQUEST_STATUS[r.status]?.color}>{REQUEST_STATUS[r.status]?.label ?? r.status}</Tag>
                {r.status === "manager" && r.managerName && <div className="muted" style={{ fontSize: 12 }}>{r.managerName}</div>}
                {open(r) && r.expiresAt && <div className="muted" style={{ fontSize: 12 }}>مهلت تا <When value={r.expiresAt} time={false} /></div>}
                {r.validTo && r.status === "approved" && <div className="muted" style={{ fontSize: 12 }}>تا <When value={r.validTo} time={false} /></div>}
                {r.endorsedByName && <div className="muted" style={{ fontSize: 12 }}>تأیید مدیر: {r.endorsedByName}{r.endorseNote ? ` — ${r.endorseNote}` : ""}</div>}
                {r.decisionNote && <div className="muted" style={{ fontSize: 12 }}>{r.decidedByName}: {r.decisionNote}</div>}
              </>
            ),
          },
          {
            title: "",
            width: 140,
            render: (_, r: any) =>
              !open(r) ? null : mode === "mine" ? (
                <Popconfirm title="درخواست لغو شود؟" onConfirm={() => run(() => api.post(`/access-requests/${r.id}/cancel`), "لغو شد.", onChanged)}>
                  <Button size="small" type="link">لغو</Button>
                </Popconfirm>
              ) : mode === "approvals" ? (
                <Button size="small" type="primary" onClick={() => setDeciding(r)}>{r.step === "manager" ? "تأیید مدیر" : "تصمیم"}</Button>
              ) : null,
          },
        ]} />
      <DecideRequest request={deciding} onClose={() => setDeciding(null)} onDone={() => { setDeciding(null); onChanged(); }} />
    </>
  );
}

function DecideRequest({ request, onClose, onDone }: { request: any | null; onClose: () => void; onDone: () => void }) {
  const [form] = Form.useForm();
  const levels = useQuery({ queryKey: ["permission-levels"], queryFn: () => api.get<any[]>("/permission-levels"), enabled: !!request && request.step !== "manager" });
  if (request?.step === "manager") return <ConfirmAsManager request={request} onClose={onClose} onDone={onDone} />;
  const scope = request?.securableType === "system" ? "global" : "object";
  const decide = async (approve: boolean) => {
    const v = form.getFieldsValue();
    const ok = approve
      ? await run(() => api.post(`/access-requests/${request.id}/approve`, { note: v.note, permissionLevelId: v.level, validTo: v.validTo ?? null, grantOn: v.grantOn }), "دسترسی داده شد.")
      : await run(() => api.post(`/access-requests/${request.id}/reject`, { note: v.note }), "درخواست رد شد.");
    if (ok) { form.resetFields(); onDone(); }
  };
  return (
    <Modal title="تصمیم دربارهٔ درخواست دسترسی" open={!!request} onCancel={onClose} destroyOnHidden width={560}
      footer={[
        <Button key="r" danger onClick={() => decide(false)}>رد درخواست</Button>,
        <Button key="a" type="primary" onClick={() => decide(true)}>تأیید و دادن دسترسی</Button>,
      ]}>
      {request && (
        <Form form={form} layout="vertical" initialValues={{ level: request.permissionLevelId, grantOn: "item", validTo: request.validTo }}>
          <Typography.Paragraph>
            «{request.requesterName}» برای «{request.securableTitle}» سطح «{request.levelName}» را خواسته است: {request.reason}
          </Typography.Paragraph>
          <Form.Item name="level" label="سطح داده‌شده (می‌توانید سطح کمتری بدهید)">
            <Select options={(levels.data ?? []).filter((l) => l.scope === scope).map((l) => ({ value: l.id, label: l.name }))} />
          </Form.Item>
          <Form.Item name="validTo" label="اعتبار تا (دسترسی موقت)"><JalaliDateInput /></Form.Item>
          {scope === "object" && (
            <Form.Item name="grantOn" label="محل دادن دسترسی">
              <Radio.Group options={[{ value: "item", label: "فقط همین مورد (وراثت آن قطع می‌شود)" }, { value: "acl", label: "جایی که دسترسی‌هایش تعریف شده" }]} />
            </Form.Item>
          )}
          <Form.Item name="note" label="یادداشت برای درخواست‌کننده"><Input.TextArea rows={2} /></Form.Item>
        </Form>
      )}
    </Modal>
  );
}

/**
 * The requester's manager confirms (it goes on to the people who manage the item, who decide the level and the end) or
 * turns it down. The item's title shows only when the manager may browse it.
 */
function ConfirmAsManager({ request, onClose, onDone }: { request: any; onClose: () => void; onDone: () => void }) {
  const [form] = Form.useForm();
  const decide = async (approve: boolean) => {
    const note = form.getFieldValue("note");
    const ok = approve
      ? await run(() => api.post(`/access-requests/${request.id}/approve`, { note }), "برای مدیران دسترسی این مورد فرستاده شد.")
      : await run(() => api.post(`/access-requests/${request.id}/reject`, { note }), "درخواست رد شد.");
    if (ok) { form.resetFields(); onDone(); }
  };
  return (
    <Modal title="تأیید مدیر برای درخواست دسترسی" open onCancel={onClose} destroyOnHidden width={520}
      footer={[
        <Button key="r" danger onClick={() => decide(false)}>رد درخواست</Button>,
        <Button key="a" type="primary" onClick={() => decide(true)}>تأیید و فرستادن برای مدیران دسترسی</Button>,
      ]}>
      <Form form={form} layout="vertical">
        <Typography.Paragraph>
          «{request.requesterName}» برای {request.securableTitle ? `«${request.securableTitle}»` : "موردی که به آن دسترسی ندارید"} سطح «{request.levelName}» را خواسته است: {request.reason}
        </Typography.Paragraph>
        <Form.Item name="note" label="یادداشت"><Input.TextArea rows={2} /></Form.Item>
      </Form>
    </Modal>
  );
}

// ------------------------------------------------------------------------------------------ access reviews
export const REVIEW_STATUS: Record<string, { label: string; color: string }> = {
  open: { label: "باز", color: "blue" },
  completed: { label: "کامل‌شده", color: "green" },
  cancelled: { label: "لغوشده", color: "default" },
};

export function ReviewsTable({ rows, loading, onOpen, onCancel }: { rows: any[]; loading?: boolean; onOpen: (id: string) => void; onCancel?: (id: string) => void }) {
  return (
    <Table size="small" rowKey="id" loading={loading} dataSource={rows} pagination={{ pageSize: 20, hideOnSinglePage: true }} locale={{ emptyText: "بازبینی‌ای نیست" }}
      onRow={(r: any) => ({ onClick: () => onOpen(r.id), style: { cursor: "pointer" } })}
      columns={[
        { title: "عنوان", dataIndex: "name" },
        { title: "بازبین", dataIndex: "reviewerName" },
        { title: "پیشرفت", render: (_, r: any) => `${faNum(r.decided)} از ${faNum(r.items)}${r.removals ? ` (${faNum(r.removals)} حذف)` : ""}` },
        { title: "مهلت", render: (_, r: any) => <>{r.dueAt ? <When value={r.dueAt} time={false} /> : "—"}{r.overdue && <Tag color="red" style={{ marginInlineStart: 6 }}>دیرکرد</Tag>}</> },
        { title: "وضعیت", render: (_, r: any) => <Tag color={REVIEW_STATUS[r.status]?.color}>{REVIEW_STATUS[r.status]?.label}</Tag> },
        {
          title: "",
          width: 70,
          render: (_, r: any) => onCancel && r.status === "open" && (
            <Popconfirm title="بازبینی لغو شود؟" onConfirm={(e) => { e?.stopPropagation(); onCancel(r.id); }} onCancel={(e) => e?.stopPropagation()}>
              <Button size="small" type="link" danger onClick={(e) => e.stopPropagation()}>لغو</Button>
            </Popconfirm>
          ),
        },
      ]} />
  );
}

/** The reviewer's screen: each grant (or member) with keep/remove, bulk keep and completion. */
export function ReviewDrawer({ id, onClose }: { id: string | null; onClose: () => void }) {
  const q = useQuery({ queryKey: ["access-review", id], queryFn: () => api.get<any>(`/access-reviews/${id}`), enabled: !!id });
  const refresh = useRefresh();
  const { canAny } = useAuth();
  const r = q.data;
  const after = () => refresh("access-review", "access-reviews", "admin-access-reviews");
  const decide = (itemId: string, decision: string | null, note?: string) =>
    run(() => api.put(`/access-reviews/${id}/items/${itemId}`, { decision, note }), undefined, after);
  return (
    <Drawer open={!!id} onClose={onClose} size={980} destroyOnHidden title={r?.name ?? "بازبینی دسترسی"}
      extra={id && canAny(["manage_security", "audit_log"]) && <ExportButton path="/admin/access-reviews/export" query={{ id }} />}>
      <ErrorAlert error={q.error} />
      {q.isLoading && <Spin />}
      {r && (
        <>
          <Space wrap style={{ marginBottom: 12 }}>
            <Tag color={REVIEW_STATUS[r.status]?.color}>{REVIEW_STATUS[r.status]?.label}</Tag>
            <span>بازبین: {r.reviewerName}</span>
            {r.dueAt && <span>مهلت: <When value={r.dueAt} time={false} /></span>}
            {r.defaultDecision && <Tag>تصمیم پیش‌فرض: {r.defaultDecision === "keep" ? "نگه‌داشتن" : "حذف"}</Tag>}
            {r.autoApply && <Tag color="gold">اعمال خودکار پس از مهلت</Tag>}
          </Space>
          {r.description && <Alert type="info" title={r.description} style={{ marginBottom: 12 }} />}
          <Table size="small" rowKey="id" dataSource={r.lines} pagination={false}
            columns={[
              {
                title: r.kind === "group" ? "عضو" : "گیرنده",
                render: (_, l: any) =>
                  r.kind === "group" ? (
                    <>{l.snapshot.displayName}<div className="muted" style={{ fontSize: 12 }}>{[l.snapshot.title, l.snapshot.orgUnitName].filter(Boolean).join(" · ")}</div></>
                  ) : (
                    <>
                      <Tag>{PRINCIPAL_TYPES[l.snapshot.principal?.type] ?? l.snapshot.principal?.type}</Tag>
                      {l.snapshot.principal?.name}
                      {l.snapshot.people !== undefined && <div className="muted" style={{ fontSize: 12 }}>{faNum(l.snapshot.people)} نفر</div>}
                    </>
                  ),
              },
              ...(r.kind === "group"
                ? [{ title: "عضویت از", render: (_: unknown, l: any) => <When value={l.snapshot.addedAt} time={false} /> }]
                : [{
                    title: "سطح",
                    render: (_: unknown, l: any) => (
                      <>
                        {l.snapshot.effect === "deny" && <Tag color="red">منع</Tag>}
                        {l.snapshot.levelName}
                        {l.snapshot.condition && <Tag color="gold" style={{ marginInlineStart: 4 }}>شرط</Tag>}
                        {l.snapshot.rowFilter && <Tag color="cyan">فیلتر ردیف</Tag>}
                        {l.snapshot.grantedByName && <div className="muted" style={{ fontSize: 12 }}>داده‌شده توسط {l.snapshot.grantedByName}</div>}
                      </>
                    ),
                  }]),
              {
                title: "تصمیم",
                width: 240,
                render: (_, l: any) =>
                  r.canDecide && !l.appliedAt ? (
                    <Radio.Group size="small" value={l.decision} optionType="button" buttonStyle="solid" onChange={(e) => decide(l.id, e.target.value)}
                      options={[{ value: "keep", label: "نگه‌داشتن" }, { value: "remove", label: "حذف" }]} />
                  ) : l.decision ? (
                    <Tag color={l.decision === "remove" ? "red" : "green"}>{l.decision === "remove" ? "حذف" : "نگه‌داشتن"}{l.appliedAt ? " (اعمال شد)" : ""}</Tag>
                  ) : (
                    <span className="muted">بدون تصمیم</span>
                  ),
              },
              {
                title: "یادداشت",
                render: (_, l: any) =>
                  r.canDecide && l.decision ? (
                    <Input size="small" defaultValue={l.note} placeholder="یادداشت" onBlur={(e) => e.target.value !== (l.note ?? "") && decide(l.id, l.decision, e.target.value)} />
                  ) : (
                    <span className="muted">{l.note}{l.decidedByName && ` — ${l.decidedByName}`}</span>
                  ),
              },
              ...(r.kind !== "group" ? [{ title: "", width: 70, render: (_: unknown, l: any) => !l.stillPresent && <Tag>دیگر نیست</Tag> }] : []),
            ]} />
          {r.canDecide && (
            <Space style={{ marginTop: 16 }}>
              <Popconfirm title="همهٔ موارد بی‌تصمیم «نگه‌داشتن» شوند؟" onConfirm={() => run(() => api.post(`/access-reviews/${id}/decide-all`, { decision: "keep" }), undefined, after)}>
                <Button>نگه‌داشتن بقیه</Button>
              </Popconfirm>
              <Popconfirm title="بازبینی بسته و حذف‌ها اعمال شود؟" onConfirm={() => run(() => api.post<any>(`/access-reviews/${id}/complete`), "بازبینی کامل و اعمال شد.", after)}>
                <Button type="primary">پایان و اعمال تصمیم‌ها</Button>
              </Popconfirm>
            </Space>
          )}
        </>
      )}
    </Drawer>
  );
}
