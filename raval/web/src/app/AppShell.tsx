import { useMemo, useState } from "react";
import { Outlet, useLocation, useNavigate } from "react-router";
import { Badge, Button, Drawer, Dropdown, Grid, Layout, List, Menu, Typography, theme } from "antd";
import { BellOutlined, LogoutOutlined, MenuOutlined, UserOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { allNav, NAV_GROUPS } from "./modules";
import { useAuth } from "./auth";
import { api } from "./api";
import { useLiveEvent } from "./live";
import { GlobalSearch } from "./GlobalSearch";
import { DemoBanner } from "./demo/DemoBanner";
import { DemoSwitcher } from "./demo/DemoSwitcher";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { SectionIcon } from "@/components/PageHeader";
import { PersonAvatar } from "@/components/PersonAvatar";

const { Sider, Header, Content } = Layout;

/**
 * Signed-in frame: side menu (four groups, dark indigo: theme.ts and brand.css), header with the search box, notifications
 * and the person's menu, page outlet (its PageHeader shows the icon of the section it belongs to).
 */
export function AppShell() {
  const { me, can, canAny, logout } = useAuth();
  const { token } = theme.useToken();
  const nav = useNavigate();
  const loc = useLocation();
  const [collapsed, setCollapsed] = useState(false);
  const [notifOpen, setNotifOpen] = useState(false);
  // a phone's header keeps the buttons and the search box only: the organisation, the person's name and «تغییر کاربر»
  // would push them off the screen (their names stay in tooltips and for screen readers)
  const narrow = Grid.useBreakpoint().md === false;
  const qc = useQueryClient();

  const notifications = useQuery({
    queryKey: ["notifications"],
    queryFn: () => api.get<{ items: any[]; unread: number }>("/notifications", { limit: 30 }),
    refetchInterval: 120_000,
  });
  useLiveEvent("notifications.changed", () => qc.invalidateQueries({ queryKey: ["notifications"] }));

  const items = useMemo(() => {
    const visible = allNav().filter((n) => (!n.permission || can(n.permission)) && (!n.anyPermission || canAny(n.anyPermission)));
    return NAV_GROUPS.map((g) => ({
      type: "group" as const,
      key: g.key,
      label: g.label,
      children: visible.filter((n) => n.group === g.key).map((n) => ({ key: n.path, icon: n.icon, label: n.label })),
    })).filter((g) => g.children.length > 0);
  }, [can, canAny]);

  const selected = useMemo(() => {
    const paths = allNav().map((n) => n.path).filter((p) => p === "/" ? loc.pathname === "/" : loc.pathname.startsWith(p));
    return paths.sort((a, b) => b.length - a.length).slice(0, 1);
  }, [loc.pathname]);
  const sectionIcon = useMemo(() => allNav().find((n) => n.path === selected[0])?.icon ?? null, [selected]);

  return (
    <Layout className="raval-shell" style={{ minHeight: "100vh" }}>
      <Sider width={232} collapsible collapsed={collapsed} onCollapse={setCollapsed} theme="dark" breakpoint="lg" trigger={null} className="no-print raval-sider"
        style={{ overflow: "auto", height: "100vh", position: "sticky", top: 0 }}>
        <div className="raval-brand" onClick={() => nav("/")}>
          <span className="raval-logo" aria-hidden>{me.app.name.slice(0, 1)}</span>
          {!collapsed && <span>{me.app.name}</span>}
        </div>
        <Menu theme="dark" mode="inline" items={items} selectedKeys={selected} onClick={(e) => nav(e.key)} style={{ borderInlineEnd: 0 }} />
      </Sider>
      <Layout>
        <DemoBanner />
        <Header className="no-print" style={{ background: token.colorBgContainer, paddingInline: narrow ? 12 : 16, display: "flex", alignItems: "center", gap: narrow ? 8 : 12, borderBottom: `1px solid ${token.colorBorderSecondary}` }}>
          <Button type="text" icon={<MenuOutlined />} aria-label="منو" onClick={() => setCollapsed(!collapsed)} />
          {!narrow && <Typography.Text type="secondary" style={{ whiteSpace: "nowrap" }}>{me.org.name}</Typography.Text>}
          <GlobalSearch compact={narrow} />
          {!narrow && <div style={{ flex: 1 }} />}
          <DemoSwitcher compact={narrow} />
          <Badge count={notifications.data?.unread ? (notifications.data.unread > 99 ? `${faNum(99)}+` : faNum(notifications.data.unread)) : 0} size="small">
            <Button type="text" icon={<BellOutlined />} aria-label="اعلان‌ها" onClick={() => setNotifOpen(true)} />
          </Badge>
          {/* a button that opens on a click: reached with the keyboard, too */}
          <Dropdown
            trigger={["click"]}
            menu={{
              items: [
                { key: "profile", icon: <UserOutlined />, label: "حساب من", onClick: () => nav("/me") },
                { type: "divider" },
                { key: "logout", icon: <LogoutOutlined />, label: "خروج", onClick: () => logout() },
              ],
            }}
          >
            <Button type="text" className="raval-account" aria-label={narrow ? me.user.displayName : undefined}
              style={{ display: "inline-flex", alignItems: "center", gap: 8, paddingInline: narrow ? 4 : 8 }}>
              <PersonAvatar name={me.user.displayName} tooltip />
              {!narrow && me.user.displayName}
            </Button>
          </Dropdown>
        </Header>
        <Content>
          <SectionIcon.Provider value={sectionIcon}>
            <Outlet />
          </SectionIcon.Provider>
        </Content>
      </Layout>
      <Drawer title="اعلان‌ها" open={notifOpen} onClose={() => setNotifOpen(false)} size="default" placement="left"
        extra={<Button size="small" onClick={async () => { await api.post("/notifications/read-all"); qc.invalidateQueries({ queryKey: ["notifications"] }); }}>خواندن همه</Button>}>
        <List
          dataSource={notifications.data?.items ?? []}
          locale={{ emptyText: "اعلانی نیست" }}
          renderItem={(n: any) => (
            <List.Item
              style={{ cursor: n.link ? "pointer" : undefined, opacity: n.readAt ? 0.6 : 1 }}
              onClick={async () => {
                if (!n.readAt) await api.post(`/notifications/${n.id}/read`);
                qc.invalidateQueries({ queryKey: ["notifications"] });
                if (n.link) {
                  setNotifOpen(false);
                  nav(n.link);
                }
              }}
            >
              <List.Item.Meta title={n.title} description={<>{n.body && <div>{n.body}</div>}<span className="muted">{formatJalali(n.createdAt, true)}</span></>} />
            </List.Item>
          )}
        />
      </Drawer>
    </Layout>
  );
}
