import { lazy, Suspense, type ReactNode } from "react";
import { Spin } from "antd";
import { FormOutlined } from "@ant-design/icons";
import type { RavalModule } from "@/app/modules";
import { MyForms, MyFormsWidget, WorkspaceForms } from "./MyForms";
import { FillPage } from "./FillPage";

// the designer (drag & drop), the list and record pages load on demand
const DesignerPage = lazy(() => import("./designer/Designer").then((m) => ({ default: m.DesignerPage })));
const RecordsPage = lazy(() => import("./RecordsPage").then((m) => ({ default: m.RecordsPage })));
const RecordPage = lazy(() => import("./RecordPage").then((m) => ({ default: m.RecordPage })));
const PrintPage = lazy(() => import("./PrintPage").then((m) => ({ default: m.PrintPage })));

const Lazy = ({ children }: { children: ReactNode }) => <Suspense fallback={<div className="page"><Spin /></div>}>{children}</Suspense>;

/** Forms & lists: «فرم‌های من», fill pages, records, the designer and the workspace tab «فرم‌ها و فهرست‌ها». */
export default {
  id: "forms",
  nav: [{ key: "my-forms", label: "فرم‌های من", path: "/forms", group: "work", icon: <FormOutlined />, order: 20 }],
  routes: [
    { path: "forms", element: <MyForms /> },
    { path: "forms/:key/new", element: <FillPage /> },
    { path: "forms/:id/design", element: <Lazy><DesignerPage /></Lazy> },
    { path: "forms/:id/records", element: <Lazy><RecordsPage /></Lazy> },
    { path: "forms/:id/records/:rid", element: <Lazy><RecordPage /></Lazy> },
    { path: "forms/:id/records/:rid/print", element: <Lazy><PrintPage /></Lazy> },
  ],
  workspaceTabs: [{ key: "forms", label: "فرم‌ها و فهرست‌ها", order: 10, render: (ws) => <WorkspaceForms ws={ws} /> }],
  homeWidgets: [{ key: "my-forms", order: 20, span: 12, render: () => <MyFormsWidget /> }],
} satisfies RavalModule;
