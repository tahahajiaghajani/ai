import { Fragment, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Link, useSearchParams } from "react-router";
import { Alert, Button, Card, Col, Empty, Popconfirm, Popover, Row, Space, Spin, Tag, Timeline, Tooltip, Typography, message, theme } from "antd";
import {
  BranchesOutlined, CommentOutlined, DeleteOutlined, EditOutlined, LinkOutlined, LockOutlined, PaperClipOutlined, ReloadOutlined, ThunderboltOutlined,
} from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, ApiError, errorMessage } from "@/app/api";
import { formatValue } from "@/components/forms/format";
import { PersonAvatar } from "@/components/PersonAvatar";
import { fieldByKey, STATUS_LABELS, type FieldComponent, type FormSchema } from "@/components/forms/schema";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { automationApi, type RunItem } from "@/modules/automation/api";
import { triggerLabel } from "@/modules/automation/model";
import { RunStatusTag } from "@/modules/automation/parts";
import { RecordAutomationPanel } from "@/modules/automation/RecordAutomationPanel";
import type { InstanceDetail, TimelineEntry } from "@/modules/process/api";
import { ACTION_LABEL as CASE_ACTION_LABEL, NODE_LABEL, OutcomeTag } from "@/modules/process/shared";
import type { RecordView } from "../api";
import { collabApi, collabKeys, type CommentItem, type HistoryEntry, type LinkItem } from "./api";
import { CommentFiles } from "./AttachmentsPanel";
import { CommentComposer } from "./CommentComposer";
import { LinkedRecord } from "./LinksPanel";
import { Markdown } from "./Markdown";
import { mentionSegments } from "./mentions";
import {
  ACTIVITY_KINDS, commentActivities, commentKey, countByKind, filterActivity, historyActivities, linkActivities, mergeActivity, processActivities,
  runActivities, type ActivityItem, type ActivityKind,
} from "./stream";

/** A source the person may not read (403/404: no history permission, a case they do not take part in) is simply absent. */
const hidden = (e: unknown) => e instanceof ApiError && e.status >= 400 && e.status < 500;

/**
 * The record's activity: comments (with the comment box and @mentions), history, links, automation runs on the record
 * and the steps of its case, merged by time and filterable by kind. Every source is its own module's endpoint, trimmed
 * for the person by the server; the automation panel (manual buttons, run log) sits beside the stream when it has
 * something to show. `?comment=<id>` (the link of a mention) brings that comment into view.
 */
