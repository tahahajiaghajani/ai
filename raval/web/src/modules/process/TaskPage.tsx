// The task page: the step's form (FormRenderer with this step's field states), outcomes, kartable actions (initial and
// signature over the seal of the case data, forward and its recall, return to any earlier step), the case history with
// margin notes, comments, files, the printable case file and an AI summary of the case.
import { useEffect, useMemo, useState } from "react";
import { useNavigate, useParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Alert, App, Button, Card, Col, Descriptions, Dropdown, Empty, Input, List, Modal, Radio, Result, Row, Select, Space, Spin, Tabs, Tag, Typography, message } from "antd";
import {
  BulbOutlined, CheckOutlined, CloseOutlined, CopyOutlined, EditOutlined, MoreOutlined, PrinterOutlined, QuestionCircleOutlined, RollbackOutlined, SafetyCertificateOutlined,
  SaveOutlined, SendOutlined, UndoOutlined, UserSwitchOutlined,
} from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { FormRenderer, validateForm, type FormErrors } from "@/components/forms/FormRenderer";
import { useFormContext } from "@/components/forms/context";
import type { FormSchema } from "@/components/forms/schema";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { useKartableLive, type Outcome, type TaskDetail } from "./api";
import { AttachmentList, CaseNumber, CaseTimeline, DateText, OutcomeTag, riskDetails, SealText, SlaRiskTag, SlaTag, StatusTag, TASK_KIND, TaskStatusTag, TextPrompt } from "./shared";

type Dialog = null | "forward" | "cc" | "delegate" | "return" | "info" | "reassign" | "comment" | "paraf" | "sign" | { outcome: Outcome };
type ReturnStep = NonNullable<TaskDetail["returnSteps"]>[number];

