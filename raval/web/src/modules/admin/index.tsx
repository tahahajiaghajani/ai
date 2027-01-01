import { lazy, Suspense, type ComponentType, type LazyExoticComponent } from "react";
import { Spin } from "antd";
import {
  ApartmentOutlined, ApiOutlined, AuditOutlined, BellOutlined, CalendarOutlined, CloudServerOutlined, CloudUploadOutlined, DashboardOutlined, LockOutlined,
  QuestionCircleOutlined, SafetyCertificateOutlined, StarOutlined, TeamOutlined, ThunderboltOutlined, UnorderedListOutlined, UserOutlined, UserSwitchOutlined,
} from "@ant-design/icons";
import type { RavalModule } from "@/app/modules";
import { ADMIN_CODES, Guard } from "./shared";
import { QuickStart } from "./QuickStart";

const pages = {
  home: lazy(() => import("./pages/AdminHome")),
  users: lazy(() => import("./pages/Users")),
  groups: lazy(() => import("./pages/Groups")),
  org: lazy(() => import("./pages/OrgChart")),
  skills: lazy(() => import("./pages/Skills")),
  access: lazy(() => import("./pages/Access")),
  security: lazy(() => import("./pages/Security")),
  notifications: lazy(() => import("./pages/Notifications")),
  calendar: lazy(() => import("./pages/Calendar")),
  integrations: lazy(() => import("./pages/Integrations")),
  ops: lazy(() => import("./pages/Operations")),
  queue: lazy(() => import("./pages/Queue")),
  resources: lazy(() => import("./pages/Resources")),
  audit: lazy(() => import("./pages/Audit")),
  help: lazy(() => import("./pages/Help")),
  guide: lazy(() => import("./pages/SetupGuide")),
  mine: lazy(() => import("./pages/MyAccess")),
  request: lazy(() => import("./pages/RequestAccess")),
};

function page(C: LazyExoticComponent<ComponentType>, any?: string[]) {
  const body = (
    <Suspense fallback={<div className="page"><Spin /></div>}>
      <C />
    </Suspense>
  );
  return any ? <Guard any={any}>{body}</Guard> : body;
}

const P = {
  users: ["manage_users", "reset_passwords"],
  groups: ["manage_groups"],
  org: ["manage_org"],
  skills: ["manage_org", "manage_users"],
  access: ["manage_security", "audit_log"],
  security: ["manage_security", "manage_users", "integrations"],
  notifications: ["manage_system"],
  calendar: ["manage_system"],
  integrations: ["integrations"],
  ops: ["health", "backups", "retention", "manage_system"],
  queue: ["manage_queue"],
  resources: ["health"],
  audit: ["audit_log"],
};

/** Identity, access, notifications and operations administration («مدیریت»), plus the person's own access page. */
export default {
  id: "admin",
  nav: [
    { key: "admin-home", label: "پیشخوان مدیریت", path: "/admin", group: "admin", icon: <DashboardOutlined />, order: 1, anyPermission: ADMIN_CODES },
    { key: "admin-users", label: "کاربران", path: "/admin/users", group: "admin", icon: <UserOutlined />, order: 10, anyPermission: P.users },
    { key: "admin-groups", label: "گروه‌ها", path: "/admin/groups", group: "admin", icon: <TeamOutlined />, order: 11, anyPermission: P.groups },
    { key: "admin-org", label: "چارت سازمانی و سمت‌ها", path: "/admin/org", group: "admin", icon: <ApartmentOutlined />, order: 12, anyPermission: P.org },
    { key: "admin-skills", label: "مهارت‌ها و ظرفیت", path: "/admin/skills", group: "admin", icon: <StarOutlined />, order: 12.5, anyPermission: P.skills },
    { key: "admin-access", label: "دسترسی‌ها", path: "/admin/access", group: "admin", icon: <SafetyCertificateOutlined />, order: 13, anyPermission: P.access },
    { key: "admin-security", label: "امنیت و ورود", path: "/admin/security", group: "admin", icon: <LockOutlined />, order: 14, anyPermission: P.security },
    { key: "admin-notifications", label: "اعلان‌ها", path: "/admin/notifications", group: "admin", icon: <BellOutlined />, order: 20, anyPermission: P.notifications },
    { key: "admin-calendar", label: "تقویم کاری", path: "/admin/calendar", group: "admin", icon: <CalendarOutlined />, order: 21, anyPermission: P.calendar },
    { key: "admin-integrations", label: "یکپارچه‌سازی", path: "/admin/integrations", group: "admin", icon: <ApiOutlined />, order: 22, anyPermission: P.integrations },
    { key: "admin-ops", label: "عملیات و پشتیبان", path: "/admin/ops", group: "admin", icon: <CloudServerOutlined />, order: 30, anyPermission: P.ops },
    { key: "admin-queue", label: "صف کارها", path: "/admin/queue", group: "admin", icon: <UnorderedListOutlined />, order: 31, anyPermission: P.queue },
    { key: "admin-resources", label: "پایش منابع", path: "/admin/resources", group: "admin", icon: <ThunderboltOutlined />, order: 32, anyPermission: P.resources },
    { key: "admin-audit", label: "رویدادنگار", path: "/admin/audit", group: "admin", icon: <AuditOutlined />, order: 40, anyPermission: P.audit },
    { key: "admin-help", label: "راهنما", path: "/admin/help", group: "admin", icon: <QuestionCircleOutlined />, order: 90, anyPermission: ADMIN_CODES },
    { key: "admin-setup-guide", label: "راهنمای نسخهٔ وب", path: "/admin/setup-guide", group: "admin", icon: <CloudUploadOutlined />, order: 91, anyPermission: ADMIN_CODES, edition: "web" },
    { key: "my-access", label: "دسترسی و جانشینی", path: "/my-access", group: "work", icon: <UserSwitchOutlined />, order: 80 },
  ],
  routes: [
    { path: "admin", element: page(pages.home, ADMIN_CODES) },
    { path: "admin/users", element: page(pages.users, P.users) },
    { path: "admin/groups", element: page(pages.groups, P.groups) },
    { path: "admin/org", element: page(pages.org, P.org) },
    { path: "admin/skills", element: page(pages.skills, P.skills) },
    { path: "admin/access", element: page(pages.access, P.access) },
    { path: "admin/security", element: page(pages.security, P.security) },
    { path: "admin/notifications", element: page(pages.notifications, P.notifications) },
    { path: "admin/calendar", element: page(pages.calendar, P.calendar) },
    { path: "admin/integrations", element: page(pages.integrations, P.integrations) },
    { path: "admin/ops", element: page(pages.ops, P.ops) },
    { path: "admin/queue", element: page(pages.queue, P.queue) },
    { path: "admin/resources", element: page(pages.resources, P.resources) },
    { path: "admin/audit", element: page(pages.audit, P.audit) },
    { path: "admin/help", element: page(pages.help) },
    { path: "admin/setup-guide", element: page(pages.guide, ADMIN_CODES) },
    { path: "my-access", element: page(pages.mine) },
    { path: "access/request", element: page(pages.request) },
  ],
  // «شروع سریع»: system administrators of a system with nothing of its own yet (it renders nothing for anyone else)
  homeWidgets: [{ key: "quick-start", order: 1, span: 24, render: () => <QuickStart /> }],
} satisfies RavalModule;

