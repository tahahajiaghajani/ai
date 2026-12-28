import { useState } from "react";
import { Alert, App, Button, Card, Col, Divider, Empty, Form, Input, Modal, Row, Segmented, Space, Spin, Tabs, Tag, Typography, message } from "antd";
import { AppstoreOutlined, InboxOutlined, PlusOutlined, RollbackOutlined, SettingOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate, useParams } from "react-router";
import type { RavalModule, Workspace } from "@/app/modules";
import { allWorkspaceTabs } from "@/app/modules";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, RequestAccessButton, refusedSecurable } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import { formatJalali } from "@/lib/jalali";

/** The workspaces the person may see: those in use, or (archived) those in the archive. */
export function useWorkspaces(archived = false) {
  return useQuery({
    queryKey: archived ? ["workspaces", "archived"] : ["workspaces"],
    queryFn: () => api.get<Workspace[]>("/workspaces", archived ? { archived: true } : undefined),
  });
}

export function WorkspaceList() {
  const { can } = useAuth();
  const nav = useNavigate();
  const qc = useQueryClient();
  const [shown, setShown] = useState<"active" | "archived">("active");
  const ws = useWorkspaces(shown === "archived");
  const [open, setOpen] = useState(false);
  const create = async (v: any) => {
    try {
      const r = await api.post<{ id: string }>("/workspaces", v);
      setOpen(false);
      await qc.invalidateQueries({ queryKey: ["workspaces"] });
      nav(`/workspaces/${r.id}`);
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <div className="page">
      <PageHeader title="فضاهای کاری" actions={can("create_workspaces") && <Button type="primary" icon={<PlusOutlined />} onClick={() => setOpen(true)}>فضای کاری جدید</Button>} />
      <Segmented style={{ marginBottom: 16 }} value={shown} onChange={(v) => setShown(v as "active" | "archived")}
        options={[{ value: "active", label: "در جریان" }, { value: "archived", label: "بایگانی‌شده" }]} />
      {ws.isLoading ? <Spin /> : (ws.data ?? []).length === 0 ? <Empty description={shown === "archived" ? "فضای کاری بایگانی‌شده‌ای نیست" : undefined} /> : (
        <Row gutter={[16, 16]}>
          {ws.data!.map((w) => (
            <Col key={w.id} xs={24} sm={12} lg={8}>
              <Card hoverable onClick={() => nav(`/workspaces/${w.id}`)}>
                <Card.Meta
                  title={<Space>{w.name}{w.archivedAt && <Tag icon={<InboxOutlined />}>بایگانی‌شده</Tag>}</Space>}
                  description={w.description ?? <span className="muted ltr">{w.key}</span>}
                />
              </Card>
            </Col>
          ))}
        </Row>
      )}
      <Modal title="فضای کاری جدید" open={open} onCancel={() => setOpen(false)} footer={null} destroyOnHidden>
        <Form layout="vertical" onFinish={create}>
          <Form.Item name="name" label="نام" rules={[{ required: true }]}><Input /></Form.Item>
          <Form.Item name="key" label="کلید لاتین" rules={[{ required: true, pattern: /^[a-z][a-z0-9_-]{1,40}$/, message: "حروف کوچک لاتین، عدد، - و _" }]}><Input className="ltr" /></Form.Item>
          <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
          <Button type="primary" htmlType="submit" block>ساخت</Button>
        </Form>
      </Modal>
    </div>
  );
}

/**
 * «تنظیمات» of a workspace (manage_workspace): its name and description, and archiving or restoring it. The key stays as
 * it is (addresses, exports and imports name it). An archived workspace is frozen until it is restored: the server
 * refuses every write into its forms, records and processes, its processes start no case and its rules run nothing.
 */
export function WorkspaceSettings({ ws, open, onClose }: { ws: Workspace; open: boolean; onClose: () => void }) {
  const qc = useQueryClient();
  const { modal } = App.useApp();
  const [form] = Form.useForm();
  const [saving, setSaving] = useState(false);
  const archived = !!ws.archivedAt;
  const refresh = () => Promise.all([qc.invalidateQueries({ queryKey: ["workspace", ws.id] }), qc.invalidateQueries({ queryKey: ["workspaces"] })]);

  const save = async (v: { name: string; description?: string }) => {
    setSaving(true);
    try {
      await api.put(`/workspaces/${ws.id}`, { key: ws.key, name: v.name, description: v.description || null, icon: ws.icon ?? null, color: ws.color ?? null });
      await refresh();
      message.success("تنظیمات فضای کاری ذخیره شد.");
      onClose();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };

  const archiveOrRestore = () =>
    modal.confirm({
      title: archived ? `بازگردانی «${ws.name}»` : `بایگانی «${ws.name}»`,
      content: archived
        ? "فضای کاری به فهرست‌ها برمی‌گردد و دوباره می‌توان در آن رکورد ثبت کرد، پرونده آغاز کرد و قاعده‌های آن دوباره اجرا می‌شوند."
        : "فضای کاری از فهرست‌ها کنار می‌رود و فقط‌خواندنی می‌شود: رکوردی در آن ثبت یا ویرایش نمی‌شود، فرایندهای آن پرونده‌ای آغاز نمی‌کنند و قاعده‌های آن اجرا نمی‌شوند تا آن را بازگردانید. تا پرونده‌ای از فرایندهای آن در جریان باشد، بایگانی نمی‌شود.",
      okText: archived ? "بازگردانی" : "بایگانی",
      cancelText: "انصراف",
      okButtonProps: archived ? undefined : { danger: true },
      onOk: async () => {
        try {
          await api.post(`/workspaces/${ws.id}/archive`, undefined, archived ? { restore: true } : undefined);
          await refresh();
          message.success(archived ? "فضای کاری بازگردانده شد." : "فضای کاری بایگانی شد.");
          onClose();
        } catch (e) {
          message.error(errorMessage(e));
        }
      },
    });

  return (
    <Modal title={`تنظیمات «${ws.name}»`} open={open} onCancel={onClose} onOk={() => form.submit()} okText="ذخیره" cancelText="انصراف"
      confirmLoading={saving} okButtonProps={{ disabled: archived }} destroyOnHidden>
      <Form form={form} layout="vertical" onFinish={save} disabled={archived}
        initialValues={{ name: ws.name, description: ws.description ?? "", key: ws.key }}>
        <Form.Item name="name" label="نام" rules={[{ required: true, whitespace: true, message: "نام فضای کاری لازم است." }]}><Input /></Form.Item>
        <Form.Item name="description" label="توضیح"><Input.TextArea rows={3} /></Form.Item>
        <Form.Item name="key" label="کلید لاتین"><Input className="ltr" disabled /></Form.Item>
      </Form>
      <Divider />
      <Space orientation="vertical" style={{ width: "100%" }}>
        {archived && <Typography.Text type="secondary">بایگانی‌شده در {formatJalali(ws.archivedAt, true)}؛ برای تغییر تنظیمات نخست آن را بازگردانید.</Typography.Text>}
        <Button danger={!archived} icon={archived ? <RollbackOutlined /> : <InboxOutlined />} onClick={archiveOrRestore}>
          {archived ? "بازگردانی از بایگانی" : "بایگانی فضای کاری"}
        </Button>
      </Space>
    </Modal>
  );
}

export function WorkspacePage() {
  const { id } = useParams();
  const [perm, setPerm] = useState(false);
  const [settings, setSettings] = useState(false);
  const ws = useQuery({ queryKey: ["workspace", id], queryFn: () => api.get<Workspace>(`/workspaces/${id}`) });
  if (ws.isLoading) return <div className="page"><Spin /></div>;
  if (!ws.data) return <div className="page">{refusedSecurable(ws.error) ? <AccessDenied error={ws.error} /> : <Typography.Text type="danger">{errorMessage(ws.error)}</Typography.Text>}</div>;
  const w = ws.data;
  const tabs = allWorkspaceTabs();
  const canPerm = w.permissions.includes("manage_permissions");
  const canManage = w.permissions.includes("manage_workspace");
  return (
    <div className="page">
      <PageHeader title={w.name} subtitle={w.description}
        actions={<>
          {canManage && <Button icon={<SettingOutlined />} onClick={() => setSettings(true)}>تنظیمات</Button>}
          {canPerm ? <PermissionsButton item="workspace" onClick={() => setPerm(true)} /> : <RequestAccessButton securableId={w.securableId} />}
        </>} />
      {w.archivedAt && (
        <Alert type="warning" showIcon icon={<InboxOutlined />} style={{ marginBottom: 16 }}
          title={`این فضای کاری در ${formatJalali(w.archivedAt)} بایگانی شده است و فقط‌خواندنی است؛ تا بازگردانی آن، چیزی در آن ثبت یا تغییر داده نمی‌شود.`} />
      )}
      {tabs.length === 0 ? <Empty description="هنوز ماژولی برای این فضا فعال نیست" /> : (
        <Tabs items={tabs.map((t) => ({ key: t.key, label: t.label, children: t.render(w) }))} destroyOnHidden />
      )}
      {canManage && <WorkspaceSettings ws={w} open={settings} onClose={() => setSettings(false)} />}
      <PermissionsPanel securableId={w.securableId} open={perm} onClose={() => setPerm(false)} title={`دسترسی‌های «${w.name}»`} />
    </div>
  );
}

export default {
  id: "workspaces",
  nav: [{ key: "workspaces", label: "فضاهای کاری", path: "/workspaces", group: "work", icon: <AppstoreOutlined />, order: 50 }],
  routes: [
    { path: "workspaces", element: <WorkspaceList /> },
    { path: "workspaces/:id", element: <WorkspacePage /> },
  ],
} satisfies RavalModule;