export function TaskPage() {
  const { id } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const { modal } = App.useApp();
  useKartableLive();
  const detail = useQuery({ queryKey: ["task", id], queryFn: () => api.get<TaskDetail>(`/tasks/${id}`) });
  const d = detail.data;
  const fallbackSchema = useQuery({
    queryKey: ["form-schema", d?.form?.formId, d?.form?.version],
    queryFn: () => api.get<any>(`/forms/${d!.form!.formId}/schema`, { version: d!.form!.version }),
    enabled: !!d?.form?.formId && !d?.form?.schema,
    retry: false,
  });
  const schema: FormSchema | null = (d?.form?.schema ?? fallbackSchema.data?.schema ?? fallbackSchema.data ?? null) as FormSchema | null;
  const [data, setData] = useState<Record<string, any>>({});
  const [errors, setErrors] = useState<FormErrors>({});
  const [comment, setComment] = useState("");
  const [dialog, setDialog] = useState<Dialog>(null);
  const [busy, setBusy] = useState(false);
  const { context } = useFormContext(schema);
  useEffect(() => { if (d?.form) setData(d.form.data ?? {}); }, [d?.task.id, d?.form?.recordId]);

  const refresh = () => {
    qc.invalidateQueries({ queryKey: ["task", id] });
    qc.invalidateQueries({ queryKey: ["kartable"] });
  };
  const run = async (fn: () => Promise<any>, ok?: string) => {
    setBusy(true);
    try {
      const r = await fn();
      if (ok) message.success(ok);
      refresh();
      return r;
    } catch (e) {
      message.error(errorMessage(e));
      throw e;
    } finally {
      setBusy(false);
    }
  };

  const complete = async (o: Outcome, text?: string) => {
    const finalComment = (text ?? comment).trim();
    if (o.requireComment && !finalComment) { setDialog({ outcome: o }); return; }
    if (schema && d?.form && !d.form.readOnly && o.type !== "negative") {
      const errs = validateForm(schema, data, d.form.fieldStates ?? undefined, { context });
      setErrors(errs);
      if (Object.keys(errs).length > 0) return message.error("فیلدهای فرم را کامل کنید.");
    }
    const r = await run(() => api.post<{ instanceId: string; nextTaskId?: string }>(`/tasks/${id}/complete`, {
      outcome: o.key, data: d?.form && !d.form.readOnly ? data : undefined, comment: finalComment || undefined,
    }), "ثبت شد.").catch((e) => {
      if (e?.errors) setErrors(Object.fromEntries(Object.entries(e.errors as Record<string, string[]>).map(([k, v]) => [k, v.join(" ")])));
      return null;
    });
    if (!r) return;
    setDialog(null);
    nav(r.nextTaskId ? `/tasks/${r.nextTaskId}` : "/kartable", { replace: true });
  };

  // an initial or a signature is given over the seal of what the page shows: when the case changed meanwhile the server
  // refuses it, and the page reloads so the person reads the new data before they sign again
  const attest = async (act: "paraf" | "sign", body: Record<string, unknown>, ok: string) => {
    try {
      await run(() => api.post(`/tasks/${id}/${act}`, { seal: d?.seal, ...body }), ok);
      setDialog(null);
    } catch (e: any) {
      if (e?.code === "seal_changed" || e?.code === "already_sealed") { setDialog(null); refresh(); }
      throw e;
    }
  };

  const recall = () => modal.confirm({
    title: "بازپس‌گیری ارجاع",
    content: "کار به کارتابل شما برمی‌گردد و گیرنده آن را دیگر نمی‌بیند.",
    okText: "بازپس‌گیری", cancelText: "انصراف",
    onOk: () => run(() => api.post(`/tasks/${id}/recall`), "ارجاع بازپس گرفته شد.").catch(() => undefined),
  });

  const summary = useQuery({
    queryKey: ["case-summary", d?.instance.id],
    queryFn: () => api.post<{ summary: string; ai: boolean; message?: string }>(`/instances/${d!.instance.id}/ai/summary`),
    enabled: false,
  });

  const moreItems = useMemo(() => {
    if (!d) return [];
    const a = d.actions;
    const items: any[] = [];
    if (a.paraf) items.push({ key: "paraf", icon: <EditOutlined />, label: "پاراف", onClick: () => setDialog("paraf") });
    if (a.sign) items.push({ key: "sign", icon: <SafetyCertificateOutlined />, label: "امضا", onClick: () => setDialog("sign") });
    if (a.forward) items.push({ key: "forward", icon: <SendOutlined />, label: "ارجاع با هامش", onClick: () => setDialog("forward") });
    if (a.recall) items.push({ key: "recall", icon: <UndoOutlined />, label: "بازپس‌گیری ارجاع", onClick: recall });
    if (a.cc) items.push({ key: "cc", icon: <CopyOutlined />, label: "رونوشت", onClick: () => setDialog("cc") });
    if (a.returnPrevious || a.returnInitiator || a.returnStep) items.push({ key: "return", icon: <RollbackOutlined />, label: "برگشت", onClick: () => setDialog("return") });
    if (a.requestInfo) items.push({ key: "info", icon: <QuestionCircleOutlined />, label: "درخواست اطلاعات (توقف مهلت)", onClick: () => setDialog("info") });
    if (a.delegate) items.push({ key: "delegate", icon: <UserSwitchOutlined />, label: "تفویض این کار", onClick: () => setDialog("delegate") });
    if (a.unclaim) items.push({ key: "unclaim", label: "رها کردن و برگرداندن به صف", onClick: () => run(() => api.post(`/tasks/${id}/unclaim`), "کار به صف برگشت.") });
    if (a.reassign) items.push({ key: "reassign", label: "واگذاری دوباره (مدیر)", onClick: () => setDialog("reassign") });
    if (items.length > 0) items.push({ type: "divider" });
    items.push({ key: "print", icon: <PrinterOutlined />, label: "نسخهٔ چاپی پرونده", onClick: () => nav(`/instances/${d.instance.id}/print?taskId=${id}`) });
    return items;
  }, [d, id]);

  if (detail.isLoading) return <div className="page"><Spin /></div>;
  if (detail.error || !d) return <div className="page"><Result status="404" title="کار پیدا نشد" subTitle={errorMessage(detail.error)} extra={<Button onClick={() => nav("/kartable")}>بازگشت به کارتابل</Button>} /></div>;
  const t = d.task;
  const outcomes = t.outcomes ?? [];
  const info = t.kind === "info";
  const openInfo = d.infoRequests.find((r) => r.status === "open");

  return (
    <div className="page">
      <PageHeader
        title={<>{t.name} <TaskStatusTag status={t.status} /> {t.kind !== "user" && <Tag>{TASK_KIND[t.kind] ?? t.kind}</Tag>}</>}
        subtitle={<a onClick={() => nav(`/instances/${d.instance.id}`)}>{d.instance.process.name} · پروندهٔ <CaseNumber value={d.instance.number} />{d.instance.title && d.instance.title !== d.instance.process.name ? ` · ${d.instance.title}` : ""}</a>}
        actions={
          <>
            {d.actions.claim && <Button type="primary" loading={busy} onClick={() => run(() => api.post(`/tasks/${id}/claim`), "کار برداشته شد.")}>برداشتن کار</Button>}
            {d.actions.cancelInfo && <Button loading={busy} onClick={() => run(() => api.post(`/tasks/${id}/cancel-info`), "کار ادامه یافت.")}>بستن درخواست اطلاعات</Button>}
            {d.actions.saveDraft && <Button icon={<SaveOutlined />} loading={busy} onClick={() => run(() => api.post(`/tasks/${id}/draft`, data), "پیش‌نویس ذخیره شد.")}>پیش‌نویس</Button>}
            {d.actions.complete && outcomes.map((o) => (
              <Button key={o.key} type={o.type === "negative" ? "default" : "primary"} danger={o.type === "negative"} loading={busy}
                icon={o.type === "negative" ? <CloseOutlined /> : <CheckOutlined />} onClick={() => complete(o)}>
                {o.label}
              </Button>
            ))}
            <Dropdown menu={{ items: moreItems }} trigger={["click"]}><Button icon={<MoreOutlined />}>کنش‌ها</Button></Dropdown>
          </>
        }
      />
      {d.makerChecker && <Alert type="error" showIcon style={{ marginBottom: 12 }} title={d.makerChecker} />}
      {d.managedByOthers && <Alert type="info" showIcon style={{ marginBottom: 12 }} title={d.managedByOthers} />}
      {t.returnInfo?.reason && (
        <Alert type="warning" showIcon style={{ marginBottom: 12 }}
          title={<>این پرونده از «{t.returnInfo.from}» توسط {t.returnInfo.byName} برگشت خورده است.</>} description={t.returnInfo.reason} />
      )}
      {t.status === "waiting" && openInfo && (
        <Alert type="info" showIcon style={{ marginBottom: 12 }} title={<>در انتظار پاسخ {openInfo.assigneeName} — مهلت این کار متوقف است.</>} description={openInfo.question} />
      )}
      {t.note && <Alert type="info" style={{ marginBottom: 12 }} title={t.note} />}
      {t.actingFor && <Alert type="info" style={{ marginBottom: 12 }} title="این کار را به جانشینی انجام می‌دهید؛ در سوابق «به جانشینی» ثبت می‌شود." />}
      {!d.canAct && t.status === "open" && !d.actions.claim && (
        <Alert type="info" style={{ marginBottom: 12 }} title={<>این کار در کارتابل {t.names?.assignee ?? "دیگران"} است؛ فقط مشاهده می‌کنید.</>} />
      )}
      <Row gutter={16}>
        <Col xs={24} lg={16}>
          {info ? (
            <Card size="small" title="درخواست اطلاعات">
              <Typography.Paragraph style={{ whiteSpace: "pre-wrap" }}>{t.description}</Typography.Paragraph>
              {t.status === "open" && d.actions.complete && (
                <>
                  <Input.TextArea rows={5} placeholder="پاسخ شما" value={comment} onChange={(e) => setComment(e.target.value)} />
                  <div className="muted" style={{ fontSize: 12, marginTop: 4 }}>برای فرستادن مدرک از «پیوست فایل» در بخش فایل‌ها استفاده کنید.</div>
                </>
              )}
              {t.comment && <Alert type="success" style={{ marginTop: 8 }} title="پاسخ" description={t.comment} />}
            </Card>
          ) : d.form ? (
            <Card size="small" title="فرم">
              {!d.form.available ? <Alert type="warning" title="ماژول فرم‌ها در دسترس نیست." /> : !schema ? (
                fallbackSchema.isLoading ? <Spin /> : <Alert type="warning" title="فرم این مرحله پیدا نشد." />
              ) : (
                <FormRenderer schema={schema} value={data} onChange={setData} fieldStates={d.form.fieldStates ?? undefined} readOnly={d.form.readOnly} errors={errors}
                  newRecord={!d.form.recordId} formId={d.form.formId} version={d.form.version} />
              )}
            </Card>
          ) : (
            <Card size="small">
              {t.description ? <Typography.Paragraph style={{ whiteSpace: "pre-wrap" }}>{t.description}</Typography.Paragraph> : <Empty description="این مرحله فرم ندارد" image={Empty.PRESENTED_IMAGE_SIMPLE} />}
            </Card>
          )}
          {d.actions.complete && !info && (
            <Card size="small" style={{ marginTop: 12 }} title="توضیح (اختیاری؛ در سوابق می‌ماند)">
              <Input.TextArea rows={3} value={comment} onChange={(e) => setComment(e.target.value)} />
            </Card>
          )}
        </Col>
        <Col xs={24} lg={8}>
          <Card size="small" title="مشخصات">
            <Descriptions column={1} size="small" items={[
              { key: "s", label: "پرونده", children: <><StatusTag status={d.instance.status} /> <CaseNumber value={d.instance.number} /></> },
              { key: "a", label: "انجام‌دهنده", children: t.names?.assignee ?? (t.candidates.length ? t.candidates.map((c) => <Tag key={c.type + c.id}>{c.name}</Tag>) : "—") },
              ...(t.names?.delegatedFrom ? [{ key: "df", label: "به جانشینی از", children: t.names.delegatedFrom }] : []),
              { key: "d", label: "مهلت", children: t.dueAt ? <><DateText value={t.dueAt} /> <SlaTag status={t.slaStatus} /></> : "—" },
              ...(d.risk && ["low", "medium", "high"].includes(d.risk.level) ? [{
                key: "risk", label: "ریسک مهلت", children: <><SlaRiskTag risk={d.risk} /><div className="muted" style={{ fontSize: 12 }}>{riskDetails(d.risk)}</div></>,
              }] : []),
              { key: "c", label: "رسیدن", children: <DateText value={t.createdAt} /> },
              { key: "i", label: "آغازگر", children: t.names?.initiator ?? "—" },
              ...(t.completedAt ? [{ key: "done", label: "انجام", children: <>{t.names?.completedBy}{t.names?.onBehalfOf && ` (به جانشینی از ${t.names.onBehalfOf})`} · <DateText value={t.completedAt} /> <OutcomeTag outcome={t.outcome} label={t.outcomeLabel} outcomes={t.outcomes} /></> }] : []),
            ]} />
          </Card>
          <Card size="small" style={{ marginTop: 12 }}>
            <Tabs
              items={[
                { key: "history", label: "سوابق", children: <CaseTimeline items={d.history} /> },
                {
                  key: "comments", label: "نظرها", children: (
                    <>
                      <List size="small" dataSource={d.history.filter((h) => h.type === "comment")} locale={{ emptyText: "نظری ثبت نشده است" }}
                        renderItem={(h) => <List.Item><div><b>{h.actorName}</b> <span className="muted" style={{ fontSize: 12 }}>{formatJalali(h.at, true)}</span><div style={{ whiteSpace: "pre-wrap" }}>{h.note}</div></div></List.Item>} />
                      {d.actions.comment && <Button size="small" onClick={() => setDialog("comment")}>نوشتن نظر</Button>}
                    </>
                  ),
                },
                {
                  key: "files", label: `فایل‌ها (${faNum(d.attachments.length)})`, children: (
                    <AttachmentList items={d.attachments} canAttach={d.actions.attach}
                      onAttach={async (blobIds) => { await api.post(`/tasks/${id}/attachments`, { blobIds }); refresh(); }} />
                  ),
                },
                {
                  key: "ai", label: <span><BulbOutlined /> خلاصه</span>, children: (
                    <>
                      <Button size="small" loading={summary.isFetching} onClick={() => summary.refetch()}>خلاصهٔ پرونده</Button>
                      {summary.data && (
                        <Alert style={{ marginTop: 8 }} type={summary.data.ai ? "info" : "warning"}
                          title={summary.data.ai ? "خلاصهٔ هوش مصنوعی (بدون فیلدهای حساس)" : summary.data.message ?? "خلاصهٔ واقعی از سوابق"}
                          description={<div style={{ whiteSpace: "pre-wrap" }}>{summary.data.summary}</div>} />
                      )}
                    </>
                  ),
                },
              ]}
            />
          </Card>
        </Col>
      </Row>

      {/* dialogs */}
      <TextPrompt open={typeof dialog === "object" && dialog !== null && "outcome" in dialog} title={typeof dialog === "object" && dialog && "outcome" in dialog ? dialog.outcome.label : ""}
        label="برای این نتیجه نوشتن توضیح لازم است." required onCancel={() => setDialog(null)}
        onOk={async (text) => { if (typeof dialog === "object" && dialog && "outcome" in dialog) await complete(dialog.outcome, text); }} />
      <TextPrompt open={dialog === "comment"} title="نظر تازه" label="متن نظر" required onCancel={() => setDialog(null)}
        onOk={async (text) => { await run(() => api.post(`/tasks/${id}/comments`, { body: text }), "نظر ثبت شد."); setDialog(null); }} />
      <PrincipalDialog open={dialog === "forward"} title="ارجاع با هامش" types={["user", "group", "org_unit"]} noteLabel="هامش (در سوابق پرونده می‌ماند)" taskId={id!}
        onCancel={() => setDialog(null)}
        onOk={async (p, note) => { await run(() => api.post(`/tasks/${id}/forward`, { targetId: p[0].id, targetType: p[0].type, note }), "ارجاع شد."); setDialog(null); nav("/kartable"); }} />
      <PrincipalDialog open={dialog === "cc"} title="رونوشت برای اطلاع" types={["user"]} multiple noteLabel="یادداشت" onCancel={() => setDialog(null)}
        onOk={async (p, note) => { await run(() => api.post(`/tasks/${id}/cc`, { userIds: p.map((x) => x.id), note }), "رونوشت فرستاده شد."); setDialog(null); }} />
      <PrincipalDialog open={dialog === "delegate"} title="تفویض این کار" types={["user"]} noteLabel="یادداشت" onCancel={() => setDialog(null)}
        onOk={async (p, note) => { await run(() => api.post(`/tasks/${id}/delegate`, { targetId: p[0].id, note }), "تفویض شد."); setDialog(null); nav("/kartable"); }} />
      <PrincipalDialog open={dialog === "reassign"} title="واگذاری دوباره" types={["user", "group", "org_unit"]} noteLabel="یادداشت" onCancel={() => setDialog(null)}
        onOk={async (p, note) => {
          const x = p[0];
          await run(() => api.post(`/tasks/${id}/reassign`, x.type === "user" ? { userId: x.id, note } : x.type === "group" ? { groups: [x.id], note } : { units: [x.id], note }), "واگذار شد.");
          setDialog(null);
        }} />
      <ReturnDialog open={dialog === "return"} previous={d.actions.returnPrevious} initiator={d.actions.returnInitiator}
        steps={d.actions.returnStep ? d.returnSteps ?? [] : []} onCancel={() => setDialog(null)}
        onOk={async (to, reason, nodeId) => {
          await run(() => api.post(`/tasks/${id}/return`, { to, reason, nodeId: to === "step" ? nodeId : undefined }), "پرونده برگشت داده شد.");
          setDialog(null);
          nav("/kartable");
        }} />
      <TextPrompt open={dialog === "paraf"} title="پاراف" label="یادداشت (اختیاری)" okText="پاراف" onCancel={() => setDialog(null)}
        extra={<SealLine seal={d.seal} />}
        onOk={(note) => attest("paraf", { note: note || undefined }, "پاراف شد.")} />
      <SignDialog open={dialog === "sign"} seal={d.seal} signWith={d.signWith ?? "password"} onCancel={() => setDialog(null)}
        onOk={(secret, note) => attest("sign", { ...secret, note: note || undefined }, "امضا شد.")} />
      <InfoDialog open={dialog === "info"} initiatorName={t.names?.initiator} onCancel={() => setDialog(null)}
        onOk={async (from, question) => { await run(() => api.post(`/tasks/${id}/request-info`, { from, question }), "درخواست فرستاده شد؛ مهلت متوقف شد."); setDialog(null); }} />
    </div>
  );
}

