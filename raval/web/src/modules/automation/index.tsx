import { lazy, Suspense, type ReactNode } from "react";
import { Spin } from "antd";
import type { RavalModule } from "@/app/modules";
import { WorkspaceAutomation } from "./WorkspaceAutomation";

// the builder (condition builder, editors, dry run) loads on demand
const RuleBuilderPage = lazy(() => import("./RuleBuilder").then((m) => ({ default: m.RuleBuilderPage })));

const Lazy = ({ children }: { children: ReactNode }) => <Suspense fallback={<div className="page"><Spin /></div>}>{children}</Suspense>;

/** For the record page (forms/RecordPage.tsx places it): manual buttons and the runs that touched the record. */
export { RecordAutomationPanel } from "./RecordAutomationPanel";

/** Automation rules («اتوماسیون», docs/spec/WORK.md §C): the workspace tab (rules + run log) and the rule builder. */
export default {
  id: "automation",
  routes: [
    { path: "automation/rules/new", element: <Lazy><RuleBuilderPage /></Lazy> },
    { path: "automation/rules/:id", element: <Lazy><RuleBuilderPage /></Lazy> },
  ],
  workspaceTabs: [{ key: "automation", label: "اتوماسیون", order: 60, render: (ws) => <WorkspaceAutomation ws={ws} /> }],
} satisfies RavalModule;
