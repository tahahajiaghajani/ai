import { Fragment, useEffect, useState } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router";
import {
  Alert, Avatar, Button, Card, Empty, Input, List, Modal, Popconfirm, Space, Spin, Table, Tabs, Tag, Timeline, Tooltip, Typography, message,
} from "antd";
import {
  DeleteOutlined, EditOutlined, FileSearchOutlined, LockOutlined, PaperClipOutlined, PrinterOutlined, RollbackOutlined, SaveOutlined, SendOutlined, UserOutlined,
} from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, ApiError, errorMessage } from "@/app/api";
import { allRecordPanels } from "@/app/modules";
import { PageHeader } from "@/components/PageHeader";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { NotFound } from "@/components/NotFound";
import { FormRenderer, validateForm, type FormErrors } from "@/components/forms/FormRenderer";
import { formatValue } from "@/components/forms/format";
import { isolateCode, WithCode } from "@/components/forms/Bidi";
import { fieldByKey, STATUS_LABELS, type FieldComponent } from "@/components/forms/schema";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { conditionFields, fieldErrors, recordFiles, useFormFields, type RecordView } from "./api";
import { ExtractModal } from "./FillPage";

/** A record: its data (edit, submit a draft), history, comments, files and item-level permissions. */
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

  useEffect(() => {
    if (view.data) setData(view.data.record.data);
  }, [view.data]);

  if (view.isLoading) return <div className="page"><Spin /></div>;
  if (view.error) return (view.error as any)?.status === 404 ? <NotFound /> : <div className="page"><Alert type="error" title={errorMessage(view.error)} /></div>;
  const v = view.data!;
  const r = v.record;
  const p = v.permissions;
  const isDraft = r.status === "draft";
  const deleted = !!r.deletedAt;
  const refresh = () => {
    qc.invalidateQueries({ queryKey: ["record", rid] });
    qc.invalidateQueries({ queryKey: ["records", id] });
    qc.invalidateQueries({ queryKey: ["record-history", rid] });
    qc.invalidateQueries({ queryKey: ["forms-mine"] });
  };

  const save = async (status?: "submitted") => {
    if (status === "submitted") {
      const errs = validateForm(v.schema, data, v.fieldAccess, { skip: v.masked });
      setErrors(errs);
      if (Object.keys(errs).length) {
        message.error(`${faNum(Object.keys(errs).length)} مورد نیاز به اصلاح دارد.`);
        return;
      }
    }
    setSaving(true);
    try {
      const res = await api.put<{ number?: string; version: number }>(`/forms/${id}/records/${rid}`, { data, version: r.version, status });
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
          content: "این رکورد را شخص دیگری در این فاصله تغییر داده است. نسخهٔ تازه بارگذاری شود؟ (تغییرهای شما از بین می‌رود)",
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
          <Tag color={isDraft ? "default" : "blue"}>{STATUS_LABELS[r.status]}</Tag>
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
              {p.edit && <Button type="primary" icon={<EditOutlined />} onClick={() => setEditing(true)}>ویرایش</Button>}
              {!deleted && <Button icon={<PrinterOutlined />} onClick={() => window.open(`/forms/${id}/records/${rid}/print`, "_blank")}>چاپ</Button>}
              {(p.share || p.managePermissions) && !deleted && <Button icon={<LockOutlined />} onClick={openPermissions}>دسترسی‌ها</Button>}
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
      <Tabs
        items={[
          {
            key: "data",
            label: "اطلاعات",
            children: (
              <Card>
                <FormRenderer schema={v.schema} value={editing ? data : r.data} onChange={editing ? setData : undefined} readOnly={!editing}
                  errors={errors} fieldStates={v.fieldAccess} masked={v.masked} formId={id} version={r.formVersion} />
                <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginBottom: 0 }}>
                  ثبت: {r.createdByName ?? "—"} · {formatJalali(r.createdAt, true)}
                  {r.updatedAt !== r.createdAt && <> · آخرین تغییر: {r.updatedByName ?? "—"} · {formatJalali(r.updatedAt, true)}</>}
                  {" · "}نسخهٔ فرم {faNum(r.formVersion)}
                </Typography.Paragraph>
              </Card>
            ),
          },
          ...(p.history ? [{ key: "history", label: "تاریخچه", children: <History formId={id!} recordId={rid!} schemaFields={v} /> }] : []),
          { key: "comments", label: "نظرها", children: <Comments formId={id!} recordId={rid!} canComment={p.comment} /> },
          { key: "files", label: "پیوست‌ها", children: <Files view={v} /> },
        ]}
      />
      {/* panels of other modules (automation: buttons and runs), each empty when it has nothing to show */}
      {allRecordPanels().map((panel) => <Fragment key={panel.key}>{panel.render({ formId: id!, recordId: rid! })}</Fragment>)}
      {permOpen && (
        <PermissionsPanel securableId={permOpen} open onClose={() => { setPermOpen(null); refresh(); }} title={`دسترسی‌های «${isolateCode(title, r.number)}»`} rowFields={conditionFields(fields.data, false)} />
      )}
      <ExtractModal open={extracting} onClose={() => setExtracting(false)} formId={id!} schema={v.schema}
        onValues={(values) => { setData((cur) => ({ ...cur, ...values })); setExtracting(false); }} />
    </div>
  );
}

