import { NodeIndexOutlined } from "@ant-design/icons";
import type { RavalModule } from "@/app/modules";
import { InsightsWidget } from "./Insights";
import { ProcessAnalysis } from "./ProcessAnalysis";
import "@/modules/reports/reports.css";

export default {
  id: "analytics",
  nav: [{ key: "process-analysis", label: "تحلیل فرایند", path: "/analytics/process", group: "insights", icon: <NodeIndexOutlined />, order: 14 }],
  routes: [{ path: "analytics/process", element: <ProcessAnalysis /> }],
  homeWidgets: [{ key: "insights", order: 30, span: 12, render: () => <InsightsWidget /> }],
} satisfies RavalModule;