function PrincipalDialog({ open, title, types, multiple, noteLabel, onCancel, onOk, taskId }: {
  open: boolean; title: string; types: Principal["type"][]; multiple?: boolean; noteLabel: string; taskId?: string;
  onCancel: () => void; onOk: (p: Principal[], note: string) => Promise<void>;
}) {
  const [value, setValue] = useState<Principal[]>([]);
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState(false);
  const suggest = useQuery({ queryKey: ["suggest", taskId], queryFn: () => api.get<{ items: any[] }>(`/tasks/${taskId}/suggest-assignee`), enabled: open && !!taskId, retry: false });
  return (
    <Modal title={title} open={open} onCancel={() => { setValue([]); setNote(""); onCancel(); }} okText="ثبت" cancelText="انصراف" confirmLoading={busy}
      okButtonProps={{ disabled: value.length === 0 }} destroyOnHidden
      onOk={async () => { setBusy(true); try { await onOk(value, note.trim()); setValue([]); setNote(""); } catch { /* shown */ } finally { setBusy(false); } }}>
      <PrincipalPicker types={types} multiple={multiple} style={{ width: "100%" }}
        value={multiple ? value : value[0] ?? null} onChange={(v: any) => setValue(multiple ? v ?? [] : v ? [v] : [])} />
      {(suggest.data?.items?.length ?? 0) > 0 && (
        <div style={{ marginTop: 8 }}>
          <span className="muted" style={{ fontSize: 12 }}>پیشنهاد (بار کاری و سرعت): </span>
          {suggest.data!.items.slice(0, 5).map((s: any) => (
            <Tag key={s.userId} style={{ cursor: "pointer" }} onClick={() => setValue([{ type: "user", id: s.userId, name: s.name }])}>
              {s.name} · {faNum(s.openTasks)} کار باز
            </Tag>
          ))}
        </div>
      )}
      <div style={{ marginTop: 12, marginBottom: 6 }}>{noteLabel}</div>
      <Input.TextArea rows={3} value={note} onChange={(e) => setNote(e.target.value)} />
    </Modal>
  );
}