export function ActivityStream({ formId, recordId, view }: { formId: string; recordId: string; view: RecordView }) {
  const qc = useQueryClient();
  const [params] = useSearchParams();
  const focus = params.get("comment");
  const [kinds, setKinds] = useState<ActivityKind[]>([]);
  const p = view.permissions;
  const caseId = view.record.processInstanceId ?? undefined;

  const comments = useQuery({ queryKey: collabKeys.comments(recordId), queryFn: () => collabApi.comments(formId, recordId) });
  const history = useQuery({ queryKey: collabKeys.history(recordId), queryFn: () => collabApi.history(formId, recordId), enabled: p.history });
  const links = useQuery({ queryKey: collabKeys.links(recordId), queryFn: () => collabApi.links(formId, recordId) });
  const runs = useQuery({ queryKey: collabKeys.runs(recordId), queryFn: () => automationApi.recordRuns(recordId) });
  const manual = useQuery({ queryKey: collabKeys.manual(recordId), queryFn: () => automationApi.manual(recordId) });
  const instance = useQuery({
    queryKey: collabKeys.instance(caseId ?? ""),
    queryFn: () => api.get<InstanceDetail>(`/instances/${caseId}`),
    enabled: !!caseId,
  });
  const sources = [comments, history, links, runs, instance];

  const all = useMemo(
    () => mergeActivity(
      commentActivities(comments.data),
      historyActivities(p.history ? history.data : undefined),
      linkActivities(links.data?.items),
      runActivities(runs.data),
      processActivities(instance.data?.timeline),
    ),
    [comments.data, history.data, links.data, runs.data, instance.data, p.history],
  );
  const counts = countByKind(all);
  const shown = filterActivity(all, kinds);

  // a mention's link opens the comment it points to
  const scrolled = useRef<string | null>(null);
  useEffect(() => {
    if (!focus || scrolled.current === focus || !all.some((i) => i.key === commentKey(focus))) return;
    scrolled.current = focus;
    setTimeout(() => document.getElementById(`activity-${commentKey(focus)}`)?.scrollIntoView({ behavior: "smooth", block: "center" }), 50);
  }, [focus, all]);

  const refresh = () => {
    for (const key of [collabKeys.comments(recordId), collabKeys.history(recordId), collabKeys.links(recordId), collabKeys.runs(recordId), collabKeys.manual(recordId)])
      qc.invalidateQueries({ queryKey: key });
    if (caseId) qc.invalidateQueries({ queryKey: collabKeys.instance(caseId) });
  };
  const sent = () => {
    qc.invalidateQueries({ queryKey: collabKeys.comments(recordId) });
    qc.invalidateQueries({ queryKey: collabKeys.attachments(recordId) }); // the files it carries
    qc.invalidateQueries({ queryKey: collabKeys.watchers(recordId) }); // writing a comment makes one a watcher
  };

  const loading = sources.some((s) => s.isLoading);
  const failed = sources.some((s) => s.error && !hidden(s.error));
  const side = (runs.data?.length ?? 0) > 0 || (manual.data?.length ?? 0) > 0;
  const deleted = !!view.record.deletedAt;

  const stream = (
    <Card
      size="small"
      title={
        <Space wrap size={4}>
          <Tag.CheckableTag checked={kinds.length === 0} onChange={() => setKinds([])}>همه ({faNum(all.length)})</Tag.CheckableTag>
          {ACTIVITY_KINDS.filter((k) => counts[k.key] > 0 || k.key === "comment").map((k) => (
            <Tag.CheckableTag key={k.key} checked={kinds.includes(k.key)}
              onChange={(on) => setKinds(on ? [...kinds, k.key] : kinds.filter((x) => x !== k.key))}>
              {k.label} ({faNum(counts[k.key])})
            </Tag.CheckableTag>
          ))}
        </Space>
      }
      extra={
        <Space size={4}>
          {caseId && instance.data && <Link to={`/instances/${caseId}`}>پرونده</Link>}
          <Tooltip title="تازه کردن"><Button size="small" type="text" icon={<ReloadOutlined />} onClick={refresh} /></Tooltip>
        </Space>
      }
    >
      {p.comment && !deleted && (
        <div style={{ marginBottom: 16 }}>
          <CommentComposer formId={formId} recordId={recordId} onSent={sent} internalAllowed={!!p.internalComments} />
        </div>
      )}
      {failed && <Alert type="warning" showIcon style={{ marginBottom: 12 }} title="بخشی از فعالیت‌ها بارگذاری نشد؛ دوباره تازه کنید." />}
      {loading && all.length === 0 ? <Spin /> : shown.length === 0 ? (
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={kinds.length ? "فعالیتی از این نوع نیست" : "هنوز فعالیتی ثبت نشده است"} />
      ) : (
        <Timeline
          items={shown.map((item) => ({
            key: item.key,
            color: colorOf(item),
            icon: iconOf(item),
            content: (
              <div id={`activity-${item.key}`}>
                <ActivityRow item={item} schema={view.schema} formId={formId} recordId={recordId} focused={item.key === (focus ? commentKey(focus) : "")} />
              </div>
            ),
          }))}
        />
      )}
    </Card>
  );

  // the stream keeps its place in the tree when the side column appears (a comment being written is not lost)
  return (
    <Row gutter={[16, 16]}>
      <Col xs={24} xl={side ? 16 : 24}>{stream}</Col>
      {side && <Col xs={24} xl={8}><RecordAutomationPanel recordId={recordId} /></Col>}
    </Row>
  );
}

// ------------------------------------------------------------------------------------------ one item

const HISTORY_LABEL: Record<string, string> = {
  create: "ثبت", update: "ویرایش", status: "تغییر وضعیت", delete: "حذف", restore: "بازگردانی", attach: "پیوست فایل", detach: "برداشتن پیوست",
  upgrade: "انتقال به نسخهٔ تازهٔ فرم",
};
const HISTORY_COLOR: Record<string, string> = {
  create: "green", update: "blue", status: "purple", delete: "red", restore: "orange", attach: "cyan", detach: "gray", upgrade: "geekblue",
};

