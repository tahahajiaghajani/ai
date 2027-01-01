// A document: preview (PDF/image/text in the browser, extracted text otherwise), metadata, versions, summary,
// «پرسش از این سند» and its activity, with check-out, approval and permissions.
import { useEffect, useState } from "react";
import { Alert, Button, Card, Descriptions, Divider, Dropdown, Empty, Form, Input, Popconfirm, Select, Space, Spin, Table, Tabs, Tag, Tooltip, Typography, message, theme } from "antd";
import type { MenuProps } from "antd";
import { DownloadOutlined, EditOutlined, InboxOutlined, LockOutlined, MoreOutlined, TeamOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate, useParams, useSearchParams } from "react-router";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { useLiveEvent } from "@/app/live";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, refusedSecurable, requestAccessItem } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { ActivityTab } from "./Activity";
import { CheckoutTag, IndexTag, StatusTag } from "./bits";
import { DocChat, useRagStatus } from "./DocChat";
import { MetadataEditor } from "./MetadataEditor";
import { commentAction } from "./commentAction";
import { label, VersionDialog } from "./LibraryPage";
import { can, fileSize, type Conversation, type DocDetail, type VersionRow } from "./types";

export function Preview({ doc, versionId, page }: { doc: DocDetail; versionId?: string; page?: string | null }) {
  const { token } = theme.useToken();
  const frame = { background: token.colorBgContainer, border: `1px solid ${token.colorBorderSecondary}`, borderRadius: token.borderRadiusSM };
  const v = versionId ?? doc.visibleVersionId;
  const src = `/api/documents/${doc.id}/preview?versionId=${v}`;
  const text = useQuery({
    queryKey: ["doc-preview-text", doc.id, v],
    enabled: doc.preview === "text",
    // the errors of api.get: the server's Persian message, else the status in Persian digits
    queryFn: ({ signal }) => api.text(`/documents/${doc.id}/preview`, { versionId: v }, signal),
  });
  const content = useQuery({
    queryKey: ["doc-content", doc.id, v],
    enabled: doc.preview === "content",
    queryFn: () => api.get<{ indexStatus: string; indexError?: string; chunks: { ord: number; heading?: string; page?: number; content: string }[] }>(`/documents/${doc.id}/content`, { versionId: v }),
  });
  if (doc.preview === "pdf") return <iframe title={doc.name} src={`${src}${page ? `#page=${page}` : ""}`} style={{ ...frame, width: "100%", height: "78vh" }} />;
  if (doc.preview === "image") return <div style={{ textAlign: "center" }}><img alt={doc.name} src={src} style={{ maxWidth: "100%", maxHeight: "78vh" }} /></div>;
  if (doc.preview === "text")
    return text.isLoading ? <Spin /> : text.error ? <Alert type="error" title={errorMessage(text.error)} /> : (
      <pre dir="auto" style={{ ...frame, whiteSpace: "pre-wrap", fontFamily: "inherit", padding: 16, maxHeight: "78vh", overflow: "auto" }}>{text.data}</pre>
    );
  if (content.isLoading) return <Spin />;
  const chunks = content.data?.chunks ?? [];
  if (chunks.length === 0)
    return <Empty description={doc.previewRestricted ? "نمایش فایل اصلی دسترسی «خروجی و چاپ» می‌خواهد و متنی از این فایل استخراج نشده است."
      : content.data?.indexStatus === "indexed" ? "متنی در این فایل پیدا نشد" : "پیش‌نمایش این نوع فایل در مرورگر ممکن نیست؛ متن آن پس از نمایه‌سازی اینجا نمایش داده می‌شود."} />;
  return (
    <div style={{ ...frame, padding: 16, maxHeight: "78vh", overflow: "auto" }}>
      <Typography.Text type="secondary">
        {doc.previewRestricted ? "متن استخراج‌شده از فایل (نمایش فایل اصلی دسترسی «خروجی و چاپ» می‌خواهد)" : "متن استخراج‌شده از فایل (برای خواندن؛ قالب اصلی را با «دریافت فایل» ببینید)"}
      </Typography.Text>
      {chunks.map((c) => (
        <div key={c.ord} style={{ marginTop: 12 }}>
          {(c.heading || c.page) && (
            <Space size={6}>
              {c.heading && <Typography.Text strong>{c.heading}</Typography.Text>}
              {c.page ? <Tag>صفحهٔ {faNum(c.page)}</Tag> : null}
            </Space>
          )}
          <div style={{ whiteSpace: "pre-wrap", lineHeight: 1.9 }}>{c.content}</div>
        </div>
      ))}
    </div>
  );
}

function MetadataTab({ doc, editable, onSaved }: { doc: DocDetail; editable: boolean; onSaved: () => void }) {
  const [editing, setEditing] = useState(false);
  const [title, setTitle] = useState(doc.title ?? "");
  const [name, setName] = useState(doc.name);
  const [tags, setTags] = useState<string[]>(doc.tags);
  const [data, setData] = useState<Record<string, any>>(doc.metadata ?? {});
  const [saving, setSaving] = useState(false);
  useEffect(() => {
    setTitle(doc.title ?? "");
    setName(doc.name);
    setTags(doc.tags);
    setData(doc.metadata ?? {});
  }, [doc]);
  const save = async () => {
    setSaving(true);
    try {
      await api.put(`/documents/${doc.id}`, { name, title, tags, metadata: data });
      message.success("مشخصات ذخیره شد");
      setEditing(false);
      onSaved();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <Card size="small" extra={editable && (editing
      ? <Space><Button onClick={() => setEditing(false)}>انصراف</Button><Button type="primary" loading={saving} onClick={save}>ذخیره</Button></Space>
      : <Button icon={<EditOutlined />} onClick={() => setEditing(true)}>ویرایش</Button>)}>
      <Form layout="vertical" component="div">
        <Form.Item label="عنوان"><Input value={title} onChange={(e) => setTitle(e.target.value)} disabled={!editing} placeholder={doc.name} /></Form.Item>
        <Form.Item label="نام فایل"><Input value={name} onChange={(e) => setName(e.target.value)} disabled={!editing} /></Form.Item>
        <Form.Item label="برچسب‌ها"><Select mode="tags" value={tags} onChange={setTags} disabled={!editing} placeholder="برچسب بنویسید و Enter بزنید" /></Form.Item>
      </Form>
      {doc.library.settings.columns.length > 0 && <MetadataEditor columns={doc.library.settings.columns} value={data} onChange={setData} readOnly={!editing} />}
      <Descriptions size="small" column={{ xs: 1, md: 2 }} style={{ marginTop: 12 }} items={[
        { key: "type", label: "نوع فایل", children: <span className="ltr">{doc.extension}</span> },
        { key: "size", label: "اندازه", children: fileSize(doc.size) },
        { key: "created", label: "ایجاد", children: `${formatJalali(doc.createdAt, true)}، ${doc.createdByName ?? ""}` },
        { key: "updated", label: "آخرین تغییر", children: `${formatJalali(doc.updatedAt, true)}، ${doc.updatedByName ?? ""}` },
        { key: "index", label: "نمایه‌سازی", children: <Space>{doc.indexStatus === "indexed" && !doc.indexError ? <Tag color="green">نمایه شد</Tag> : <IndexTag status={doc.indexStatus} error={doc.indexError} />}{doc.version?.chunks ? <span className="muted">{faNum(doc.version.chunks)} بخش، {faNum(doc.version.embedded ?? 0)} بردار</span> : null}</Space> },
        { key: "pages", label: "صفحه‌ها", children: doc.version?.pages ? faNum(doc.version.pages) : "—" },
      ]} />
    </Card>
  );
}

function VersionsTab({ doc, onChanged, onPreview }: { doc: DocDetail; onChanged: () => void; onPreview: (versionId: string) => void }) {
  const versions = useQuery({ queryKey: ["doc-versions", doc.id], queryFn: () => api.get<VersionRow[]>(`/documents/${doc.id}/versions`) });
  const p = doc.permissions;
  const run = async (fn: () => Promise<unknown>, done: string) => {
    try {
      await fn();
      message.success(done);
      await versions.refetch();
      onChanged();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  if (versions.error) return <Alert type="warning" title={errorMessage(versions.error)} />;
  return (
    <Table size="small" rowKey="id" loading={versions.isLoading} dataSource={versions.data ?? []} pagination={false} scroll={{ x: true }}
      columns={[
        { title: "نسخه", render: (_, v: VersionRow) => <Space>{label(v.label)}{v.isCurrent && <Tag color="blue">جاری</Tag>}{v.isPublished && <Tag color="green">منتشرشده</Tag>}</Space> },
        { title: "وضعیت", render: (_, v: VersionRow) => <StatusTag status={v.status} /> },
        {
          title: "توضیح",
          render: (_, v: VersionRow) => (
            <>
              {v.comment}
              {v.restoredFromLabel && <div className="muted">بازگردانی از {label(v.restoredFromLabel)}</div>}
              {v.approvalComment && <div className="muted">{v.status === "rejected" ? "دلیل رد" : "نظر تأییدکننده"}: {v.approvalComment}</div>}
            </>
          ),
        },
        { title: "نویسنده", render: (_, v: VersionRow) => <Tooltip title={formatJalali(v.createdAt, true)}>{v.createdByName}، {relativeTime(v.createdAt)}</Tooltip> },
        { title: "اندازه", render: (_, v: VersionRow) => fileSize(v.size) },
        { title: "نمایه", render: (_, v: VersionRow) => <IndexTag status={v.indexStatus} error={v.indexError} /> },
        {
          title: "",
          render: (_, v: VersionRow) => (
            <Space size={2} wrap>
              <Button size="small" type="link" onClick={() => onPreview(v.id)}>نمایش</Button>
              {can(p, "export") && <Button size="small" type="link" href={`/api/documents/${doc.id}/download?versionId=${v.id}`}>دریافت</Button>}
              {can(p, "edit") && !v.isCurrent && (
                <Popconfirm title={`نسخهٔ ${label(v.label)} به‌عنوان نسخهٔ تازه بازگردانده شود؟`} onConfirm={() => run(() => api.post(`/documents/${doc.id}/versions/${v.id}/restore`), "نسخه بازگردانده شد")}>
                  <Button size="small" type="link">بازگردانی</Button>
                </Popconfirm>
              )}
              {can(p, "delete_versions") && !v.isCurrent && !v.isPublished && (
                <Popconfirm title="این نسخه حذف شود؟" okButtonProps={{ danger: true }} onConfirm={() => run(() => api.del(`/documents/${doc.id}/versions/${v.id}`), "نسخه حذف شد")}>
                  <Button size="small" type="link" danger>حذف</Button>
                </Popconfirm>
              )}
            </Space>
          ),
        },
      ]} />
  );
}

/** How far a summary being made has got: a long document is summarised part by part, then as a whole. */
function summaryProgress(p: NonNullable<DocDetail["summarizing"]>): string {
  if (p.done != null && p.total != null && p.total > 1)
    return p.done < p.total
      ? `در حال ساخت خلاصه: ${faNum(p.done)} بخش از ${faNum(p.total)} بخش سند خوانده شده است.`
      : `هر ${faNum(p.total)} بخش سند خوانده شده است؛ خلاصهٔ کل سند در حال ساخت است.`;
  return p.status === "running" ? "خلاصه در حال ساخت است." : "خلاصه در صف ساخت است.";
}

function SummaryTab({ doc, onChanged }: { doc: DocDetail; onChanged: () => void }) {
  const status = useRagStatus();
  const [waiting, setWaiting] = useState(false);
  const making = !doc.library.aiOff && !!doc.summarizing;
  // asked for: from here the server says how far it is (summarizing), until the summary is written
  useEffect(() => { if (making) setWaiting(false); }, [making]);
  useEffect(() => { if (doc.summary) setWaiting(false); }, [doc.summary]);
  const busy = waiting || making;
  // often while it is being made, seldom while it only waits in the queue (a library's backlog may wait for the night)
  const queued = !waiting && doc.summarizing?.status === "queued" && doc.summarizing.done == null;
  useEffect(() => {
    if (!busy) return;
    // (nobody looks at a tab out of sight, and nobody's requests are free everywhere: docs/spec/WEB.md)
    const t = setInterval(() => { if (!document.hidden) onChanged(); }, queued ? 30000 : 5000);
    return () => clearInterval(t);
  }, [busy, queued, onChanged]);
  const make = async () => {
    try {
      await api.post(`/documents/${doc.id}/summarize`);
      setWaiting(true);
      message.info("ساخت خلاصه در صف قرار گرفت");
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <Card size="small" extra={can(doc.permissions, "edit") && status.data?.chat && !doc.library.aiOff && <Button loading={busy} onClick={make}>{doc.summary ? "ساخت دوباره" : "ساخت خلاصه"}</Button>}>
      {making && <Alert type="info" showIcon title={summaryProgress(doc.summarizing!)} style={{ marginBottom: 12 }} />}
      {doc.summary ? (
        <>
          <Typography.Paragraph style={{ whiteSpace: "pre-wrap", lineHeight: 2 }}>{doc.summary}</Typography.Paragraph>
          <Typography.Text type="secondary" style={{ fontSize: 12 }}>خلاصهٔ ماشینی نسخهٔ {label(doc.version?.label)}، {doc.summaryAt ? relativeTime(doc.summaryAt) : ""}؛ برای تصمیم‌گیری به متن سند مراجعه کنید.</Typography.Text>
        </>
      ) : !making && <Empty description={doc.library.aiOff ?? (status.data?.chat ? "خلاصه‌ای ساخته نشده است" : "مدل هوش مصنوعی در دسترس نیست")} />}
    </Card>
  );
}

function AskTab({ doc }: { doc: DocDetail }) {
  const convs = useQuery({ queryKey: ["rag-conversations", doc.id], queryFn: () => api.get<Conversation[]>("/rag/conversations", { documentId: doc.id }) });
  const [conversationId, setConversationId] = useState<string | null>(null);
  if (doc.library.aiOff) return <Alert type="info" showIcon title={doc.library.aiOff} />;
  if (!can(doc.permissions, "ai")) return <Alert type="info" showIcon title="دسترسی «استفاده از هوش مصنوعی» برای این سند را ندارید." />;
  return (
    <Card size="small" extra={
      <Space>
        {(convs.data ?? []).length > 0 && (
          <Select style={{ width: 260 }} placeholder="گفت‌وگوهای پیشین" value={conversationId ?? undefined} allowClear onChange={(v) => setConversationId(v ?? null)}
            options={(convs.data ?? []).map((c) => ({ value: c.id, label: c.title ?? "گفت‌وگو" }))} />
        )}
        <Button onClick={() => setConversationId(null)}>گفت‌وگوی تازه</Button>
      </Space>
    }>
      <DocChat key={conversationId ?? "new"} scope={{ documentId: doc.id }} conversationId={conversationId} placeholder="پرسش دربارهٔ همین سند…"
        onConversation={(id) => { setConversationId(id); void convs.refetch(); }} minHeight={260} />
    </Card>
  );
}

export function DocumentPage() {
  const { id } = useParams();
  const [sp] = useSearchParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const { me, can: canGlobal } = useAuth();
  const [tab, setTab] = useState("preview");
  const [previewVersion, setPreviewVersion] = useState<string | undefined>();
  const [dialog, setDialog] = useState<"version" | "checkin" | null>(null);
  const [perm, setPerm] = useState<string | null>(null);
  const doc = useQuery({
    queryKey: ["document", id],
    queryFn: () => api.get<DocDetail>(`/documents/${id}`),
    refetchInterval: (q) => (q.state.data && ["pending", "indexing"].includes(q.state.data.indexStatus) ? 4000 : false),
  });
  const refresh = () => {
    void qc.invalidateQueries({ queryKey: ["document", id] });
    void qc.invalidateQueries({ queryKey: ["doc-versions", id] });
  };
  useLiveEvent("documents.changed", refresh);

  if (doc.isLoading) return <div className="page"><Spin /></div>;
  if (!doc.data) return <div className="page">{refusedSecurable(doc.error) ? <AccessDenied error={doc.error} /> : <Alert type="error" title={errorMessage(doc.error)} />}</div>;
  const d = doc.data;
  const p = d.permissions;
  const mine = d.checkedOutBy === me.user.id;
  const settings = d.library.settings;

  const run = async (fn: () => Promise<unknown>, done: string) => {
    try {
      await fn();
      message.success(done);
      refresh();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const permissions = async () => {
    try {
      const r = await api.post<{ securableId: string }>(`/documents/${d.id}/securable`);
      setPerm(r.securableId);
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const menu: MenuProps["items"] = [];
  if (can(p, "edit")) {
    if (!d.checkedOutBy) menu.push({ key: "checkout", label: "قفل برای ویرایش", onClick: () => run(() => api.post(`/documents/${d.id}/checkout`), "سند برای شما قفل شد") });
    if (mine) menu.push({ key: "checkin", label: "ثبت و باز کردن قفل", onClick: () => setDialog("checkin") });
    if (!d.checkedOutBy || mine) menu.push({ key: "version", label: "بارگذاری نسخهٔ جدید", onClick: () => setDialog("version") });
    if (d.status === "draft" || d.status === "rejected")
      menu.push({ key: "submit", label: settings.contentApproval ? "ارسال برای تأیید" : "انتشار نسخهٔ اصلی", onClick: () => commentAction(settings.contentApproval ? "ارسال برای تأیید" : "انتشار نسخهٔ اصلی", `/documents/${d.id}/submit`, refresh, { versionId: d.visibleVersionId }) });
    menu.push({ key: "reindex", label: "نمایه‌سازی دوباره", onClick: () => run(() => api.post(`/documents/${d.id}/reindex`), "در صف نمایه‌سازی قرار گرفت") });
  }
  if (d.checkedOutBy && (mine || can(p, "approve") || can(p, "manage_lists")))
    menu.push({ key: "discard", label: "لغو قفل", onClick: () => run(() => api.post(`/documents/${d.id}/discard-checkout`), "قفل لغو شد") });
  if (can(p, "manage_permissions") || can(p, "share")) menu.push({ key: "perm", icon: <TeamOutlined />, label: "دسترسی‌ها", onClick: permissions });
  // the securable that decides for the document (its own, its folder's or the library's)
  const request = !can(p, "manage_permissions") && requestAccessItem(d.effectiveSecurableId, nav);
  if (request) menu.push(request);
  if (can(p, "delete"))
    menu.push({ type: "divider" }, {
      key: "delete", danger: true, label: "حذف (انتقال به سطل بازیافت)",
      onClick: () => run(async () => { await api.del(`/documents/${d.id}`); nav(`/libraries/${d.libraryId}`); }, "سند حذف شد"),
    });

  return (
    <div className="page">
      <PageHeader
        title={<Space>{d.title || d.name}{d.uniquePermissions && <Tooltip title="دسترسی اختصاصی"><LockOutlined className="muted" /></Tooltip>}</Space>}
        subtitle={
          <Space size={4} wrap split={<Divider type="vertical" />}>
            <span>
              <Link to={`/libraries/${d.libraryId}`}>{d.library.name}</Link>
              {d.folderPath.map((f) => <span key={f.id}> › <Link to={`/libraries/${d.libraryId}?folder=${f.id}`}>{f.name}</Link></span>)}
            </span>
            <span>نسخهٔ {label(d.versionLabel)}</span>
            <StatusTag status={d.status} />
            {d.library.workspaceArchived && <Tag icon={<InboxOutlined />}>بایگانی‌شده</Tag>}
            <CheckoutTag name={d.checkedOutByName} />
            {d.tags.map((t) => <Tag key={t}>{t}</Tag>)}
          </Space>
        }
        actions={
          <>
            {can(p, "export") && <Button icon={<DownloadOutlined />} href={`/api/documents/${d.id}/download${previewVersion ? `?versionId=${previewVersion}` : ""}`}>دریافت فایل</Button>}
            {(can(p, "manage_permissions") || can(p, "share")) && <PermissionsButton item="document" onClick={permissions} />}
            {menu.length > 0 && <Dropdown menu={{ items: menu }} trigger={["click"]}><Button icon={<MoreOutlined />}>عملیات</Button></Dropdown>}
          </>
        }
      />
      {d.status === "pending_approval" && d.seesCurrent !== false && (
        <Alert type="warning" showIcon style={{ marginBottom: 12 }} title="این نسخه در انتظار تأیید است و خوانندگان هنوز نسخهٔ منتشرشدهٔ پیشین را می‌بینند."
          description={can(p, "approve") && d.makerChecker ? d.makerChecker : undefined}
          action={can(p, "approve") && !d.makerChecker && (
            <Space>
              <Button size="small" type="primary" onClick={() => commentAction("تأیید و انتشار سند", `/documents/${d.id}/approve`, refresh, { versionId: d.visibleVersionId })}>تأیید</Button>
              <Button size="small" danger onClick={() => commentAction("رد سند", `/documents/${d.id}/reject`, refresh, { required: true, versionId: d.visibleVersionId })}>رد</Button>
            </Space>
          )} />
      )}
      {d.status === "rejected" && d.version?.approvalComment && <Alert type="error" showIcon style={{ marginBottom: 12 }} title={`این نسخه رد شد: ${d.version.approvalComment}`} />}
      {d.checkedOutBy && !mine && <Alert type="info" showIcon style={{ marginBottom: 12 }} title={`این سند برای ویرایش در اختیار «${d.checkedOutByName}» است (از ${relativeTime(d.checkedOutAt!)}).`} />}
      {previewVersion && previewVersion !== d.visibleVersionId && (
        <Alert type="info" showIcon style={{ marginBottom: 12 }} title="نسخهٔ پیشین سند نمایش داده می‌شود." action={<Button size="small" onClick={() => setPreviewVersion(undefined)}>نسخهٔ جاری</Button>} />
      )}
      <Tabs activeKey={tab} onChange={setTab} items={[
        { key: "preview", label: "پیش‌نمایش", children: <Preview doc={d} versionId={previewVersion} page={sp.get("page")} /> },
        { key: "metadata", label: "مشخصات", children: <MetadataTab doc={d} editable={can(p, "edit") && (!d.checkedOutBy || mine) && (!settings.requireCheckout || mine)} onSaved={refresh} /> },
        ...(can(p, "versions") ? [{ key: "versions", label: "نسخه‌ها", children: <VersionsTab doc={d} onChanged={refresh} onPreview={(v: string) => { setPreviewVersion(v); setTab("preview"); }} /> }] : []),
        { key: "summary", label: "خلاصه", children: <SummaryTab doc={d} onChanged={refresh} /> },
        { key: "ask", label: "پرسش از این سند", children: <AskTab doc={d} /> },
        ...(can(p, "audit") || canGlobal("audit_log") ? [{ key: "activity", label: "فعالیت", children: <ActivityTab documentId={d.id} /> }] : []),
      ]} />
      {dialog && <VersionDialog doc={d} mode={dialog} minor={settings.versioning === "major_minor"} open onClose={() => setDialog(null)} onDone={refresh} />}
      {perm && <PermissionsPanel securableId={perm} open onClose={() => { setPerm(null); refresh(); }} title={`دسترسی‌های «${d.title || d.name}»`} />}
    </div>
  );
}
