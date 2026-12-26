import { Card, Col, Empty, List, Row, Typography } from "antd";
import { CheckSquareOutlined, HomeOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useNavigate } from "react-router";
import type { RavalModule, Workspace } from "@/app/modules";
import { allHomeWidgets } from "@/app/modules";
import { api } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { MyWorkPage } from "./MyWorkPage";
import { MyWorkWidget } from "./MyWorkWidget";

function Home() {
  const { me } = useAuth();
  const nav = useNavigate();
  const ws = useQuery({ queryKey: ["workspaces"], queryFn: () => api.get<Workspace[]>("/workspaces") });
  const widgets = allHomeWidgets();
  return (
    <div className="page">
      <PageHeader title={`سلام ${me.user.displayName}`} subtitle={me.user.orgUnitName ?? me.org.name} />
      {/* a widget with nothing to show (the «شروع سریع» of an administrator, empty for everyone else) leaves no gap:
          global.css hides its empty column */}
      <Row gutter={[16, 16]} className="home-widgets">
        {widgets.map((w) => (
          <Col key={w.key} xs={24} lg={w.span ?? 12}>
            {w.render()}
          </Col>
        ))}
        <Col xs={24} lg={12}>
          <Card title="فضاهای کاری" size="small">
            <List
              dataSource={ws.data ?? []}
              locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="فضای کاری در دسترس نیست" /> }}
              renderItem={(w) => (
                <List.Item style={{ cursor: "pointer" }} onClick={() => nav(`/workspaces/${w.id}`)}>
                  <List.Item.Meta title={w.name} description={w.description} />
                </List.Item>
              )}
            />
          </Card>
        </Col>
      </Row>
      <Typography.Paragraph type="secondary" style={{ marginTop: 24, fontSize: 12 }}>
        {me.app.name} · <span className="ltr">{me.app.version}</span>
      </Typography.Paragraph>
    </div>
  );
}

export default {
  id: "home",
  nav: [
    { key: "home", label: "خانه", path: "/", group: "work", icon: <HomeOutlined />, order: 0 },
    { key: "my-work", label: "کارهای من", path: "/my-work", group: "work", icon: <CheckSquareOutlined />, order: 15 },
  ],
  routes: [{ index: true, element: <Home /> }, { path: "my-work", element: <MyWorkPage /> }],
  homeWidgets: [{ key: "my-work", order: 15, span: 12, render: () => <MyWorkWidget /> }],
} satisfies RavalModule;