interface HistoryEntry {
  id: number;
  version: number;
  action: "create" | "update" | "status" | "delete" | "restore";
  changes: Record<string, { label: string; type?: string | null; from: unknown; to: unknown; masked: boolean }>;
  changedBy?: string;
  changedByName?: string;
  changedAt: string;
}

const ACTION_LABEL: Record<string, string> = { create: "ثبت", update: "ویرایش", status: "تغییر وضعیت", delete: "حذف", restore: "بازگردانی" };
const ACTION_COLOR: Record<string, string> = { create: "green", update: "blue", status: "purple", delete: "red", restore: "orange" };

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

interface CommentItem { id: string; authorId: string; authorName?: string; body: string; createdAt: string; mine: boolean }

function Comments({ formId, recordId, canComment }: { formId: string; recordId: string; canComment: boolean }) {
  const qc = useQueryClient();
  const c = useQuery({ queryKey: ["record-comments", recordId], queryFn: () => api.get<CommentItem[]>(`/forms/${formId}/records/${recordId}/comments`) });
  const [body, setBody] = useState("");
  const [sending, setSending] = useState(false);
  const send = async () => {
    setSending(true);
    try {
      await api.post(`/forms/${formId}/records/${recordId}/comments`, { body });
      setBody("");
      qc.invalidateQueries({ queryKey: ["record-comments", recordId] });
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSending(false);
    }
  };
  return (
    <Card>
      <List
        loading={c.isLoading}
        dataSource={c.data ?? []}
        locale={{ emptyText: "نظری ثبت نشده است" }}
        renderItem={(x) => (
          <List.Item actions={x.mine ? [
            <Popconfirm key="d" title="نظر حذف شود؟" onConfirm={async () => {
              try { await api.del(`/forms/${formId}/records/${recordId}/comments/${x.id}`); qc.invalidateQueries({ queryKey: ["record-comments", recordId] }); }
              catch (e) { message.error(errorMessage(e)); }
            }}><Button size="small" type="text" danger icon={<DeleteOutlined />} /></Popconfirm>,
          ] : []}>
            <List.Item.Meta avatar={<Avatar icon={<UserOutlined />} />} title={<Space>{x.authorName}<span className="muted" style={{ fontSize: 12 }}>{relativeTime(x.createdAt)}</span></Space>}
              description={<div style={{ whiteSpace: "pre-wrap", color: "inherit" }}>{x.body}</div>} />
          </List.Item>
        )}
      />
      {canComment && (
        <Space.Compact style={{ width: "100%", marginTop: 12 }}>
          <Input.TextArea rows={2} value={body} onChange={(e) => setBody(e.target.value)} placeholder="نظر خود را بنویسید" maxLength={4000} />
          <Button type="primary" disabled={!body.trim()} loading={sending} onClick={send} style={{ height: "auto" }}>ارسال</Button>
        </Space.Compact>
      )}
    </Card>
  );
}

function Files({ view }: { view: RecordView }) {
  const files = recordFiles(view.schema, view.record.data);
  if (files.length === 0) return <Card><Empty description="پیوستی ندارد" /></Card>;
  return (
    <Card>
      <List
        dataSource={files}
        renderItem={(f) => (
          <List.Item actions={[<a key="d" href={api.fileUrl(f.id, true)}>دریافت</a>]}>
            <List.Item.Meta avatar={<PaperClipOutlined />} title={<a href={api.fileUrl(f.id)} target="_blank" rel="noreferrer">{f.name}</a>}
              description={<span className="muted">{f.field}{f.size ? ` · ${faNum(Math.ceil(f.size / 1024))} کیلوبایت` : ""}</span>} />
          </List.Item>
        )}
      />
    </Card>
  );
}