function colorOf(i: ActivityItem): string {
  switch (i.kind) {
    case "comment": return "blue";
    case "history": return HISTORY_COLOR[i.history!.action] ?? "blue";
    case "link": return i.linkEvent === "removed" ? "gray" : "cyan";
    case "automation": return i.run!.status === "failed" ? "red" : "purple";
    default: return i.step?.type === "activity" && !i.step.endedAt ? "blue" : "green";
  }
}

function iconOf(i: ActivityItem): ReactNode {
  switch (i.kind) {
    case "comment": return <CommentOutlined />;
    case "history": return i.history!.action === "attach" || i.history!.action === "detach" ? <PaperClipOutlined /> : <EditOutlined />;
    case "link": return <LinkOutlined />;
    case "automation": return <ThunderboltOutlined />;
    default: return <BranchesOutlined />;
  }
}

function When({ at }: { at: string }) {
  return <Tooltip title={formatJalali(at, true)}><span className="muted" style={{ fontSize: 12 }}>{relativeTime(at)}</span></Tooltip>;
}

function ActivityRow({ item, schema, formId, recordId, focused }: { item: ActivityItem; schema: FormSchema; formId: string; recordId: string; focused: boolean }) {
  switch (item.kind) {
    case "comment": return <CommentRow c={item.comment!} formId={formId} recordId={recordId} focused={focused} />;
    case "history": return <HistoryRow h={item.history!} schema={schema} />;
    case "link": return <LinkRow l={item.link!} event={item.linkEvent!} at={item.at} actor={item.actor} />;
    case "automation": return <RunRow r={item.run!} />;
    default: return <StepRow e={item.step!} />;
  }
}

