import { useState } from "react";
import { Button, Card, Col, Empty, Form, Input, Modal, Row, Spin, Tabs, Typography, message } from "antd";
import { AppstoreOutlined, LockOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate, useParams } from "react-router";
import type { RavalModule, Workspace } from "@/app/modules";
import { allWorkspaceTabs } from "@/app/modules";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, RequestAccessButton, refusedSecurable } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";

export function useWorkspaces() {
  return useQuery({ queryKey: ["workspaces"], queryFn: () => api.get<Workspace[]>("/workspaces") });
}

function WorkspaceList() {
  const { can } = useAuth();
  const nav = useNavigate();
  const qc = useQueryClient();
  const ws = useWorkspaces();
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
      {ws.isLoading ? <Spin /> : (ws.data ?? []).length === 0 ? <Empty /> : (
        <Row gutter={[16, 16]}>
          {ws.data!.map((w) => (
            <Col key={w.id} xs={24} sm={12} lg={8}>
              <Card hoverable onClick={() => nav(`/workspaces/${w.id}`)}>
                <Card.Meta title={w.name} description={w.description ?? <span className="muted ltr">{w.key}</span>} />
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

function WorkspacePage() {
  const { id } = useParams();
  const [perm, setPerm] = useState(false);
  const ws = useQuery({ queryKey: ["workspace", id], queryFn: () => api.get<Workspace>(`/workspaces/${id}`) });
  if (ws.isLoading) return <div className="page"><Spin /></div>;
  if (!ws.data) return <div className="page">{refusedSecurable(ws.error) ? <AccessDenied error={ws.error} /> : <Typography.Text type="danger">{errorMessage(ws.error)}</Typography.Text>}</div>;
  const w = ws.data;
  const tabs = allWorkspaceTabs();
  const canPerm = w.permissions.includes("manage_permissions");
  return (
    <div className="page">
      <PageHeader title={w.name} subtitle={w.description}
        actions={canPerm ? <Button icon={<LockOutlined />} onClick={() => setPerm(true)}>دسترسی‌ها</Button> : <RequestAccessButton securableId={w.securableId} />} />
      {tabs.length === 0 ? <Empty description="هنوز ماژولی برای این فضا فعال نیست" /> : (
        <Tabs items={tabs.map((t) => ({ key: t.key, label: t.label, children: t.render(w) }))} destroyOnHidden />
      )}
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
