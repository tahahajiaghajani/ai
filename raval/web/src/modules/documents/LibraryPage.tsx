// A library: folder tree, document list with metadata columns, drag & drop / zip upload, check-out, approval,
// move, recycle bin and permissions (library, folder or document).
import { useCallback, useMemo, useState } from "react";
import { Alert, Button, Card, Checkbox, Col, Divider, Drawer, Dropdown, Empty, Form, Input, Modal, Popconfirm, Row, Select, Space, Spin, Switch, Table, Tag, Tooltip,
  Tree, TreeSelect, Typography, Upload, message } from "antd";
import type { MenuProps, UploadProps } from "antd";
import { DeleteOutlined, EditOutlined, FileZipOutlined, FolderAddOutlined, InboxOutlined, LockOutlined, MoreOutlined, ReloadOutlined, RestOutlined, SettingOutlined,
  TeamOutlined, UploadOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate, useParams, useSearchParams } from "react-router";
import { api, errorMessage, type Paged } from "@/app/api";
import { useAuth } from "@/app/auth";
import { useLiveEvent } from "@/app/live";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, refusedSecurable, requestAccessItem } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faDigits, faNum } from "@/lib/persian";
import { CheckoutTag, documentFields, FileIcon, folderTree, IndexTag, metaText, ROOT, STATUS_LABEL, StatusTag } from "./bits";
import { commentAction } from "./commentAction";
import { LibrarySettingsDrawer } from "./Libraries";
import { columnDefaults, filledValues, MetadataEditor, missingRequired } from "./MetadataEditor";
import { can, fileSize, type BulkResult, type DocItem, type Folder, type Library, type UploadItem } from "./types";

export const label = (v?: string | null) => (v ? faDigits(v).replace(".", "٫") : "");

/** Upload results: a summary message and the reasons of failed files. */
export function reportUpload(items: UploadItem[]) {
  const failed = items.filter((i) => i.outcome === "error");
  const ok = items.length - failed.length;
  if (ok > 0) message.success(`${faNum(ok)} فایل بارگذاری شد`);
  failed.forEach((f) => message.error(`${f.name}: ${f.error}`, 6));
}

