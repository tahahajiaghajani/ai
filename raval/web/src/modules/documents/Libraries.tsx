// Workspace tab «اسناد» (libraries of a workspace, the workspace's recycle bin) and the library settings form with its
// metadata columns.
import { useState, type Key } from "react";
import { Button, Card, Col, Divider, Drawer, Empty, Form, Input, InputNumber, Modal, Popconfirm, Radio, Row, Select, Space, Spin, Switch, Table, Tag, Typography, message, theme } from "antd";
import { DeleteOutlined, FolderOpenOutlined, PlusOutlined, RestOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router";
import type { Workspace } from "@/app/modules";
import { api, errorMessage } from "@/app/api";
import { FIELD_TYPE_LABELS } from "@/components/forms/schema";
import { formatJalali } from "@/lib/jalali";
import { faNum, normalize } from "@/lib/persian";
import { AiSettings, AiTags } from "./AiSettings";
import { FileIcon } from "./bits";
import { ColumnInput, isBlankValue } from "./MetadataEditor";
import { COLUMN_TYPES, fileSize, type ColumnDef, type Library, type LibrarySettings } from "./types";

export const DEFAULT_SETTINGS: LibrarySettings = {
  versioning: "major",
  maxVersions: 0,
  requireCheckout: false,
  contentApproval: false,
  aiEnabled: false,
  autoSummary: false,
  sensitivity: "internal",
  columns: [],
  allowedExtensions: [],
};

const OPTION_TYPES = ["select", "multiselect", "radio", "checkboxes"];

/** A column's help text and default value (the row's expanded part). */
function ColumnDetails({ col, onChange }: { col: ColumnDef; onChange: (patch: Partial<ColumnDef>) => void }) {
  return (
    <Row gutter={16}>
      <Col xs={24} md={12}>
        <Form.Item label="راهنما (زیر فیلد نمایش داده می‌شود)">
          <Input.TextArea rows={2} maxLength={500} value={col.help ?? ""} onChange={(e) => onChange({ help: e.target.value })} />
        </Form.Item>
      </Col>
      <Col xs={24} md={12}>
        <Form.Item label="مقدار پیش‌فرض سند جدید">
          <ColumnInput col={col} value={col.default} onChange={(v) => onChange({ default: isBlankValue(v) ? null : v })} />
        </Form.Item>
      </Col>
    </Row>
  );
}

export function ColumnsEditor({ value, onChange }: { value: ColumnDef[]; onChange: (v: ColumnDef[]) => void }) {
  const set = (i: number, patch: Partial<ColumnDef>) => onChange(value.map((c, j) => (j === i ? { ...c, ...patch } : c)));
  return (
    <>
      <Table
        size="small"
        rowKey={(_, i) => String(i)}
        pagination={false}
        dataSource={value}
        scroll={{ x: true }}
        locale={{ emptyText: "ستونی تعریف نشده است" }}
        expandable={{ expandedRowRender: (c, i) => <ColumnDetails col={c} onChange={(patch) => set(i, patch)} /> }}
        columns={[
          { title: "عنوان", render: (_, c, i) => <Input value={c.label} onChange={(e) => set(i, { label: e.target.value })} style={{ minWidth: 120 }} /> },
          { title: "کلید", render: (_, c, i) => <Input className="ltr" value={c.key} onChange={(e) => set(i, { key: e.target.value.replace(/[^a-zA-Z0-9_]/g, "") })} style={{ minWidth: 100 }} /> },
          {
            title: "نوع",
            render: (_, c, i) => (
              <Select value={c.type} style={{ minWidth: 130 }} onChange={(t) => set(i, { type: t, options: OPTION_TYPES.includes(t) ? c.options ?? [] : null, default: null })}
                options={COLUMN_TYPES.map((t) => ({ value: t, label: FIELD_TYPE_LABELS[t] }))} />
            ),
          },
          {
            title: "گزینه‌ها",
            render: (_, c, i) => OPTION_TYPES.includes(c.type) ? (
              <Select mode="tags" style={{ minWidth: 180 }} value={(c.options ?? []).map((o) => o.value)} placeholder="گزینه‌ها را بنویسید"
                onChange={(vals: string[]) => set(i, { options: vals.map((v) => ({ value: v, label: c.options?.find((o) => o.value === v)?.label ?? v })) })} />
            ) : <span className="muted">—</span>,
          },
          { title: "لازم", render: (_, c, i) => <Switch size="small" checked={!!c.required} onChange={(v) => set(i, { required: v })} /> },
          { title: "در فهرست", render: (_, c, i) => <Switch size="small" checked={c.showInList !== false} onChange={(v) => set(i, { showInList: v })} /> },
          { title: "", render: (_, __, i) => <Button type="text" danger icon={<DeleteOutlined />} onClick={() => onChange(value.filter((_, j) => j !== i))} /> },
        ]}
      />
      <Button style={{ marginTop: 8 }} icon={<PlusOutlined />} onClick={() => onChange([...value, { key: `col${value.length + 1}`, label: "", type: "text", showInList: true }])}>
        افزودن ستون
      </Button>
    </>
  );
}

/** Versioning, check-out, approval, allowed types and metadata columns of a library (its AI: AiSettings). */
export function LibrarySettingsForm({ value, onChange }: { value: LibrarySettings; onChange: (v: LibrarySettings) => void }) {
  const set = (patch: Partial<LibrarySettings>) => onChange({ ...value, ...patch });
  return (
    <Form layout="vertical" component="div">
      <Form.Item label="نسخه‌بندی">
        <Radio.Group value={value.versioning} onChange={(e) => set({ versioning: e.target.value })} options={[
          { value: "none", label: "بدون نسخه" },
          { value: "major", label: "نسخه‌های اصلی (۱٫۰، ۲٫۰)" },
          { value: "major_minor", label: "اصلی و فرعی (پیش‌نویس ۱٫۱، ۱٫۲)" },
        ]} />
      </Form.Item>
      {value.versioning !== "none" && (
        <Form.Item label="تعداد نسخه‌های اصلی نگه‌داشته (۰ = همه)">
          <InputNumber min={0} max={1000} value={value.maxVersions} onChange={(v) => set({ maxVersions: Number(v ?? 0) })} />
        </Form.Item>
      )}
      <Row gutter={16}>
        <Col xs={24} md={12}>
          <Form.Item label="تأیید محتوا پیش از انتشار"><Switch checked={value.contentApproval} onChange={(v) => set({ contentApproval: v })} /></Form.Item>
        </Col>
        <Col xs={24} md={12}>
          <Form.Item label="قفل اجباری پیش از ویرایش"><Switch checked={value.requireCheckout} onChange={(v) => set({ requireCheckout: v })} /></Form.Item>
        </Col>
      </Row>
      <Form.Item label="پسوندهای مجاز (خالی = همه)">
        <Select mode="tags" value={value.allowedExtensions} onChange={(v: string[]) => set({ allowedExtensions: v })} placeholder=".pdf .docx" className="ltr" />
      </Form.Item>
      <Divider titlePlacement="start">ستون‌های مشخصات</Divider>
      <ColumnsEditor value={value.columns} onChange={(columns) => set({ columns })} />
    </Form>
  );
}

/** Settings of an existing library (name, description, behaviour, columns), re-indexing and deletion. */
export function LibrarySettingsDrawer({ library, open, onClose }: { library: Library; open: boolean; onClose: () => void }) {
  const qc = useQueryClient();
  const nav = useNavigate();
  const [name, setName] = useState(library.name);
  const [description, setDescription] = useState(library.description ?? "");
  const [settings, setSettings] = useState<LibrarySettings>({ ...DEFAULT_SETTINGS, ...library.settings });
  const [saving, setSaving] = useState(false);
  const save = async () => {
    setSaving(true);
    try {
      await api.put(`/libraries/${library.id}`, { name, description, settings });
      message.success("تنظیمات ذخیره شد");
      await qc.invalidateQueries({ queryKey: ["library", library.id] });
      onClose();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <Drawer title={`تنظیمات «${library.name}»`} open={open} onClose={onClose} size="large" destroyOnHidden
      extra={<Button type="primary" loading={saving} onClick={save}>ذخیره</Button>}>
      <Form layout="vertical" component="div">
        <Form.Item label="نام" required><Input value={name} onChange={(e) => setName(e.target.value)} /></Form.Item>
        <Form.Item label="توضیح"><Input.TextArea rows={2} value={description} onChange={(e) => setDescription(e.target.value)} /></Form.Item>
      </Form>
      <LibrarySettingsForm value={settings} onChange={setSettings} />
      <Divider titlePlacement="start">هوش مصنوعی</Divider>
      <Form layout="vertical" component="div">
        <AiSettings value={settings} onChange={setSettings} canGovern={library.permissions.includes("manage_permissions")} libraryId={library.id} />
      </Form>
      <Divider />
      <Space wrap>
        <Popconfirm title="همهٔ اسناد این کتابخانه دوباره نمایه شوند؟ (در ساعت‌های کم‌کار انجام می‌شود)" onConfirm={async () => {
          try {
            const r = await api.post<{ queued: number }>(`/libraries/${library.id}/reindex`);
            message.success(`${faNum(r.queued)} نسخه در صف نمایه‌سازی قرار گرفت`);
          } catch (e) {
            message.error(errorMessage(e));
          }
        }}>
          <Button>نمایه‌سازی دوباره</Button>
        </Popconfirm>
        {library.permissions.includes("manage_workspace") && <DeleteLibrary library={library} />}
      </Space>
    </Drawer>
  );
}

/** Deleting a library: the workspace's administrators only, who type its name; it waits in the workspace's recycle bin. */
function DeleteLibrary({ library }: { library: Library }) {
  const qc = useQueryClient();
  const nav = useNavigate();
  const [open, setOpen] = useState(false);
  const [typed, setTyped] = useState("");
  const [busy, setBusy] = useState(false);
  // the server compares the same way: «ك»/«ي» of an Arabic keyboard, spaces around it
  const matches = typed.trim() !== "" && normalize(typed.trim()) === normalize(library.name.trim());
  const remove = async () => {
    if (!matches) return;
    setBusy(true);
    try {
      await api.del(`/libraries/${library.id}`, { confirm: typed });
      message.success("کتابخانه به سطل بازیافت فضای کاری رفت");
      setOpen(false);
      await qc.invalidateQueries({ queryKey: ["libraries"] });
      nav(`/workspaces/${library.workspaceId}`);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <>
      <Button danger icon={<DeleteOutlined />} onClick={() => { setTyped(""); setOpen(true); }}>حذف کتابخانه</Button>
      <Modal title={`حذف «${library.name}»`} open={open} onCancel={() => setOpen(false)} onOk={remove} okText="حذف"
        okButtonProps={{ danger: true, disabled: !matches, loading: busy }} destroyOnHidden>
        <Typography.Paragraph>
          کتابخانه با همهٔ اسنادش به سطل بازیافت فضای کاری می‌رود و مدیران فضای کاری تا پایان مهلت نگهداری می‌توانند آن را بازگردانند.
          برای حذف، نام کتابخانه را بنویسید.
        </Typography.Paragraph>
        <Input aria-label="نام کتابخانه" value={typed} placeholder={library.name} onChange={(e) => setTyped(e.target.value)} onPressEnter={remove} />
      </Modal>
    </>
  );
}

/** An entry of the workspace's recycle bin: a deleted library, or what a library's own bin emptied. */
interface WorkspaceBinEntry {
  type: "library" | "folder" | "document";
  id: string;
  name: string;
  deletedAt: string;
  deletedByName?: string | null;
  purgedAt?: string | null;
  purgedByName?: string | null;
  /** a library being deleted for good (in the background) */
  purging?: boolean;
  documents?: number;
  size?: number | null;
  library?: { id: string; name: string };
}

/** The workspace's recycle bin, for its administrators: deleted libraries and what the libraries' bins emptied, to
 * restore or delete for good. */
export function WorkspaceRecycleBin({ ws, open, onClose }: { ws: Workspace; open: boolean; onClose: () => void }) {
  const qc = useQueryClient();
  const { token } = theme.useToken();
  const bin = useQuery({
    queryKey: ["workspace-bin", ws.id], enabled: open,
    queryFn: () => api.get<WorkspaceBinEntry[]>("/libraries/recycle-bin", { workspaceId: ws.id }),
  });
  const [selected, setSelected] = useState<Key[]>([]);
  const keyOf = (x: WorkspaceBinEntry) => `${x.type}:${x.id}`;
  const chosen = () => (bin.data ?? []).filter((x) => selected.includes(keyOf(x)));
  const act = async (what: "restore" | "purge") => {
    const items = chosen();
    try {
      await api.post(`/libraries/recycle-bin/${what}`, { items: items.map((x) => ({ type: x.type, id: x.id })) });
      message.success(what === "restore" ? "بازگردانده شد"
        : items.some((x) => x.type === "library") ? "حذف همیشگی آغاز شد" : "برای همیشه حذف شد");
      setSelected([]);
      await qc.invalidateQueries({ queryKey: ["libraries"] });
    } catch (e) {
      message.error(errorMessage(e));
    }
    await bin.refetch();
  };
  return (
    <Drawer title="سطل بازیافت فضای کاری" open={open} onClose={onClose} size="large" destroyOnHidden
      extra={
        <Space>
          <Button disabled={selected.length === 0} onClick={() => act("restore")}>بازگرداندن</Button>
          <Popconfirm title="موارد انتخاب‌شده برای همیشه حذف شوند؟" description="اسناد، نسخه‌ها و فایل‌های آن‌ها پاک می‌شوند و بازگرداندنی نیستند."
            okButtonProps={{ danger: true }} onConfirm={() => act("purge")}>
            <Button danger disabled={selected.length === 0}>حذف همیشگی</Button>
          </Popconfirm>
        </Space>
      }>
      <Table size="small" rowKey={keyOf} loading={bin.isLoading} dataSource={bin.data ?? []} pagination={false}
        rowSelection={{ selectedRowKeys: selected, onChange: setSelected, getCheckboxProps: (x: WorkspaceBinEntry) => ({ disabled: !!x.purging }) }}
        locale={{ emptyText: "سطل بازیافت فضای کاری خالی است" }}
        columns={[
          {
            title: "نام",
            render: (_, x: WorkspaceBinEntry) => (
              <Space wrap>
                {x.type === "library" ? <FolderOpenOutlined style={{ color: token.colorPrimary }} />
                  : <FileIcon folder={x.type === "folder"} extension={x.type === "folder" ? null : "." + String(x.name).split(".").pop()} />}
                {x.name}
                {x.type === "library" && <Tag>کتابخانه</Tag>}
                {x.type !== "document" && <span className="muted">({faNum(x.documents ?? 0)} سند)</span>}
                {x.purging && <Tag color="red">در حال حذف</Tag>}
              </Space>
            ),
          },
          { title: "کتابخانه", render: (_, x: WorkspaceBinEntry) => x.library?.name ?? "—" },
          { title: "حجم", render: (_, x: WorkspaceBinEntry) => (x.size ? fileSize(x.size) : "") },
          { title: "حذف‌کننده", render: (_, x: WorkspaceBinEntry) => x.deletedByName ?? "" },
          { title: "زمان حذف", render: (_, x: WorkspaceBinEntry) => formatJalali(x.deletedAt, true) },
        ]} />
    </Drawer>
  );
}

/** Workspace tab «اسناد»: the libraries of the workspace and a new-library dialog. */
export function LibrariesTab({ ws }: { ws: Workspace }) {
  const nav = useNavigate();
  const { token } = theme.useToken();
  const qc = useQueryClient();
  const libs = useQuery({ queryKey: ["libraries", ws.id], queryFn: () => api.get<Library[]>("/libraries", { workspaceId: ws.id }) });
  const [open, setOpen] = useState(false);
  const [form] = Form.useForm();
  const [settings, setSettings] = useState<LibrarySettings>(DEFAULT_SETTINGS);
  const [binOpen, setBinOpen] = useState(false);
  // nothing new in an archived workspace (each library's own actions follow the rights the server offers on it)
  const canCreate = !ws.archivedAt && ws.permissions.includes("manage_lists");
  const administers = ws.permissions.includes("manage_workspace");

  const create = async () => {
    try {
      const v = await form.validateFields();
      const r = await api.post<{ id: string }>("/libraries", { workspaceId: ws.id, key: v.key, name: v.name, description: v.description, settings });
      setOpen(false);
      await qc.invalidateQueries({ queryKey: ["libraries", ws.id] });
      nav(`/libraries/${r.id}`);
    } catch (e: any) {
      if (e?.errorFields) return;
      message.error(errorMessage(e));
    }
  };

  return (
    <div>
      {(canCreate || administers) && (
        <Space style={{ marginBottom: 12 }}>
          {canCreate && (
            <Button type="primary" icon={<PlusOutlined />} onClick={() => { form.resetFields(); setSettings(DEFAULT_SETTINGS); setOpen(true); }}>کتابخانهٔ جدید</Button>
          )}
          {administers && <Button icon={<RestOutlined />} onClick={() => setBinOpen(true)}>سطل بازیافت</Button>}
        </Space>
      )}
      {administers && <WorkspaceRecycleBin ws={ws} open={binOpen} onClose={() => setBinOpen(false)} />}
      {libs.isLoading ? <Spin /> : (libs.data ?? []).length === 0 ? <Empty description="کتابخانه‌ای در این فضای کاری نیست" /> : (
        <Row gutter={[16, 16]}>
          {libs.data!.map((l) => (
            <Col key={l.id} xs={24} sm={12} lg={8}>
              <Card hoverable size="small" onClick={() => nav(`/libraries/${l.id}`)}>
                <Card.Meta
                  avatar={<FolderOpenOutlined style={{ fontSize: 22, color: token.colorPrimary }} />}
                  title={l.name}
                  description={
                    <>
                      {l.description && <Typography.Paragraph type="secondary" ellipsis={{ rows: 2 }} style={{ marginBottom: 6 }}>{l.description}</Typography.Paragraph>}
                      <Space size={4} wrap>
                        <Tag>{faNum(l.documents ?? 0)} سند</Tag>
                        {l.settings.contentApproval && <Tag color="gold">تأیید محتوا</Tag>}
                        <AiTags settings={l.settings} />
                      </Space>
                    </>
                  }
                />
              </Card>
            </Col>
          ))}
        </Row>
      )}
      <Modal title="کتابخانهٔ جدید" open={open} onCancel={() => setOpen(false)} onOk={create} okText="ساخت" width={860} destroyOnHidden>
        <Form form={form} layout="vertical">
          <Row gutter={16}>
            <Col xs={24} md={12}><Form.Item name="name" label="نام" rules={[{ required: true, message: "نام لازم است" }]}><Input /></Form.Item></Col>
            <Col xs={24} md={12}>
              <Form.Item name="key" label="کلید لاتین" rules={[{ required: true, pattern: /^[a-z][a-z0-9_-]{1,40}$/, message: "حروف کوچک لاتین، عدد، - و _" }]}>
                <Input className="ltr" />
              </Form.Item>
            </Col>
          </Row>
          <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
        </Form>
        <LibrarySettingsForm value={settings} onChange={setSettings} />
        <Form layout="vertical" component="div">
          <AiSettings value={settings} onChange={setSettings} canGovern={ws.permissions.includes("manage_permissions")} />
        </Form>
      </Modal>
    </div>
  );
}
