// Labels, tags and small pieces shared by the pages of the process module.
import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { Link, useBlocker, type BlockerFunction } from "react-router";
import { App, Button, Empty, Input, List, Modal, Tag, Timeline, Tooltip, Typography, Upload, message } from "antd";
import { PaperClipOutlined, UploadOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import type { Attachment, DecisionRecord, TaskRiskTag, TimelineEntry } from "./api";
import "./process.css";

export const INSTANCE_STATUS: Record<string, { label: string; color: string }> = {
  active: { label: "در جریان", color: "processing" },
  suspended: { label: "معلق", color: "warning" },
  completed: { label: "پایان‌یافته", color: "success" },
  cancelled: { label: "لغوشده", color: "default" },
  failed: { label: "ناموفق", color: "error" },
};

export const TASK_STATUS: Record<string, { label: string; color: string }> = {
  open: { label: "باز", color: "processing" },
  waiting: { label: "در انتظار اطلاعات", color: "warning" },
  completed: { label: "انجام‌شده", color: "success" },
  cancelled: { label: "لغوشده", color: "default" },
  returned: { label: "برگشت‌خورده", color: "orange" },
};

export const TASK_KIND: Record<string, string> = {
  user: "کار", approval: "تأیید", manual: "کار دستی", rework: "اصلاح درخواست", info: "درخواست اطلاعات",
};

export const SLA: Record<string, { label: string; color: string }> = {
  on_track: { label: "در مهلت", color: "green" },
  at_risk: { label: "نزدیک به مهلت", color: "gold" },
  breached: { label: "گذشته از مهلت", color: "red" },
};

export const ACTION_LABEL: Record<string, string> = {
  claim: "برداشت کار", unclaim: "رها کردن کار", forward: "ارجاع", delegate: "تفویض", cc: "رونوشت", return: "برگشت",
  request_info: "درخواست اطلاعات", answer_info: "پاسخ درخواست اطلاعات", resume: "ادامهٔ کار", reassign: "واگذاری دوباره",
  escalate: "تشدید", remind: "یادآوری", paraf: "پاراف", sign: "امضا", recall: "بازپس‌گیری ارجاع", sla_goal: "گذشت زمان هدف", sla_deadline: "گذشت مهلت", committee_decision: "تصمیم کمیته",
};

/** How a signature was confirmed. */
export const SIGN_METHOD: Record<string, string> = { password: "با گذرواژه", code: "با کد یک‌بارمصرف", recovery_code: "با کد بازیابی" };

/** The seal (HMAC-SHA-256 keyed by the server) of the case data an initial or a signature was given over: its start, the whole of it on hover. */
export function SealText({ seal, full }: { seal: string; full?: boolean }) {
  return (
    <bdi dir="ltr" className="raval-seal" title={seal}>
      {full ? seal : `${seal.slice(0, 16)}…`}
    </bdi>
  );
}

export const NODE_LABEL: Record<string, string> = {
  startEvent: "شروع", endEvent: "پایان", userTask: "کار کاربر", manualTask: "کار دستی", serviceTask: "کار سرویس", scriptTask: "اسکریپت",
  sendTask: "ارسال پیام", receiveTask: "دریافت پیام", businessRuleTask: "قاعدهٔ کسب‌وکار", subProcess: "زیرفرایند", callActivity: "فراخوانی فرایند",
  intermediateCatchEvent: "انتظار", intermediateThrowEvent: "ارسال رویداد", boundaryEvent: "رویداد مرزی", task: "کار",
};

/**
 * A case number (1405-00042, LN-1405-00042) inside Persian text. Digits after Persian letters count as Arabic numbers in
 * the bidi algorithm and the hyphen does not join them, so without isolation the parts swap places (00042-1405).
 */
export function CaseNumber({ value, fallback = "—" }: { value?: string | null; fallback?: ReactNode }) {
  if (!value) return <>{fallback}</>;
  return <bdi dir="ltr" className="num">{value}</bdi>;
}

/** The same isolation for plain-text strings (titles, toasts): LRI (U+2066) … PDI (U+2069) around the code. */
const LRI = String.fromCharCode(0x2066);
const PDI = String.fromCharCode(0x2069);
export const ltrText = (value?: string | null) => (value ? LRI + value + PDI : "");

/** The engine's own outcome keys (default outcomes of tasks, returns, corrections, answers), for rows without a label. */
export const OUTCOME_LABEL: Record<string, string> = {
  approve: "تأیید", reject: "رد", done: "انجام شد", returned: "برگشت‌خورده", resubmit: "ارسال دوباره", withdraw: "انصراف از درخواست",
  answer: "پاسخ داده شد", cancelled: "لغو شد", error: "خطا",
};

/** What a person reads for an outcome: the server's label, else the step's own outcome, else the built-in label, else the key. */
export function outcomeText(key?: string | null, label?: string | null, outcomes?: { key: string; label?: string }[]): string {
  if (!key) return "";
  return label || outcomes?.find((o) => o.key === key)?.label || OUTCOME_LABEL[key] || key;
}

export function OutcomeTag({ outcome, label, outcomes }: { outcome?: string | null; label?: string | null; outcomes?: { key: string; label?: string }[] }) {
  if (!outcome) return null;
  return <Tag>{outcomeText(outcome, label, outcomes)}</Tag>;
}

export function StatusTag({ status }: { status: string }) {
  const s = INSTANCE_STATUS[status] ?? { label: status, color: "default" };
  return <Tag color={s.color}>{s.label}</Tag>;
}

export function TaskStatusTag({ status }: { status: string }) {
  const s = TASK_STATUS[status] ?? { label: status, color: "default" };
  return <Tag color={s.color}>{s.label}</Tag>;
}

export function SlaTag({ status, dueAt }: { status?: string; dueAt?: string | null }) {
  if (!dueAt && (!status || status === "on_track")) return null;
  const s = SLA[status ?? "on_track"] ?? SLA.on_track;
  return (
    <Tag color={s.color} title={dueAt ? `مهلت: ${formatJalali(dueAt, true)}` : undefined}>
      {s.label}
      {dueAt ? ` · ${relativeTime(dueAt)}` : ""}
    </Tag>
  );
}

/** What an SLA-breach prediction rests on. */
export const RISK_BASIS: Record<string, string> = {
  step: "سابقهٔ همین مرحله",
  process: "سابقهٔ همین فرایند",
  heuristic: "زمان کاری سپری‌شده از مهلت",
  overdue: "گذشته از مهلت",
  none: "بی‌مهلت",
};
const RISK_COLOR: Record<string, string> = { low: "green", medium: "gold", high: "volcano", breached: "red" };

/** «احتمال گذشتن از مهلت ۷۲٪ · پایان محتمل … · مبنا: سابقهٔ همین مرحله (۴۰ کار پیشین)» */
export function riskDetails(r: TaskRiskTag): string {
  const parts: string[] = [];
  if (r.risk != null && r.level !== "breached") parts.push(`احتمال گذشتن از مهلت ${faNum(Math.round(r.risk * 100))}٪`);
  if (r.expectedFinish) parts.push(`پایان محتمل ${formatJalali(r.expectedFinish, true)}`);
  parts.push(`مبنا: ${RISK_BASIS[r.basis] ?? r.basis}${r.samples != null ? ` (${faNum(r.samples)} کار پیشین)` : ""}`);
  return parts.join(" · ");
}

/**
 * The predicted SLA-breach risk of an open task (low, medium or high, with its probability); the probable finish and the
 * basis on hover. Nothing for a task without a due time or past it (the SLA tag says so).
 */
export function SlaRiskTag({ risk }: { risk?: TaskRiskTag | null }) {
  if (!risk || risk.level === "none" || risk.level === "breached") return null;
  return (
    <Tooltip title={riskDetails(risk)}>
      <Tag color={RISK_COLOR[risk.level]} data-risk={risk.level}>
        {risk.levelLabel}{risk.risk != null ? ` · ${faNum(Math.round(risk.risk * 100))}٪` : ""}
      </Tag>
    </Tooltip>
  );
}

export function DateText({ value, withTime = true }: { value?: string | null; withTime?: boolean }) {
  if (!value) return <span className="muted">—</span>;
  return <span title={formatJalali(value, true)}>{formatJalali(value, withTime)}</span>;
}

/** What a step decided with: the table, the version the case's process version decides with and the matched rules. */
export function DecisionLine({ record }: { record: DecisionRecord }) {
  const rules = record.matchedRules ?? [];
  return (
    <div className="muted">
      جدول تصمیم «{record.name}» نسخهٔ {faNum(record.version)} —{" "}
      {rules.length === 0 ? "هیچ قاعده‌ای منطبق نشد" : `${rules.length === 1 ? "قاعدهٔ منطبق" : "قاعده‌های منطبق"}: ${rules.map((n) => faNum(n)).join("، ")}`}
    </div>
  );
}

/** The case history: steps, kartable actions (with margin notes) and comments, oldest first. */
export function CaseTimeline({ items }: { items: TimelineEntry[] }) {
  if (items.length === 0) return <Empty description="هنوز رویدادی ثبت نشده است" />;
  return (
    <Timeline
      className="raval-timeline"
      items={items.map((e) => {
        let color = "gray";
        let title: ReactNode;
        let content: ReactNode = null;
        if (e.type === "activity") {
          const kind = NODE_LABEL[e.nodeType ?? ""] ?? "مرحله";
          color = !e.endedAt ? "blue" : e.outcome === "cancelled" ? "gray" : "green";
          title = (
            <span>
              <b>{e.nodeName ?? kind}</b> <span className="muted">({kind})</span>
            </span>
          );
          content = (
            <>
              {e.actorName && (
                <div>
                  {e.actorName}
                  {e.onBehalfOfName && <span className="muted"> به جانشینی از {e.onBehalfOfName}</span>}
                </div>
              )}
              {e.decision && <DecisionLine record={e.decision} />}
              {e.outcome && e.outcome !== "cancelled" && <OutcomeTag outcome={e.outcome} label={e.outcomeLabel} />}
              {e.outcome === "cancelled" && <Tag>لغو شد</Tag>}
              {!e.endedAt && <Tag color="blue">در جریان</Tag>}
            </>
          );
        } else if (e.type === "action") {
          const sealed = e.action === "paraf" || e.action === "sign";
          color = e.action === "committee_decision" ? (e.data?.approved ? "green" : "red")
            : e.action === "return" || e.action === "sla_goal" ? "orange" : e.action === "escalate" || e.action === "sla_deadline" ? "red" : sealed ? "green" : "purple";
          title = (
            <span>
              <b>{ACTION_LABEL[e.action ?? ""] ?? e.action}</b>
              {e.action === "escalate" && e.data?.label && <> — {e.data.label}{e.data.round > 1 && ` (بار ${faNum(e.data.round)})`}</>}
              {e.action === "committee_decision" && e.data && (
                <>
                  {" "}— {e.data.title}: {e.data.outcomeLabel ?? e.data.outcome}
                  {e.data.minutesId && e.data.instanceId && <> · <Link to={`/instances/${e.data.instanceId}/minutes/${e.data.minutesId}`}>صورتجلسه</Link></>}
                </>
              )}
              {(e.action === "sla_goal" || e.action === "sla_deadline") && !e.taskId && " پرونده"}
              {e.action === "return" && e.data?.step ? (
                <> به «{e.data.step}»{e.data.targetName && <> ({e.data.targetName})</>}</>
              ) : (
                <>
                  {e.targetName && <> به {e.targetName}</>}
                  {e.data?.targetName && !e.targetName && <> به {e.data.targetName}</>}
                </>
              )}
              {e.taskName && <span className="muted"> — {e.taskName}</span>}
            </span>
          );
          content = (
            <>
              {e.actorName && <div className="muted">{e.actorName}{e.onBehalfOfName && ` به جانشینی از ${e.onBehalfOfName}`}</div>}
              {sealed && typeof e.data?.seal === "string" && (
                <div className="muted" style={{ fontSize: 12 }}>
                  اثر داده: <SealText seal={e.data.seal} />
                  {e.action === "sign" && e.data.method && <> · {SIGN_METHOD[e.data.method] ?? e.data.method}</>}
                  {e.data.bulk && <> · گروهی</>}
                </div>
              )}
              {e.note && <div className="raval-margin-note">{e.note}</div>}
            </>
          );
        } else {
          color = "cyan";
          title = (
            <span>
              نظر <b>{e.actorName}</b>
              {e.taskName && <span className="muted"> — {e.taskName}</span>}
            </span>
          );
          content = <Typography.Paragraph style={{ marginBottom: 0, whiteSpace: "pre-wrap" }}>{e.note}</Typography.Paragraph>;
        }
        return {
          key: e.type + e.key,
          color,
          title: <span className="muted" style={{ fontSize: 12 }}>{formatJalali(e.at, true)}</span>,
          content: (
            <div>
              <div>{title}</div>
              {content}
            </div>
          ),
        };
      })}
    />
  );
}

/** Files of a case with an upload button (blobs go to /api/files, then are attached to the case or task). */
export function AttachmentList({ items, onAttach, canAttach }: { items: Attachment[]; onAttach?: (blobIds: string[]) => Promise<void>; canAttach?: boolean }) {
  const [busy, setBusy] = useState(false);
  return (
    <>
      <List
        size="small"
        dataSource={items}
        locale={{ emptyText: "فایلی پیوست نشده است" }}
        renderItem={(a) => (
          <List.Item>
            <a href={api.fileUrl(a.blobId, true)} target="_blank" rel="noreferrer">
              <PaperClipOutlined /> {a.name}
            </a>
            <span className="muted" style={{ fontSize: 12 }}>
              {a.uploadedByName} · {formatJalali(a.createdAt, true)}
            </span>
          </List.Item>
        )}
      />
      {canAttach && onAttach && (
        <Upload
          multiple
          showUploadList={false}
          customRequest={async ({ file, onSuccess, onError }) => {
            setBusy(true);
            try {
              const up = await api.upload([file as File]);
              await onAttach(up.map((u) => u.id));
              onSuccess?.(up);
              message.success("فایل پیوست شد.");
            } catch (e: any) {
              message.error(errorMessage(e));
              onError?.(e);
            } finally {
              setBusy(false);
            }
          }}
        >
          <Button icon={<UploadOutlined />} loading={busy} style={{ marginTop: 8 }}>
            پیوست فایل
          </Button>
        </Upload>
      )}
    </>
  );
}

/** A small modal asking for one text (reason, note, question); okDisabled holds it while the extra part is incomplete. */
export function TextPrompt({ open, title, label, required, onCancel, onOk, okText, extra, okDisabled }: {
  open: boolean;
  title: string;
  label: string;
  required?: boolean;
  onCancel: () => void;
  onOk: (text: string) => Promise<void>;
  okText?: string;
  extra?: ReactNode;
  okDisabled?: boolean;
}) {
  const [text, setText] = useState("");
  const [busy, setBusy] = useState(false);
  return (
    <Modal
      title={title}
      open={open}
      okText={okText ?? "ثبت"}
      cancelText="انصراف"
      confirmLoading={busy}
      okButtonProps={{ disabled: (required && !text.trim()) || okDisabled }}
      onCancel={() => { setText(""); onCancel(); }}
      onOk={async () => {
        setBusy(true);
        try {
          await onOk(text.trim());
          setText("");
        } catch {
          /* the caller shows the error; the dialog stays open */
        } finally {
          setBusy(false);
        }
      }}
      destroyOnHidden
    >
      {extra}
      <div style={{ marginBottom: 6 }}>{label}</div>
      <Input.TextArea rows={4} value={text} onChange={(e) => setText(e.target.value)} autoFocus />
    </Modal>
  );
}

/**
 * Asks before unsaved changes are lost: the browser's own prompt when the tab is closed or reloaded, a confirmation
 * when the person leaves the page inside the app. `allowLeave()` lets the page's own navigation through (after a delete).
 */
export function useUnsavedChanges(dirty: boolean) {
  const { modal } = App.useApp();
  const state = useRef({ dirty, leaving: false });
  state.current.dirty = dirty;
  useEffect(() => {
    if (!dirty) return;
    const ask = (e: BeforeUnloadEvent) => { e.preventDefault(); e.returnValue = ""; };
    window.addEventListener("beforeunload", ask);
    return () => window.removeEventListener("beforeunload", ask);
  }, [dirty]);
  const blocker = useBlocker(useCallback<BlockerFunction>(({ currentLocation, nextLocation }) =>
    state.current.dirty && !state.current.leaving && currentLocation.pathname !== nextLocation.pathname, []));
  useEffect(() => {
    if (blocker.state !== "blocked") return;
    modal.confirm({
      title: "تغییرهای ذخیره‌نشده", content: "تغییرهای این صفحه ذخیره نشده‌اند. بدون ذخیره خارج می‌شوید؟",
      okText: "خروج بدون ذخیره", cancelText: "ماندن", okButtonProps: { danger: true },
      onOk: () => blocker.proceed(), onCancel: () => blocker.reset(),
    });
  }, [blocker, modal]);
  return { allowLeave: () => { state.current.leaving = true; } };
}

export const faSize = (n: number) => (n > 1024 * 1024 ? `${(n / 1024 / 1024).toFixed(1)} MB` : `${Math.ceil(n / 1024)} KB`);
