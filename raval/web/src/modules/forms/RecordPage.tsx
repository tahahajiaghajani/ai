import { Fragment, useEffect, useState } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router";
import { Alert, Button, Card, Modal, Popconfirm, Space, Spin, Table, Tabs, Tag, Timeline, Tooltip, Typography, message } from "antd";
import {
  DeleteOutlined, EditOutlined, FileSearchOutlined, LockOutlined, PrinterOutlined, RollbackOutlined, SaveOutlined, SendOutlined,
} from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, ApiError, errorMessage } from "@/app/api";
import { allRecordPanels } from "@/app/modules";
import { PrintMenu } from "./print/PrintMenu";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, RequestAccessButton, refusedSecurable } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import { NotFound } from "@/components/NotFound";
import { FormRenderer, validateForm, type FormErrors } from "@/components/forms/FormRenderer";
import { useFormContext } from "@/components/forms/context";
import { formatValue } from "@/components/forms/format";
import { isolateCode, WithCode } from "@/components/forms/Bidi";
import { fieldByKey, STATUS_LABELS, type FieldComponent } from "@/components/forms/schema";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { conditionFields, fieldErrors, useFormFields, type RecordView } from "./api";
import { ExtractModal } from "./FillPage";
import { ActivityStream, AttachmentsPanel, collabKeys, LinksPanel, WatchButton } from "./collab";
import { RelatedRecords, relatedKey } from "./RelatedRecords";
import type { HistoryEntry } from "./collab/api";
import { UpgradeNotice, useEditTarget } from "./upgrade/RecordUpgrade";
import { conflictText } from "./upgrade/upgrade";
import { withoutStatus, workflowView } from "./workflow/model";
import { StatusTag, TransitionButtons } from "./workflow/TransitionButtons";

/** A record: its data (edit, submit a draft), activity (comments, history, links, automation, case steps), links, the
 * records that point to it through lookups, history, files (its file fields', those attached to it and its comments'),
 * watchers and item-level permissions. */
