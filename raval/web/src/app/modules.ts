import type { ReactNode } from "react";
import type { RouteObject } from "react-router";
import { isWeb } from "./edition";

/** Menu groups (the side menu shows only these four). */
export type NavGroup = "work" | "design" | "insights" | "admin";

export const NAV_GROUPS: { key: NavGroup; label: string }[] = [
  { key: "work", label: "کار من" },
  { key: "design", label: "طراحی" },
  { key: "insights", label: "هوش و گزارش" },
  { key: "admin", label: "مدیریت" },
];

export interface NavItem {
  key: string;
  label: string;
  path: string;
  group: NavGroup;
  icon?: ReactNode;
  order?: number;
  /** global permission code needed to see the item (see /api/permission-levels/catalog) */
  permission?: string;
  /** any of these global permission codes */
  anyPermission?: string[];
  /** in the menu of this edition only (edition.ts); absent: of both */
  edition?: "server" | "web";
}

export interface Workspace {
  id: string;
  securableId: string;
  key: string;
  name: string;
  description?: string;
  icon?: string;
  color?: string;
  createdAt?: string;
  /** Set while the workspace is archived: read-only (the server refuses writes into it) until it is restored. */
  archivedAt?: string | null;
  permissions: string[];
}

/** A tab on the workspace page (forms, processes, libraries, reports …). */
export interface WorkspaceTab {
  key: string;
  label: string;
  order?: number;
  render: (ws: Workspace) => ReactNode;
}

export interface HomeWidget {
  key: string;
  order?: number;
  /** grid span out of 24 */
  span?: number;
  render: () => ReactNode;
}

/** A panel under a record's page (automation runs and buttons …); it renders nothing when it has nothing to show. */
export interface RecordPanel {
  key: string;
  order?: number;
  render: (record: { formId: string; recordId: string }) => ReactNode;
}

/**
 * A feature module of the web app. Every file src/modules/<name>/index.tsx default-exports one; they are
 * discovered with import.meta.glob, so adding a module never edits a shared file.
 */
export interface RavalModule {
  id: string;
  nav?: NavItem[];
  /** routes inside the signed-in shell (paths relative to "/") */
  routes?: RouteObject[];
  /** pages for anyone, signed in or not, outside the shell (absolute paths): a printed record's verification */
  publicRoutes?: RouteObject[];
  workspaceTabs?: WorkspaceTab[];
  homeWidgets?: HomeWidget[];
  recordPanels?: RecordPanel[];
}

const found = import.meta.glob<{ default: RavalModule }>("../modules/*/index.tsx", { eager: true });

export const modules: RavalModule[] = Object.values(found)
  .map((m) => m.default)
  .filter(Boolean);

export const allNav = (): NavItem[] =>
  modules.flatMap((m) => m.nav ?? []).filter((n) => !n.edition || (n.edition === "web") === isWeb()).sort((a, b) => (a.order ?? 100) - (b.order ?? 100));
export const allRoutes = (): RouteObject[] => modules.flatMap((m) => m.routes ?? []);
export const allPublicRoutes = (): RouteObject[] => modules.flatMap((m) => m.publicRoutes ?? []);
export const allWorkspaceTabs = (): WorkspaceTab[] =>
  modules.flatMap((m) => m.workspaceTabs ?? []).sort((a, b) => (a.order ?? 100) - (b.order ?? 100));
export const allHomeWidgets = (): HomeWidget[] =>
  modules.flatMap((m) => m.homeWidgets ?? []).sort((a, b) => (a.order ?? 100) - (b.order ?? 100));
export const allRecordPanels = (): RecordPanel[] =>
  modules.flatMap((m) => m.recordPanels ?? []).sort((a, b) => (a.order ?? 100) - (b.order ?? 100));
