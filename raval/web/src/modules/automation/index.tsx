import { lazy, Suspense, type ReactNode } from "react";
import { Spin } from "antd";
import type { RavalModule } from "@/app/modules";
import { RecordAutomationPanel } from "./RecordAutomationPanel";
import { WorkspaceAutomation } from "./WorkspaceAutomation";

// the builder (condition builder, editors, dry run) loads on demand
const RuleBuilderPage = lazy(() => import("./RuleBuilder").then((m) => ({ default: m.RuleBuilderPage })));

const Lazy = ({ children }: { children: ReactNode }) => <Suspense fallback={<div className="page"><Spin /></div>}>{children}</Suspense>;

export { RecordAutomationPanel };

/**
 * Automation rules («اتوماسیون», docs/spec/WORK.md §C): the workspace tab (rules + run log), the rule builder and, on
 * the record page, the manual buttons the person may press and the runs that touched the record.
 */
export default {
  id: "automation",
  routes: [
    { path: "automation/rules/new", element: <Lazy><RuleBuilderPage /></Lazy> },
    { path: "automation/rules/:id", element: <Lazy><RuleBuilderPage /></Lazy> },
  ],
  workspaceTabs: [{ key: "automation", label: "اتوماسیون", order: 60, render: (ws) => <WorkspaceAutomation ws={ws} /> }],
  recordPanels: [{ key: "automation", order: 60, render: ({ recordId }) => <RecordAutomationPanel key={recordId} recordId={recordId} style={{ marginTop: 16 }} /> }],
} satisfies RavalModule;