/** Check-in / new version dialog: a file (optional for check-in), a comment and major/minor. */
export function VersionDialog({ doc, mode, minor, open, onClose, onDone }: {
  doc: { id: string; name: string };
  mode: "version" | "checkin";
  minor: boolean;
  open: boolean;
  onClose: () => void;
  onDone: () => void;
}) {
  const [file, setFile] = useState<File | null>(null);
  const [comment, setComment] = useState("");
  const [major, setMajor] = useState(false);
  const [busy, setBusy] = useState(false);
  const submit = async () => {
    if (mode === "version" && !file) return message.warning("فایل نسخهٔ جدید را انتخاب کنید");
    setBusy(true);
    try {
      if (file) {
        const fd = new FormData();
        fd.append("comment", comment);
        fd.append("major", String(major));
        fd.append("file", file, file.name);
        await api.post(`/documents/${doc.id}/${mode === "checkin" ? "checkin" : "versions"}`, fd);
      } else await api.post(`/documents/${doc.id}/checkin`, { comment, major });
      message.success(mode === "checkin" ? "سند ثبت و قفل آن باز شد" : "نسخهٔ جدید ذخیره شد");
      setFile(null);
      setComment("");
      onDone();
      onClose();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal title={mode === "checkin" ? `ثبت و باز کردن قفل «${doc.name}»` : `نسخهٔ جدید «${doc.name}»`} open={open} onCancel={onClose} onOk={submit}
      okText={mode === "checkin" ? "ثبت" : "ذخیره"} confirmLoading={busy} destroyOnHidden>
      <Space direction="vertical" style={{ width: "100%" }}>
        <Upload maxCount={1} beforeUpload={(f) => { setFile(f); return false; }} onRemove={() => setFile(null)} fileList={file ? [{ uid: "1", name: file.name, status: "done" }] : []}>
          <Button icon={<UploadOutlined />}>{mode === "checkin" ? "فایل تغییریافته (اختیاری)" : "انتخاب فایل"}</Button>
        </Upload>
        <Input.TextArea rows={2} placeholder="توضیح نسخه (چه تغییری کرد؟)" value={comment} onChange={(e) => setComment(e.target.value)} maxLength={1000} />
        {minor && <Checkbox checked={major} onChange={(e) => setMajor(e.target.checked)}>انتشار به‌عنوان نسخهٔ اصلی</Checkbox>}
      </Space>
    </Modal>
  );
}

/** The actions on one document as a menu, offered by the document's own rights codes (its list row's, decided as the
 * document page and the server decide them: row filters included); the server checks every permission again. */
export function useDocumentActions(lib: Library | undefined, refresh: () => void) {
  const { me } = useAuth();
  const nav = useNavigate();
  const [versionFor, setVersionFor] = useState<{ doc: DocItem; mode: "version" | "checkin" } | null>(null);
  const [moving, setMoving] = useState<DocItem | null>(null);

  const run = async (fn: () => Promise<unknown>, done?: string) => {
    try {
      await fn();
      if (done) message.success(done);
      refresh();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const items = (d: DocItem): MenuProps["items"] => {
    const p = d.permissions ?? [];
    const mine = d.checkedOutBy === me.user.id;
    const list: MenuProps["items"] = [{ key: "open", label: "باز کردن", onClick: () => nav(`/documents/${d.id}`) }];
    if (can(p, "export")) list.push({ key: "download", label: "دریافت فایل", onClick: () => window.open(`/api/documents/${d.id}/download`, "_blank") });
    if (can(p, "edit")) {
      list.push({ type: "divider" });
      if (!d.checkedOutBy) list.push({ key: "checkout", label: "قفل برای ویرایش", onClick: () => run(() => api.post(`/documents/${d.id}/checkout`), "سند برای شما قفل شد") });
      if (mine) list.push({ key: "checkin", label: "ثبت و باز کردن قفل", onClick: () => setVersionFor({ doc: d, mode: "checkin" }) });
      if (!d.checkedOutBy || mine) list.push({ key: "version", label: "بارگذاری نسخهٔ جدید", onClick: () => setVersionFor({ doc: d, mode: "version" }) });
      if (d.status === "draft" || d.status === "rejected")
        list.push({ key: "submit", label: lib?.settings.contentApproval ? "ارسال برای تأیید" : "انتشار", onClick: () => commentAction(lib?.settings.contentApproval ? "ارسال برای تأیید" : "انتشار نسخهٔ اصلی", `/documents/${d.id}/submit`, refresh, { versionId: d.visibleVersionId }) });
      list.push({ key: "move", label: "انتقال به پوشهٔ دیگر", onClick: () => setMoving(d) });
    }
    if (d.checkedOutBy && (mine || can(p, "approve") || can(p, "manage_lists")))
      list.push({ key: "discard", label: "لغو قفل", onClick: () => run(() => api.post(`/documents/${d.id}/discard-checkout`), "قفل لغو شد") });
    // the author of the pending version does not decide on it (four-eyes rule): the server refuses, so neither is offered
    if (can(p, "approve") && d.status === "pending_approval" && !d.makerChecker) {
      list.push({ type: "divider" });
      list.push({ key: "approve", label: "تأیید و انتشار", onClick: () => commentAction("تأیید و انتشار سند", `/documents/${d.id}/approve`, refresh, { versionId: d.visibleVersionId }) });
      list.push({ key: "reject", label: "رد", danger: true, onClick: () => commentAction("رد سند", `/documents/${d.id}/reject`, refresh, { required: true, versionId: d.visibleVersionId }) });
    }
    if (can(p, "delete")) {
      list.push({ type: "divider" });
      list.push({
        key: "delete", label: "حذف (انتقال به سطل بازیافت)", danger: true,
        onClick: () => Modal.confirm({ title: `«${d.name}» حذف شود؟`, content: "از سطل بازیافت قابل بازگرداندن است.", okButtonProps: { danger: true }, onOk: () => run(() => api.del(`/documents/${d.id}`), "سند حذف شد") }),
      });
    }
    return list;
  };

  const dialogs = (
    <>
      {versionFor && (
        <VersionDialog doc={versionFor.doc} mode={versionFor.mode} minor={lib?.settings.versioning === "major_minor"} open onClose={() => setVersionFor(null)} onDone={refresh} />
      )}
      {moving && lib && <MoveDialog doc={moving} libraryId={lib.id} onClose={() => setMoving(null)} onDone={refresh} />}
    </>
  );
  return { items, dialogs };
}

function folderSelectTree(folders: Folder[]) {
  const nodes = folderTree(folders, "ریشهٔ کتابخانه");
  const map = (n: ReturnType<typeof folderTree>[number]): any => ({ value: n.key, title: n.title, children: n.children.map(map) });
  return nodes.map(map);
}

function MoveDialog({ doc, libraryId, onClose, onDone }: { doc: DocItem; libraryId: string; onClose: () => void; onDone: () => void }) {
  const folders = useQuery({ queryKey: ["library-folders", libraryId], queryFn: () => api.get<Folder[]>(`/libraries/${libraryId}/folders`) });
  const [target, setTarget] = useState<string>(doc.folderId ?? ROOT);
  return (
    <Modal title={`انتقال «${doc.name}»`} open onCancel={onClose} okText="انتقال" destroyOnHidden onOk={async () => {
      try {
        await api.post(`/documents/${doc.id}/move`, { folderId: target === ROOT ? null : target });
        message.success("سند منتقل شد");
        onDone();
        onClose();
      } catch (e) {
        message.error(errorMessage(e));
      }
    }}>
      <TreeSelect style={{ width: "100%" }} value={target} onChange={setTarget} treeData={folderSelectTree(folders.data ?? [])} treeDefaultExpandAll />
    </Modal>
  );
}

/** «ویرایش گروهی»: the columns filled in and tags added or removed on every selected document; the server checks each
 * document on its own and reports the ones it does not change. */
export function BulkEditDialog({ library, docs, onClose, onDone }: { library: Library; docs: DocItem[]; onClose: () => void; onDone: (allSaved: boolean) => void }) {
  const [values, setValues] = useState<Record<string, unknown>>({});
  const [addTags, setAddTags] = useState<string[]>([]);
  const [removeTags, setRemoveTags] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  // a column left empty is not changed, so none is required here
  const columns = library.settings.columns.map((c) => ({ ...c, required: false, default: undefined }));
  const save = async () => {
    const metadata = filledValues(values);
    if (Object.keys(metadata).length === 0 && addTags.length === 0 && removeTags.length === 0) return message.warning("تغییری وارد نشده است");
    setBusy(true);
    try {
      const results = await api.patch<BulkResult[]>("/documents/bulk", { ids: docs.map((d) => d.id), metadata, addTags, removeTags });
      const failed = results.filter((r) => !r.ok);
      const saved = results.length - failed.length;
      if (saved > 0) message.success(`مشخصات ${faNum(saved)} سند ذخیره شد`);
      failed.forEach((f) => message.error(`${docs.find((d) => d.id === f.id)?.name ?? ""}: ${f.error}`, 6));
      onDone(failed.length === 0);
      if (failed.length === 0) onClose();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal title={`ویرایش گروهی ${faNum(docs.length)} سند`} open onCancel={onClose} onOk={save} okText="ذخیره" confirmLoading={busy} destroyOnHidden>
      <Typography.Paragraph type="secondary">فقط ستون‌هایی که پر کنید در همهٔ اسناد انتخاب‌شده تغییر می‌کنند.</Typography.Paragraph>
      <MetadataEditor columns={columns} value={values} onChange={setValues} />
      <Form layout="vertical" component="div">
        <Form.Item label="افزودن برچسب"><Select mode="tags" value={addTags} onChange={setAddTags} open={false} /></Form.Item>
        <Form.Item label="برداشتن برچسب"><Select mode="tags" value={removeTags} onChange={setRemoveTags} open={false} /></Form.Item>
      </Form>
    </Modal>
  );
}

function RecycleBin({ library, open, onClose, onChanged }: { library: Library; open: boolean; onClose: () => void; onChanged: () => void }) {
  const bin = useQuery({ queryKey: ["library-bin", library.id], queryFn: () => api.get<any[]>(`/libraries/${library.id}/recycle-bin`), enabled: open });
  const [selected, setSelected] = useState<React.Key[]>([]);
  const items = () => (bin.data ?? []).filter((x) => selected.includes(`${x.type}:${x.id}`)).map((x) => ({ type: x.type, id: x.id }));
  const act = async (what: "restore" | "purge") => {
    try {
      await api.post(`/libraries/${library.id}/recycle-bin/${what}`, { items: items() });
      message.success(what === "restore" ? "بازگردانده شد" : "از سطل حذف شد");
      setSelected([]);
      await bin.refetch();
      onChanged();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <Drawer title="سطل بازیافت" open={open} onClose={onClose} size="large" destroyOnHidden
      extra={
        <Space>
          <Button disabled={selected.length === 0} onClick={() => act("restore")}>بازگرداندن</Button>
          <Popconfirm title="موارد انتخاب‌شده از سطل حذف شوند؟" description="تا پایان مهلت نگهداری، مدیران فضای کاری می‌توانند آن‌ها را بازگردانند."
            okButtonProps={{ danger: true }} onConfirm={() => act("purge")}>
            <Button danger disabled={selected.length === 0}>حذف از سطل</Button>
          </Popconfirm>
        </Space>
      }>
      <Table size="small" rowKey={(x: any) => `${x.type}:${x.id}`} loading={bin.isLoading} dataSource={bin.data ?? []} pagination={false}
        rowSelection={{ selectedRowKeys: selected, onChange: setSelected }}
        locale={{ emptyText: "سطل بازیافت خالی است" }}
        columns={[
          { title: "نام", render: (_, x: any) => <Space><FileIcon folder={x.type === "folder"} extension={x.type === "folder" ? null : "." + String(x.name).split(".").pop()} />{x.name}{x.type === "folder" && <span className="muted">({faNum(x.documents)} سند)</span>}</Space> },
          { title: "حذف‌کننده", dataIndex: "deletedByName" },
          { title: "زمان حذف", render: (_, x: any) => formatJalali(x.deletedAt, true) },
        ]} />
    </Drawer>
  );
}

export function LibraryPage() {
  const { id } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const [sp, setSp] = useSearchParams();
  const folderId = sp.get("folder");
  const [q, setQ] = useState("");
  const [status, setStatus] = useState<string | undefined>();
  const [recursive, setRecursive] = useState(false);
  const [page, setPage] = useState(1);
  const [showUpload, setShowUpload] = useState(false);
  const [uploadMeta, setUploadMeta] = useState<Record<string, unknown>>({});
  const [selected, setSelected] = useState<React.Key[]>([]);
  const [bulkOpen, setBulkOpen] = useState(false);
  const [replace, setReplace] = useState(false);
  const [publish, setPublish] = useState(false);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [binOpen, setBinOpen] = useState(false);
  const [perm, setPerm] = useState<{ id: string; title: string } | null>(null);
  const [folderDialog, setFolderDialog] = useState<{ mode: "new" | "rename"; name: string } | null>(null);

  const lib = useQuery({ queryKey: ["library", id], queryFn: () => api.get<Library>(`/libraries/${id}`) });
  const folders = useQuery({ queryKey: ["library-folders", id], queryFn: () => api.get<Folder[]>(`/libraries/${id}/folders`) });
  const docs = useQuery({
    queryKey: ["library-docs", id, folderId, q, status, recursive, page],
    queryFn: () => api.get<Paged<DocItem>>("/documents", { libraryId: id, folderId: folderId ?? undefined, q, status, recursive: recursive || (!!q && !folderId), page, pageSize: 50 }),
    refetchInterval: (query) => (query.state.data?.items.some((d) => d.indexStatus === "pending" || d.indexStatus === "indexing") ? 4000 : false),
  });
  const refresh = useCallback(() => {
    void qc.invalidateQueries({ queryKey: ["library-docs", id] });
    void qc.invalidateQueries({ queryKey: ["library", id] });
  }, [qc, id]);
  useLiveEvent("documents.changed", refresh);
  const actions = useDocumentActions(lib.data, refresh);

  const tree = useMemo(() => folderTree(folders.data ?? [], "همهٔ اسناد"), [folders.data]);
  const currentFolder = folders.data?.find((f) => f.id === folderId);

  if (lib.isLoading) return <div className="page"><Spin /></div>;
  if (!lib.data) return <div className="page">{refusedSecurable(lib.error) ? <AccessDenied error={lib.error} /> : <Alert type="error" title={errorMessage(lib.error)} />}</div>;
  const l = lib.data;
  const p = l.permissions;
  const columns = l.settings.columns.filter((c) => c.showInList !== false);

  // the metadata of this upload's new documents (the columns' defaults to start with); a version readers would see at
  // once (no drafts here, or «انتشار») needs the required ones, as the server checks
  const publishes = l.settings.versioning !== "major_minor" || publish;
  const missing = publishes && !replace ? missingRequired(l.settings.columns, uploadMeta) : [];
  const uploadProps = (zip: boolean): UploadProps => ({
    name: "file",
    multiple: !zip,
    accept: zip ? ".zip" : l.settings.allowedExtensions.length ? l.settings.allowedExtensions.join(",") : undefined,
    action: `/api/documents/${zip ? "upload-zip" : "upload"}?libraryId=${l.id}${folderId ? `&folderId=${folderId}` : ""}&replace=${replace}&publish=${publish}`,
    headers: { "X-Raval-Request": "1" },
    withCredentials: true,
    showUploadList: { showRemoveIcon: false },
    data: l.settings.columns.length > 0 ? { metadata: JSON.stringify(filledValues(uploadMeta)) } : undefined,
    disabled: missing.length > 0,
    onChange: (info) => {
      if (info.file.status === "done") {
        reportUpload(info.file.response as UploadItem[]);
        refresh();
        if (zip) void qc.invalidateQueries({ queryKey: ["library-folders", id] });
      } else if (info.file.status === "error") {
        // the error of the app's upload request (uploadRequest, theme.ts): the text the upload list shows for the file
        message.error(`${info.file.name}: ${info.file.error?.message || "بارگذاری نشد"}`);
      }
    },
  });

  const selectFolder = (key: string) => {
    const next = new URLSearchParams(sp);
    if (key === ROOT) next.delete("folder");
    else next.set("folder", key);
    setSp(next);
    setPage(1);
    setSelected([]);
  };

  const folderPermissions = async () => {
    if (!currentFolder) return;
    try {
      const r = await api.post<{ securableId: string }>(`/libraries/${l.id}/folders/${currentFolder.id}/securable`);
      setPerm({ id: r.securableId, title: `دسترسی‌های پوشهٔ «${currentFolder.name}»` });
      void qc.invalidateQueries({ queryKey: ["library-folders", id] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const saveFolder = async () => {
    if (!folderDialog) return;
    try {
      if (folderDialog.mode === "new") await api.post(`/libraries/${l.id}/folders`, { parentId: folderId, name: folderDialog.name });
      else await api.put(`/libraries/${l.id}/folders/${folderId}`, { name: folderDialog.name });
      setFolderDialog(null);
      await qc.invalidateQueries({ queryKey: ["library-folders", id] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const more: MenuProps["items"] = [
    { key: "bin", icon: <RestOutlined />, label: "سطل بازیافت", onClick: () => setBinOpen(true) },
    ...(can(p, "manage_permissions") ? [{ key: "perm", icon: <TeamOutlined />, label: "دسترسی‌های کتابخانه", onClick: () => setPerm({ id: l.securableId, title: `دسترسی‌های «${l.name}»` }) }] : [requestAccessItem(l.securableId, nav)!]),
    ...(can(p, "manage_lists") ? [{ key: "settings", icon: <SettingOutlined />, label: "تنظیمات کتابخانه", onClick: () => setSettingsOpen(true) }] : []),
  ];

  return (
    <div className="page">
      <PageHeader
        title={l.name}
        subtitle={
          <Space size={6} wrap split={<Divider type="vertical" />}>
            {l.workspace && <Link to={`/workspaces/${l.workspace.id}`}>{l.workspace.name}</Link>}
            {l.stats && <span>{faNum(l.stats.documents)} سند، {fileSize(l.stats.size)}</span>}
            {l.stats && l.stats.pending > 0 && <Tag color="gold">{faNum(l.stats.pending)} در انتظار تأیید</Tag>}
            {l.uniquePermissions && <Tag icon={<LockOutlined />}>دسترسی اختصاصی</Tag>}
            {l.workspaceArchived && <Tag icon={<InboxOutlined />}>بایگانی‌شده</Tag>}
          </Space>
        }
        actions={
          <>
            {can(p, "add") && <Button type="primary" icon={<UploadOutlined />} onClick={() => {
              if (!showUpload) setUploadMeta(columnDefaults(l.settings.columns));
              setShowUpload(!showUpload);
            }}>بارگذاری</Button>}
            {can(p, "add") && <Button icon={<FolderAddOutlined />} onClick={() => setFolderDialog({ mode: "new", name: "" })}>پوشهٔ جدید</Button>}
            {can(p, "manage_permissions") && <PermissionsButton item="library" onClick={() => setPerm({ id: l.securableId, title: `دسترسی‌های «${l.name}»` })} />}
            <Dropdown menu={{ items: more }}><Button icon={<MoreOutlined />} /></Dropdown>
          </>
        }
      />
      {showUpload && (
        <Card size="small" style={{ marginBottom: 12 }}>
          {l.settings.columns.length > 0 && (
            <>
              <Typography.Text strong>مشخصات اسناد این بارگذاری</Typography.Text>
              <MetadataEditor columns={l.settings.columns} value={uploadMeta} onChange={setUploadMeta} />
              {missing.length > 0 && (
                <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={`برای انتشار این مشخصات را پر کنید: ${missing.map((m) => `«${m}»`).join("، ")}`} />
              )}
            </>
          )}
          <Upload.Dragger {...uploadProps(false)}>
            <p className="ant-upload-drag-icon"><InboxOutlined /></p>
            <p>فایل‌ها را اینجا رها کنید یا برای انتخاب کلیک کنید</p>
            <p className="muted">{currentFolder ? `در پوشهٔ «${currentFolder.name}»` : "در ریشهٔ کتابخانه"}</p>
          </Upload.Dragger>
          <Space wrap style={{ marginTop: 8 }}>
            <Checkbox checked={replace} onChange={(e) => setReplace(e.target.checked)}>فایل هم‌نام، نسخهٔ جدید سند موجود شود</Checkbox>
            {l.settings.versioning === "major_minor" && <Checkbox checked={publish} onChange={(e) => setPublish(e.target.checked)}>انتشار به‌عنوان نسخهٔ اصلی</Checkbox>}
            <Upload {...uploadProps(true)}><Button icon={<FileZipOutlined />}>بارگذاری فایل فشرده (zip) با پوشه‌ها</Button></Upload>
          </Space>
        </Card>
      )}
      <Row gutter={[16, 16]}>
        <Col xs={24} md={7} lg={6}>
          <Card size="small" title="پوشه‌ها" styles={{ body: { padding: 8 } }}>
            {folders.isLoading ? <Spin /> : (
              <Tree
                blockNode
                defaultExpandAll
                selectedKeys={[folderId ?? ROOT]}
                treeData={tree as any}
                onSelect={(keys) => keys.length && selectFolder(String(keys[0]))}
                titleRender={(n: any) => <Space size={4}>{n.title}{n.folder?.unique && <Tooltip title="دسترسی اختصاصی"><LockOutlined className="muted" /></Tooltip>}</Space>}
              />
            )}
            {currentFolder && (
              <Space size={4} wrap style={{ marginTop: 8 }}>
                {can(p, "edit") && <Button size="small" icon={<EditOutlined />} onClick={() => setFolderDialog({ mode: "rename", name: currentFolder.name })}>تغییر نام</Button>}
                {(can(p, "manage_permissions") || can(p, "share")) && <PermissionsButton item="folder" size="small" onClick={folderPermissions} />}
                {can(p, "delete") && (
                  <Popconfirm title={`پوشهٔ «${currentFolder.name}» و همهٔ محتوای آن حذف شود؟`} okButtonProps={{ danger: true }} onConfirm={async () => {
                    try {
                      await api.del(`/libraries/${l.id}/folders/${currentFolder.id}`);
                      selectFolder(currentFolder.parentId ?? ROOT);
                      await qc.invalidateQueries({ queryKey: ["library-folders", id] });
                      refresh();
                    } catch (e) {
                      message.error(errorMessage(e));
                    }
                  }}>
                    <Button size="small" danger icon={<DeleteOutlined />}>حذف</Button>
                  </Popconfirm>
                )}
              </Space>
            )}
          </Card>
        </Col>
        <Col xs={24} md={17} lg={18}>
          <Card size="small">
            <Space wrap style={{ marginBottom: 12 }}>
              <Input.Search allowClear placeholder="جست‌وجو در نام، مشخصات و متن اسناد" style={{ width: 320 }} onSearch={(v) => { setQ(v); setPage(1); setSelected([]); }} />
              <Select allowClear placeholder="وضعیت" style={{ width: 160 }} value={status} onChange={(v) => { setStatus(v); setPage(1); }}
                options={Object.entries(STATUS_LABEL).map(([value, label]) => ({ value, label }))} />
              <Space size={4}><Switch size="small" checked={recursive} onChange={(v) => { setRecursive(v); setPage(1); }} /><span>با زیرپوشه‌ها</span></Space>
              <Tooltip title="تازه‌سازی"><Button icon={<ReloadOutlined />} onClick={refresh} /></Tooltip>
              {selected.length > 0 && <Button icon={<EditOutlined />} onClick={() => setBulkOpen(true)}>ویرایش گروهی {faNum(selected.length)} سند</Button>}
            </Space>
            <Table
              size="small"
              rowKey="id"
              rowSelection={can(p, "edit") ? {
                selectedRowKeys: selected,
                onChange: setSelected,
                getCheckboxProps: (d: DocItem) => ({ disabled: !can(d.permissions ?? [], "edit") }),
              } : undefined}
              loading={docs.isLoading}
              dataSource={docs.data?.items ?? []}
              scroll={{ x: true }}
              locale={{ emptyText: <Empty description={q ? "سندی پیدا نشد" : "این پوشه خالی است"} /> }}
              pagination={{ current: page, pageSize: 50, total: docs.data?.total ?? 0, onChange: (n) => { setPage(n); setSelected([]); }, showSizeChanger: false, showTotal: (t) => `${faNum(t)} سند` }}
              columns={[
                {
                  title: "نام",
                  render: (_, d: DocItem) => (
                    <Space size={6}>
                      <FileIcon extension={d.extension} />
                      <Link to={`/documents/${d.id}`}>{d.title || d.name}</Link>
                      {d.title && <span className="muted" style={{ fontSize: 12 }}>{d.name}</span>}
                      {d.uniquePermissions && <Tooltip title="دسترسی اختصاصی"><LockOutlined className="muted" /></Tooltip>}
                    </Space>
                  ),
                },
                ...columns.map((c) => ({ title: c.label, key: c.key, render: (_: unknown, d: DocItem) => metaText(c, d.metadata?.[c.key]) })),
                {
                  title: "وضعیت",
                  render: (_, d: DocItem) => (
                    <Space size={2} wrap>
                      <StatusTag status={d.status} />
                      <CheckoutTag name={d.checkedOutByName} />
                      <IndexTag status={d.indexStatus} />
                    </Space>
                  ),
                },
                { title: "نسخه", render: (_, d: DocItem) => label(d.versionLabel) },
                { title: "اندازه", render: (_, d: DocItem) => <span style={{ whiteSpace: "nowrap" }}>{fileSize(d.size)}</span> },
                {
                  title: "آخرین تغییر",
                  render: (_, d: DocItem) => <Tooltip title={`${formatJalali(d.updatedAt, true)}، ${d.updatedByName ?? ""}`}><span style={{ whiteSpace: "nowrap" }}>{relativeTime(d.updatedAt)}</span></Tooltip>,
                },
                { title: "", width: 48, render: (_, d: DocItem) => <Dropdown menu={{ items: actions.items(d) }} trigger={["click"]}><Button type="text" icon={<MoreOutlined />} /></Dropdown> },
              ]}
            />
          </Card>
        </Col>
      </Row>
      {actions.dialogs}
      {bulkOpen && (
        <BulkEditDialog library={l} docs={(docs.data?.items ?? []).filter((d) => selected.includes(d.id))} onClose={() => setBulkOpen(false)}
          onDone={(allSaved) => { if (allSaved) setSelected([]); refresh(); }} />
      )}
      <Modal title={folderDialog?.mode === "rename" ? "تغییر نام پوشه" : "پوشهٔ جدید"} open={!!folderDialog} onCancel={() => setFolderDialog(null)} onOk={saveFolder} okText="ذخیره" destroyOnHidden>
        <Input autoFocus value={folderDialog?.name} onChange={(e) => setFolderDialog((f) => (f ? { ...f, name: e.target.value } : f))} onPressEnter={saveFolder} placeholder="نام پوشه" />
        {folderDialog?.mode === "new" && <div className="muted" style={{ marginTop: 6 }}>{currentFolder ? `درون «${currentFolder.name}»` : "در ریشهٔ کتابخانه"}</div>}
      </Modal>
      {settingsOpen && <LibrarySettingsDrawer library={l} open onClose={() => setSettingsOpen(false)} />}
      <RecycleBin library={l} open={binOpen} onClose={() => setBinOpen(false)} onChanged={() => { refresh(); void qc.invalidateQueries({ queryKey: ["library-folders", id] }); }} />
      {perm && (
        <PermissionsPanel securableId={perm.id} open onClose={() => { setPerm(null); refresh(); void qc.invalidateQueries({ queryKey: ["library-folders", id] }); }}
          title={perm.title} rowFields={documentFields(l.settings.columns) as any} />
      )}
    </div>
  );
}