/** The seal an initial or a signature is given over (its start; the whole of it in the tooltip and on the printout). */
function SealLine({ seal }: { seal?: string | null }) {
  return (
    <div className="muted" style={{ fontSize: 12, marginBottom: 12 }}>
      با نام شما، زمان و اثر دادهٔ همین پرونده ثبت می‌شود{seal ? <>: <SealText seal={seal} /></> : "."}
    </div>
  );
}

/** A signature: the person confirms it is them (their two-step sign-in code, else their password) and may add a note. */
function SignDialog({ open, seal, signWith, onCancel, onOk }: {
  open: boolean; seal?: string | null; signWith: "password" | "code";
  onCancel: () => void; onOk: (secret: { password?: string; code?: string }, note: string) => Promise<void>;
}) {
  const [secret, setSecret] = useState("");
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState(false);
  // the authenticator out of reach: one of the person's recovery codes instead (used up by the signature, as at sign-in)
  const [recovery, setRecovery] = useState(false);
  const clear = () => { setSecret(""); setNote(""); setRecovery(false); };
  useEffect(() => { if (!open) clear(); }, [open]);
  return (
    <Modal title="امضا" open={open} okText="امضا" cancelText="انصراف" confirmLoading={busy} okButtonProps={{ disabled: !secret.trim() }} destroyOnHidden
      onCancel={() => { clear(); onCancel(); }}
      onOk={async () => {
        setBusy(true);
        try {
          await onOk(signWith === "code" ? { code: secret.trim() } : { password: secret }, note.trim());
          clear();
        } catch {
          setSecret(""); // a wrong password or code is typed again
        } finally {
          setBusy(false);
        }
      }}>
      <SealLine seal={seal} />
      {signWith === "code" ? (
        <>
          {recovery ? (
            <>
              <div style={{ marginBottom: 6 }}>کد بازیابی</div>
              <Input key="recovery" className="ltr" placeholder="XXXXX-XXXXX-XXXXX" maxLength={23} autoComplete="off" value={secret}
                onChange={(e) => setSecret(e.target.value)} autoFocus />
            </>
          ) : (
            <>
              <div style={{ marginBottom: 6 }}>کد یک‌بارمصرف ورود دومرحله‌ای</div>
              <Input key="app" className="ltr" inputMode="numeric" autoComplete="one-time-code" maxLength={8} value={secret}
                onChange={(e) => setSecret(e.target.value)} autoFocus />
            </>
          )}
          <Button type="link" size="small" style={{ padding: 0, marginTop: 4 }} onClick={() => { setSecret(""); setRecovery(!recovery); }}>
            {recovery ? "کد برنامهٔ احراز هویت را وارد می‌کنم" : "برنامهٔ احراز هویت در دسترس نیست (کد بازیابی)"}
          </Button>
        </>
      ) : (
        <>
          <div style={{ marginBottom: 6 }}>گذرواژهٔ شما</div>
          <Input.Password autoComplete="current-password" value={secret} onChange={(e) => setSecret(e.target.value)} autoFocus />
        </>
      )}
      <div style={{ marginTop: 12, marginBottom: 6 }}>یادداشت (اختیاری)</div>
      <Input.TextArea rows={2} value={note} onChange={(e) => setNote(e.target.value)} />
    </Modal>
  );
}