export function RecordPage() {
  const { id, rid } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const [params, setParams] = useSearchParams();
  const view = useQuery({ queryKey: ["record", rid], queryFn: () => api.get<RecordView>(`/forms/${id}/records/${rid}`) });
  const [editing, setEditing] = useState(params.get("edit") === "1");
  const [data, setData] = useState<Record<string, any>>({});
  const [errors, setErrors] = useState<FormErrors>({});
  const [saving, setSaving] = useState(false);
  const [permOpen, setPermOpen] = useState<string | null>(null);
  const [extracting, setExtracting] = useState(false);
  const fields = useFormFields(permOpen ? id : undefined);
  // a mention's link (?comment=…) opens the activity tab, also when the record is already open
  const focusComment = params.get("comment");
  const [tab, setTab] = useState(focusComment ? "activity" : "data");
  useEffect(() => { if (focusComment) setTab("activity"); }, [focusComment]);

  useEffect(() => {
    if (view.data) setData(view.data.record.data);
  }, [view.data]);
  // the form the record is edited on: the current version's when the edit moves it there (./upgrade)
  const target = useEditTarget(id, rid, view.data, editing);
  useEffect(() => {
    if (target?.data) setData(target.data);
  }, [target?.data]);
  // the person and the day the record's conditions and rules read
  const { context } = useFormContext(target?.schema ?? view.data?.schema);

  if (view.isLoading) return <div className="page"><Spin /></div>;
  if (view.error) return (view.error as any)?.status === 404 ? <NotFound />
    : <div className="page">{refusedSecurable(view.error) ? <AccessDenied error={view.error} /> : <Alert type="error" title={errorMessage(view.error)} />}</div>;
  const v = view.data!;
  const t = target!;
  const r = v.record;
  const p = v.permissions;
  const isDraft = r.status === "draft";
  const deleted = !!r.deletedAt;
  // with a workflow, the status field changes only by its transitions (the buttons), never in the edit form — also on the
  // current version's form when the edit moves the record there
  const shown = workflowView(t.schema, t.fieldAccess, false);
  const refresh = () => {
    qc.invalidateQueries({ queryKey: ["record", rid] });
    qc.invalidateQueries({ queryKey: ["records", id] });
    qc.invalidateQueries({ queryKey: ["record-history", rid] });
    qc.invalidateQueries({ queryKey: ["forms-mine"] });
    qc.invalidateQueries({ queryKey: collabKeys.watchers(rid!) });
    qc.invalidateQueries({ queryKey: collabKeys.attachments(rid!) });
    qc.invalidateQueries({ queryKey: relatedKey(rid!) });
    qc.invalidateQueries({ queryKey: ["record-upgrade", id, rid] });
  };
  // a comment's file opens its comment in the activity tab
  const openComment = (commentId: string) => {
    setTab("activity");
    setParams((cur) => {
      const next = new URLSearchParams(cur);
      next.set("comment", commentId);
      return next;
    });
  };

  const save = async (status?: "submitted") => {
    if (status === "submitted") {
      const errs = validateForm(t.schema, data, shown.states, { skip: t.masked, context });
      setErrors(errs);
      if (Object.keys(errs).length) {
        message.error(`${faNum(Object.keys(errs).length)} مورد نیاز به اصلاح دارد.`);
        return;
      }
    }
    setSaving(true);
    try {
      const res = await api.put<{ number?: string; version: number }>(`/forms/${id}/records/${rid}`, { data, version: r.version, status, formVersion: t.formVersion });
      message.success(status === "submitted" ? (res.number ? <>ثبت شد؛ شماره <bdi dir="ltr">{res.number}</bdi></> : "ثبت شد.") : "ذخیره شد.");
      setEditing(false);
      setErrors({});
      setParams({});
      refresh();
    } catch (e) {
      const fe = fieldErrors(e);
      if (fe) {
        setErrors(fe);
        message.error("اطلاعات واردشده درست نیست.");
      } else if (e instanceof ApiError && e.status === 409) {
        Modal.confirm({
          title: "تغییر هم‌زمان",
          content: conflictText(e.code),
          okText: "بارگذاری نسخهٔ تازه",
          cancelText: "ماندن",
          onOk: () => { setEditing(false); refresh(); },
        });
      } else message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };

  const openPermissions = async () => {
    try {
      const res = await api.post<{ securableId: string }>(`/forms/${id}/records/${rid}/securable`);
      setPermOpen(res.securableId);
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const title = r.title || r.number || v.form.title;
  return (
    <div className="page">
      <PageHeader
        title={<Space wrap><WithCode text={title} code={r.number} />{r.number && r.title && <Tag className="ltr">{r.number}</Tag>}</Space>}
        subtitle={<Space size={4} wrap>
          <a onClick={() => nav(`/forms/${id}/records`)}>{v.form.title}</a>
          {/* a submitted record of a form with a workflow is where its workflow says (the help desk's «حل‌شده», not
              «ثبت‌شده» beside it); a draft or an archived one says so too */}
          {!(v.workflow?.status && r.status === "submitted") && <Tag color={isDraft ? "default" : "blue"}>{STATUS_LABELS[r.status]}</Tag>}
          {v.workflow && <StatusTag workflow={v.workflow} />}
          {deleted && <Tag color="red">حذف‌شده</Tag>}
          {r.uniquePermissions && <Tag icon={<LockOutlined />}>دسترسی اختصاصی</Tag>}
          {r.processInstanceId && <Tag color="purple">متصل به پرونده</Tag>}
        </Space>}
        actions={<>
          {editing ? (
            <>
              <Button icon={<FileSearchOutlined />} onClick={() => setExtracting(true)}>پر کردن از سند</Button>
              {isDraft && <Button type="primary" icon={<SendOutlined />} loading={saving} onClick={() => save("submitted")}>ثبت نهایی</Button>}
              <Button type={isDraft ? "default" : "primary"} icon={<SaveOutlined />} loading={saving} onClick={() => save()}>ذخیره</Button>
              <Button onClick={() => { setEditing(false); setData(r.data); setErrors({}); setParams({}); }}>انصراف</Button>
            </>
          ) : (
            <>
              {v.workflow && !deleted && (
                <TransitionButtons formId={id!} record={r} schema={v.schema} workflow={v.workflow} fieldStates={v.fieldAccess} onDone={refresh} />
              )}
              {!deleted && <WatchButton formId={id!} recordId={rid!} />}
              {p.edit && <Button type="primary" icon={<EditOutlined />} onClick={() => setEditing(true)}>ویرایش</Button>}
              {!deleted && (
                <PrintMenu formId={id!} recordId={rid!} ownerId={r.ownerId} canExport={p.export}>
                  <Button icon={<PrinterOutlined />}>چاپ</Button>
                </PrintMenu>
              )}
              {(p.share || p.managePermissions) && !deleted && <PermissionsButton item="record" onClick={openPermissions} />}
              {!p.managePermissions && !deleted && !v.managedByOthers && <RequestAccessButton securableId={r.securableId ?? v.form.securableId} compact />}
              {p.delete && (
                <Popconfirm title="این رکورد حذف شود؟ (از سطل بازیافت برمی‌گردد)" onConfirm={async () => {
                  try { await api.del(`/forms/${id}/records/${rid}`); message.success("حذف شد."); refresh(); } catch (e) { message.error(errorMessage(e)); }
                }}>
                  <Button danger icon={<DeleteOutlined />}>حذف</Button>
                </Popconfirm>
              )}
              {p.restore && <Button icon={<RollbackOutlined />} onClick={async () => { try { await api.post(`/forms/${id}/records/${rid}/restore`); refresh(); } catch (e) { message.error(errorMessage(e)); } }}>بازگردانی</Button>}
            </>
          )}
        </>}
      />
      {v.managedByOthers && !deleted && <Alert type="info" showIcon style={{ marginBottom: 12 }} title={v.managedByOthers} />}
      <UpgradeNotice formId={id!} view={v} editing={editing} target={t} onMoved={refresh} onEditCurrent={() => { t.editOnCurrent(); setEditing(true); }} />
      <Tabs
        activeKey={tab}
        onChange={setTab}
        items={[
          {
            key: "data",
            label: "اطلاعات",
            children: (
              <Card>
                {t.loading ? <Spin /> : (
                  <FormRenderer schema={t.schema} value={editing ? data : r.data} onChange={editing ? setData : undefined} readOnly={!editing}
                    errors={errors} fieldStates={shown.states} masked={t.masked} formId={id} version={t.formVersion} />
                )}
                <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginBottom: 0 }}>
                  ثبت: {r.createdByName ?? "—"} · {formatJalali(r.createdAt, true)}
                  {r.updatedAt !== r.createdAt && <> · آخرین تغییر: {r.updatedByName ?? "—"} · {formatJalali(r.updatedAt, true)}</>}
                  {" · "}نسخهٔ فرم {faNum(r.formVersion)}
                </Typography.Paragraph>
              </Card>
            ),
          },
          { key: "activity", label: "فعالیت‌ها و نظرها", children: <ActivityStream formId={id!} recordId={rid!} view={v} /> },
          { key: "links", label: "پیوندها", children: <LinksPanel formId={id!} recordId={rid!} /> },
          { key: "related", label: "رکوردهای مرتبط", children: <RelatedRecords formId={id!} recordId={rid!} active={tab === "related"} /> },
          ...(p.history ? [{ key: "history", label: "تاریخچه", children: <History formId={id!} recordId={rid!} schemaFields={v} /> }] : []),
          {
            key: "files",
            label: "پیوست‌ها",
            children: <AttachmentsPanel formId={id!} recordId={rid!} view={v} active={tab === "files"} onComment={openComment} />,
          },
        ]}
      />
      {/* panels of other modules (automation: buttons and runs), each empty when it has nothing to show */}
      {allRecordPanels().map((panel) => <Fragment key={panel.key}>{panel.render({ formId: id!, recordId: rid! })}</Fragment>)}
      {permOpen && (
        <PermissionsPanel securableId={permOpen} open onClose={() => { setPermOpen(null); refresh(); }} title={`دسترسی‌های «${isolateCode(title, r.number)}»`} rowFields={conditionFields(fields.data, false)} />
      )}
      <ExtractModal open={extracting} onClose={() => setExtracting(false)} formId={id!} schema={t.schema}
        onValues={(values) => { setData((cur) => ({ ...cur, ...withoutStatus(t.schema, values) })); setExtracting(false); }} />
    </div>
  );
}

const ACTION_LABEL: Record<string, string> = {
  create: "ثبت", update: "ویرایش", status: "تغییر وضعیت", delete: "حذف", restore: "بازگردانی", attach: "پیوست فایل", detach: "برداشتن پیوست",
  upgrade: "انتقال به نسخهٔ تازهٔ فرم",
};
const ACTION_COLOR: Record<string, string> = {
  create: "green", update: "blue", status: "purple", delete: "red", restore: "orange", attach: "cyan", detach: "gray", upgrade: "geekblue",
};

function History({ formId, recordId, schemaFields }: { formId: string; recordId: string; schemaFields: RecordView }) {
  const h = useQuery({ queryKey: ["record-history", recordId], queryFn: () => api.get<HistoryEntry[]>(`/forms/${formId}/records/${recordId}/history`) });
  if (h.isLoading) return <Spin />;
  if (h.error) return <Alert type="error" title={errorMessage(h.error)} />;
  const show = (key: string, type: string | null | undefined, v: unknown) => {
    if (key === "$status") return STATUS_LABELS[String(v)] ?? String(v ?? "");
    const f = fieldByKey(schemaFields.schema, key) ?? ({ key, type: type ?? "text", label: key } as FieldComponent);
    const text = formatValue(f, v);
    return text === "" ? <span className="muted">(خالی)</span> : text;
  };
  return (
    <Card>
      <Timeline
        items={(h.data ?? []).map((e) => ({
          color: ACTION_COLOR[e.action],
          content: (
            <div>
              <Space wrap>
                <Tag color={ACTION_COLOR[e.action]}>{ACTION_LABEL[e.action] ?? e.action}</Tag>
                <span>{e.changedByName ?? "سامانه"}</span>
                <Tooltip title={formatJalali(e.changedAt, true)}><span className="muted">{relativeTime(e.changedAt)}</span></Tooltip>
              </Space>
              {Object.keys(e.changes).length > 0 && e.action !== "create" && (
                <Table size="small" pagination={false} style={{ marginTop: 6 }} rowKey="key"
                  dataSource={Object.entries(e.changes).map(([key, c]) => ({ key, ...c }))}
                  columns={[
                    { title: "فیلد", dataIndex: "label", width: 180 },
                    { title: "از", render: (_, c: any) => <span className={c.masked ? "ltr muted" : undefined}>{show(c.key, c.type, c.from)}</span> },
                    { title: "به", render: (_, c: any) => <span className={c.masked ? "ltr muted" : undefined}>{show(c.key, c.type, c.to)}</span> },
                  ]} />
              )}
            </div>
          ),
        }))}
      />
    </Card>
  );
}
