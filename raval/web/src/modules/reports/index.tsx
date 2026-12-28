import { useState } from "react";
import { Button, Divider, Space, Typography } from "antd";
import { BarChartOutlined, DashboardOutlined, PlusOutlined } from "@ant-design/icons";
import { useNavigate } from "react-router";
import type { RavalModule, Workspace } from "@/app/modules";
import { DashboardList, DashboardPage } from "./Dashboards";
import { ReportPage } from "./ReportPage";
import { ReportsPage, SavedReports } from "./ReportsPage";
import "./reports.css";

function WorkspaceReports({ ws }: { ws: Workspace }) {
  const nav = useNavigate();
  const canManage = ws.permissions.includes("manage_reports");
  const [, setTick] = useState(0);
  return (
    <div>
      <Space style={{ marginBottom: 8 }}>
        <Typography.Title level={5} style={{ margin: 0 }}>گزارش‌ها</Typography.Title>
        {canManage && <Button size="small" icon={<PlusOutlined />} onClick={() => { nav("/reports"); setTick((t) => t + 1); }}>گزارش تازه</Button>}
      </Space>
      <SavedReports workspaceId={ws.id} compact />
      <Divider />
      <Typography.Title level={5}>داشبوردها</Typography.Title>
      <DashboardList workspaceId={ws.id} compact />
    </div>
  );
}

export default {
  id: "reports",
  nav: [
    { key: "reports", label: "گزارش‌ساز هوشمند", path: "/reports", group: "insights", icon: <BarChartOutlined />, order: 10 },
    { key: "dashboards", label: "داشبوردها", path: "/dashboards", group: "insights", icon: <DashboardOutlined />, order: 12 },
  ],
  routes: [
    { path: "reports", element: <ReportsPage /> },
    { path: "reports/:id", element: <ReportPage /> },
    { path: "dashboards", element: <DashboardList /> },
    { path: "dashboards/:id", element: <DashboardPage /> },
  ],
  workspaceTabs: [{ key: "reports", label: "گزارش‌ها", order: 40, render: (ws) => <WorkspaceReports ws={ws} /> }],
} satisfies RavalModule;