function ReturnDialog({ open, previous, initiator, steps, onCancel, onOk }: {
  open: boolean; previous: boolean; initiator: boolean; steps: ReturnStep[];
  onCancel: () => void; onOk: (to: string, reason: string, nodeId?: string) => Promise<void>;
}) {
  const first = previous ? "previous" : initiator ? "initiator" : "step";
  const [to, setTo] = useState(first);
  const [node, setNode] = useState<string | undefined>();
  useEffect(() => { if (open) { setTo(first); setNode(undefined); } }, [open, first]);
  return (
    <TextPrompt open={open} title="برگشت پرونده" label="علت برگشت (به گیرنده نشان داده می‌شود)" required okText="برگشت" onCancel={onCancel}
      okDisabled={to === "step" && !node} onOk={(reason) => onOk(to, reason, node)}
      extra={
        <div style={{ marginBottom: 12 }}>
          <Radio.Group value={to} onChange={(e) => setTo(e.target.value)}>
            <Space orientation="vertical">
              <Radio value="previous" disabled={!previous}>به مرحلهٔ قبل (همان انجام‌دهنده)</Radio>
              <Radio value="initiator" disabled={!initiator}>به آغازگر برای اصلاح؛ پس از ارسال دوباره به همین مرحله برمی‌گردد</Radio>
              <Radio value="step" disabled={steps.length === 0}>به یکی از مرحله‌های انجام‌شدهٔ پیشین (همان انجام‌دهنده)</Radio>
            </Space>
          </Radio.Group>
          {to === "step" && (
            <Select style={{ width: "100%", marginTop: 8 }} placeholder="مرحلهٔ مقصد" value={node} onChange={setNode}
              options={steps.map((x) => ({ value: x.nodeId, label: `${x.name} — ${x.byName ?? "—"} · ${formatJalali(x.completedAt, true)}` }))} />
          )}
        </div>
      } />
  );
}

function InfoDialog({ open, initiatorName, onCancel, onOk }: { open: boolean; initiatorName?: string; onCancel: () => void; onOk: (from: string, question: string) => Promise<void> }) {
  const [mode, setMode] = useState("initiator");
  const [user, setUser] = useState<Principal | null>(null);
  return (
    <TextPrompt open={open} title="درخواست اطلاعات" label="پرسش" required okText="فرستادن" onCancel={onCancel}
      onOk={(q) => onOk(mode === "initiator" ? "initiator" : user?.id ?? "", q)}
      extra={
        <div style={{ marginBottom: 12 }}>
          <Radio.Group value={mode} onChange={(e) => setMode(e.target.value)}>
            <Radio value="initiator">از آغازگر{initiatorName ? ` (${initiatorName})` : ""}</Radio>
            <Radio value="user">از همکار</Radio>
          </Radio.Group>
          {mode === "user" && <PrincipalPicker types={["user"]} value={user} onChange={setUser} style={{ width: "100%", marginTop: 8 }} />}
          <div className="muted" style={{ fontSize: 12, marginTop: 6 }}>تا رسیدن پاسخ، مهلت این کار متوقف می‌شود.</div>
        </div>
      } />
  );
}
