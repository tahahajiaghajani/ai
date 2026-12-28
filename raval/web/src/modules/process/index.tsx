// The process module: kartable, cases, process designer, start pages, decision tables, service connections (discovered by app/modules.ts).
import { ApartmentOutlined, ApiOutlined, FolderOpenOutlined, InboxOutlined, TableOutlined } from "@ant-design/icons";
import type { RavalModule } from "@/app/modules";
import { KartablePage } from "./KartablePage";
import { TaskPage } from "./TaskPage";
import { CasesPage } from "./CasesPage";
import { IncidentsPage } from "./IncidentsPage";
import { InstancePage } from "./InstancePage";
import { CasePrintPage } from "./CasePrintPage";
import { MinutesPage } from "./MinutesPage";
import { ProcessList, ProcessPage } from "./ProcessesPage";
import { StartPage } from "./StartPage";
import { DesignerPage } from "./designer/DesignerPage";
import { SimpleDesigner } from "./designer/SimpleDesigner";
import { DecisionEditor, DecisionsPage } from "./DecisionsPage";
import { ConnectionsPage } from "./ConnectionsPage";
import { MyTasksWidget } from "./HomeWidget";
import { ComposePage } from "./composer/ComposePage";
import { CompositionPage } from "./composer/CompositionPage";

export default {
  id: "process",
  nav: [
    { key: "kartable", label: "کارتابل", path: "/kartable", group: "work", icon: <InboxOutlined />, order: 10 },
    { key: "cases", label: "پرونده‌ها", path: "/cases", group: "work", icon: <FolderOpenOutlined />, order: 20 },
    { key: "processes", label: "فرایندها", path: "/processes", group: "design", icon: <ApartmentOutlined />, order: 20 },
    { key: "decisions", label: "جدول‌های تصمیم", path: "/decisions", group: "design", icon: <TableOutlined />, order: 30 },
    { key: "process-connections", label: "اتصال‌های سرویس", path: "/process-connections", group: "design", icon: <ApiOutlined />, order: 40, permission: "integrations" },
  ],
  routes: [
    { path: "kartable", element: <KartablePage /> },
    { path: "tasks/:id", element: <TaskPage /> },
    { path: "cases", element: <CasesPage /> },
    { path: "cases/incidents", element: <IncidentsPage /> },
    { path: "instances/:id", element: <InstancePage /> },
    { path: "instances/:id/print", element: <CasePrintPage /> },
    { path: "instances/:id/minutes/:mid", element: <MinutesPage /> },
    { path: "processes", element: <ProcessList /> },
    { path: "processes/compose", element: <ComposePage /> },
    { path: "processes/compose/:id", element: <CompositionPage /> },
    { path: "processes/:id", element: <ProcessPage /> },
    { path: "processes/:id/design", element: <DesignerPage /> },
    { path: "processes/:id/simple", element: <SimpleDesigner /> },
    { path: "processes/:id/start", element: <StartPage /> },
    { path: "decisions", element: <DecisionsPage /> },
    { path: "decisions/:id", element: <DecisionEditor /> },
    { path: "process-connections", element: <ConnectionsPage /> },
  ],
  workspaceTabs: [
    { key: "processes", label: "فرایندها", order: 20, render: (ws) => <ProcessList workspace={ws} /> },
    { key: "decisions", label: "جدول‌های تصمیم", order: 25, render: (ws) => <DecisionsPage workspace={ws} /> },
  ],
  homeWidgets: [{ key: "my-tasks", order: 10, span: 12, render: () => <MyTasksWidget /> }],
} satisfies RavalModule;