function CommentRow({ c, formId, recordId, focused }: { c: CommentItem; formId: string; recordId: string; focused: boolean }) {
  const qc = useQueryClient();
  const { token } = theme.useToken();
  const [editing, setEditing] = useState(false);
  const internal = c.visibility === "internal";
  // the server decides again: an edit after the window closed is refused with its reason
  const editable = c.mine && !!c.editableUntil && new Date(c.editableUntil).getTime() > Date.now();
  const remove = async () => {
    try {
      await collabApi.removeComment(formId, recordId, c.id);
      qc.invalidateQueries({ queryKey: collabKeys.comments(recordId) });
      qc.invalidateQueries({ queryKey: collabKeys.attachments(recordId) }); // its files go with it
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const edited = () => {
    setEditing(false);
    qc.invalidateQueries({ queryKey: collabKeys.comments(recordId) });
  };
  // the people and the groups and units the comment named are marked (the name on hover)
  const marked = (text: string) =>
    mentionSegments(text, c.mentions, c.groupMentions).map((s, i) =>
      s.mention ? (
        <Tooltip key={i} title={s.mention.name}>
          <bdi dir="ltr" style={{ color: token.colorPrimary, fontWeight: 500 }}>{s.text}</bdi>
        </Tooltip>
      ) : s.group ? (
        <Tooltip key={i} title={s.group.type === "group" ? "گروه" : "واحد سازمانی"}>
          <span style={{ color: token.colorPrimary, fontWeight: 500 }}>{s.text}</span>
        </Tooltip>
      ) : <span key={i}>{s.text}</span>,
    );
  const box = focused
    ? { background: token.colorPrimaryBg, borderRadius: token.borderRadius, padding: "4px 8px" }
    : internal ? { background: token.colorWarningBg, borderRadius: token.borderRadius, padding: "4px 8px" } : undefined;
  return (
    <div style={box}>
      <Space wrap size={6}>
        <PersonAvatar name={c.authorName} />
        <b>{c.authorName ?? "—"}</b>
        <When at={c.createdAt} />
        {internal && (
          <Tooltip title="فقط کسانی که این رکورد را با دسترسی خود می‌بینند این نظر را می‌خوانند، نه ثبت‌کنندهٔ آن.">
            <Tag icon={<LockOutlined />} color="gold" style={{ marginInlineEnd: 0 }}>داخلی</Tag>
          </Tooltip>
        )}
        {c.editedAt && <EditedLink c={c} formId={formId} recordId={recordId} />}
        {editable && !editing && (
          <Tooltip title={`ویرایش تا ${formatJalali(c.editableUntil!, true)}`}>
            <Button size="small" type="text" icon={<EditOutlined />} aria-label="ویرایش نظر" onClick={() => setEditing(true)} />
          </Tooltip>
        )}
        {c.mine && (
          <Popconfirm title="نظر حذف شود؟" okText="حذف" cancelText="انصراف" onConfirm={remove}>
            <Button size="small" type="text" danger icon={<DeleteOutlined />} aria-label="حذف نظر" />
          </Popconfirm>
        )}
      </Space>
      {editing ? (
        <div style={{ marginTop: 6 }}>
          <CommentComposer formId={formId} recordId={recordId} onSent={edited} onCancel={() => setEditing(false)}
            edit={{ commentId: c.id, body: c.body, internal, groups: c.groupMentions, files: c.attachments?.length ?? 0 }} />
        </div>
      ) : (
        <>
          {c.body && <div style={{ marginTop: 4 }}><Markdown text={c.body} renderText={marked} /></div>}
          <CommentFiles files={c.attachments ?? []} />
        </>
      )}
    </div>
  );
}

/** «ویرایش‌شده»: the texts the comment's edits replaced, newest first, for everyone who reads the comment. */
function EditedLink({ c, formId, recordId }: { c: CommentItem; formId: string; recordId: string }) {
  const [open, setOpen] = useState(false);
  const edits = useQuery({
    queryKey: ["record-comment-edits", c.id, c.edits ?? 0, recordId],
    queryFn: () => collabApi.commentEdits(formId, recordId, c.id),
    enabled: open,
  });
  const content = edits.isLoading ? <Spin size="small" /> : edits.error ? <Typography.Text type="danger">{errorMessage(edits.error)}</Typography.Text> : (
    <div style={{ maxWidth: 440, maxHeight: 320, overflowY: "auto" }}>
      {(edits.data ?? []).map((e) => (
        <div key={e.id} style={{ marginBottom: 8 }}>
          <div className="muted" style={{ fontSize: 12 }}>
            {formatJalali(e.writtenAt, true)} تا {formatJalali(e.replacedAt, true)}{e.replacedByName ? ` · ${e.replacedByName}` : ""}
          </div>
          <Markdown text={e.body} />
        </div>
      ))}
    </div>
  );
  return (
    <Popover open={open} onOpenChange={setOpen} trigger="click" title="متن‌های پیشین" content={content}>
      <Tooltip title={`ویرایش: ${formatJalali(c.editedAt!, true)}`}>
        <Button size="small" type="link" style={{ paddingInline: 0 }}>ویرایش‌شده{c.edits ? ` (${faNum(c.edits)})` : ""}</Button>
      </Tooltip>
    </Popover>
  );
}

function HistoryRow({ h, schema }: { h: HistoryEntry; schema: FormSchema }) {
  const show = (key: string, type: string | null | undefined, v: unknown) => {
    if (key === "$status") return STATUS_LABELS[String(v)] ?? String(v ?? "");
    const f = fieldByKey(schema, key) ?? ({ key, type: type ?? "text", label: key } as FieldComponent);
    const text = formatValue(f, v);
    return text === "" ? <span className="muted">(خالی)</span> : text;
  };
  if (h.action === "attach" || h.action === "detach") {
    // the files attached ({to}) or removed ({from}), by name
    const c = h.changes["$attachments"];
    const side = h.action === "attach" ? c?.to : c?.from;
    const files = (Array.isArray(side) ? side : []) as { name?: string }[];
    return (
      <Space wrap size={6}>
        <Tag color={HISTORY_COLOR[h.action]} style={{ marginInlineEnd: 0 }}>{HISTORY_LABEL[h.action]}</Tag>
        <span>{h.changedByName ?? "سامانه"}</span>
        <span>{files.map((f, i) => <Fragment key={i}>{i > 0 && "، "}«<bdi>{f.name ?? "—"}</bdi>»</Fragment>)}</span>
        <When at={h.changedAt} />
      </Space>
    );
  }
  const changes = h.action === "create" ? [] : Object.entries(h.changes);
  return (
    <div>
      <Space wrap size={6}>
        <Tag color={HISTORY_COLOR[h.action]} style={{ marginInlineEnd: 0 }}>{HISTORY_LABEL[h.action] ?? h.action}</Tag>
        <span>{h.changedByName ?? "سامانه"}</span>
        <When at={h.changedAt} />
      </Space>
      {changes.length > 0 && (
        <ul style={{ margin: "4px 0 0", paddingInlineStart: 18 }}>
          {changes.slice(0, 8).map(([key, c]) => (
            <li key={key}>
              «{c.label}»: <span className={c.masked ? "ltr muted" : undefined}>{show(key, c.type, c.from)}</span>
              {" ← "}
              <span className={c.masked ? "ltr muted" : undefined}><b>{show(key, c.type, c.to)}</b></span>
            </li>
          ))}
          {changes.length > 8 && <li className="muted">و {faNum(changes.length - 8)} فیلد دیگر (زبانهٔ تاریخچه)</li>}
        </ul>
      )}
    </div>
  );
}

function LinkRow({ l, event, at, actor }: { l: LinkItem; event: "added" | "removed"; at: string; actor?: string | null }) {
  return (
    <Space wrap size={6}>
      <span>{actor ?? "—"}</span>
      <span>{event === "added" ? "پیوند داد:" : "پیوند را برداشت:"}</span>
      <Tag style={{ marginInlineEnd: 0 }}>{l.label}</Tag>
      <LinkedRecord link={l} />
      <When at={at} />
    </Space>
  );
}

function RunRow({ r }: { r: RunItem }) {
  const messages = r.status === "skipped" ? [] : (r.actions ?? []).filter((a) => a.message).map((a) => a.message!);
  return (
    <div>
      <Space wrap size={6}>
        <span>قاعدهٔ <b>{r.ruleName}</b></span>
        <span className="muted">{r.triggerLabel ?? triggerLabel(r.trigger)}{r.actorName ? ` · ${r.actorName}` : ""}</span>
        <RunStatusTag status={r.status} skipCode={r.skipCode} />
        <When at={r.createdAt} />
      </Space>
      {r.error && <div><Typography.Text type={r.status === "failed" ? "danger" : "secondary"}>{r.error}</Typography.Text></div>}
      {messages.length > 0 && (
        <ul style={{ margin: "4px 0 0", paddingInlineStart: 18 }}>
          {messages.map((m, i) => <li key={i} className="muted">{m}</li>)}
        </ul>
      )}
    </div>
  );
}

function StepRow({ e }: { e: TimelineEntry }) {
  if (e.type === "activity") {
    const kind = NODE_LABEL[e.nodeType ?? ""] ?? "مرحله";
    return (
      <Space wrap size={6}>
        <span><b>{e.nodeName ?? kind}</b> <span className="muted">({kind})</span></span>
        {e.actorName && <span>{e.actorName}{e.onBehalfOfName && <span className="muted"> به جانشینی از {e.onBehalfOfName}</span>}</span>}
        {e.outcome && e.outcome !== "cancelled" && <OutcomeTag outcome={e.outcome} label={e.outcomeLabel} />}
        {e.outcome === "cancelled" && <Tag>لغو شد</Tag>}
        {!e.endedAt && <Tag color="blue">در جریان</Tag>}
        <When at={e.at} />
      </Space>
    );
  }
  if (e.type === "action")
    return (
      <div>
        <Space wrap size={6}>
          <b>{CASE_ACTION_LABEL[e.action ?? ""] ?? e.action}</b>
          {(e.targetName || e.data?.targetName) && <span>به {e.targetName ?? e.data?.targetName}</span>}
          {e.taskName && <span className="muted">— {e.taskName}</span>}
          {e.actorName && <span className="muted">{e.actorName}</span>}
          <When at={e.at} />
        </Space>
        {e.note && <div style={{ whiteSpace: "pre-wrap" }}>{e.note}</div>}
      </div>
    );
  return (
    <div>
      <Space wrap size={6}>
        <span>نظر <b>{e.actorName}</b> در پرونده</span>
        {e.taskName && <span className="muted">— {e.taskName}</span>}
        <When at={e.at} />
      </Space>
      {e.note && <div style={{ whiteSpace: "pre-wrap" }}>{e.note}</div>}
    </div>
  );
}
