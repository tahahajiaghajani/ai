import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { Outlet, useLocation, useNavigate } from "react-router";
import { Badge, Button, Drawer, Dropdown, Grid, Layout, List, Menu, Typography, theme } from "antd";
import { BellOutlined, CloseOutlined, LogoutOutlined, MenuOutlined, UserOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { allNav, NAV_GROUPS } from "./modules";
import { useAuth } from "./auth";
import { api } from "./api";
import { useLiveEvent } from "./live";
import { GlobalSearch } from "./GlobalSearch";
import { DemoBanner } from "./demo/DemoBanner";
import { DemoSwitcher } from "./demo/DemoSwitcher";
import { BrandMark } from "./Brand";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { SectionIcon } from "@/components/PageHeader";
import { PersonAvatar } from "@/components/PersonAvatar";

const { Sider, Header, Content } = Layout;

/** The phone's menu drawer (the header's button controls it). */
export const MENU_DRAWER_ID = "raval-menu-drawer";

/**
 * Signed-in frame: side menu (four groups, dark indigo: theme.ts and brand.css), header with the search box, notifications
 * and the person's menu, page outlet (its PageHeader shows the icon of the section it belongs to). On a phone (below md)
 * the menu is no rail, which would take a fifth of the screen: it is a drawer from the start side (the right) that the
 * header's button opens — it keeps the focus while open, closes with Escape or when a page is chosen, and gives the focus
 * back to the button.
 */
export function AppShell() {
  const { me, can, canAny, logout } = useAuth();
  const { token } = theme.useToken();
  const nav = useNavigate();
  const loc = useLocation();
  const [collapsed, setCollapsed] = useState(false);
  const [notifOpen, setNotifOpen] = useState(false);
  // a phone's header keeps the buttons and the search box only: the organisation, the person's name and «تغییر کاربر»
  // would push them off the screen (their names stay in tooltips and for screen readers); its menu is a drawer
  const narrow = Grid.useBreakpoint().md === false;
  const [menuOpen, setMenuOpen] = useState(false);
  const menuButton = useRef<HTMLButtonElement>(null);
  // a window widened past a phone's (a tablet turned) has the side menu again: the drawer is gone with it
  useEffect(() => {
    if (!narrow) setMenuOpen(false);
  }, [narrow]);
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

  // a page chosen in the phone's drawer closes it (its close gives the focus back to the header's button)
  const go = (path: string) => {
    setMenuOpen(false);
    nav(path);
  };
  const brand = (named: boolean) => (
    <div className="raval-brand" onClick={() => go("/")}>
      <BrandMark />
      {named ? <span>{me.app.name}</span> : <span className="sr-only">{me.app.name}</span>}
    </div>
  );
  const menu = <Menu theme="dark" mode="inline" items={items} selectedKeys={selected} onClick={(e) => go(e.key)} style={{ borderInlineEnd: 0 }} />;
  // the menu's stop in the drawer is the page it is on (AntD's own focus lands on the drawer's frame, outside the dialog that
  // names it, and the menu's list would leave the arrows to find the page)
  const focusMenu = (menuRoot: HTMLElement) => (menuRoot.querySelector<HTMLElement>(".ant-menu-item-selected") ?? menuRoot).focus();
  const focusCurrentPage = () => {
    const dialog = document.getElementById(MENU_DRAWER_ID);
    const menuRoot = dialog?.querySelector<HTMLElement>(".ant-menu-root");
    if (dialog && menuRoot && !dialog.contains(document.activeElement)) focusMenu(menuRoot);
  };
  // Tab and Shift+Tab go round the drawer's stops (its close button and the menu): AntD's trap only brings back a focus that
  // lands on the page outside it, and the drawer ends the page, so a Tab from its last stop would leave the page
  const keepTab = (e: KeyboardEvent<HTMLDivElement>) => {
    if (e.key !== "Tab" || e.altKey || e.ctrlKey || e.metaKey) return;
    const stops = [...e.currentTarget.querySelectorAll<HTMLElement>("button:not(:disabled), [tabindex='0']")];
    if (stops.length === 0) return;
    const at = stops.findIndex((stop) => stop.contains(document.activeElement));
    const next = at < 0 ? stops[e.shiftKey ? stops.length - 1 : 0] : stops[(at + (e.shiftKey ? stops.length - 1 : 1)) % stops.length];
    e.preventDefault();
    if (next.classList.contains("ant-menu-root")) focusMenu(next);
    else next.focus();
  };

  return (
    <Layout className="raval-shell" style={{ minHeight: "100vh" }}>
      {!narrow && (
        <Sider width={232} collapsible collapsed={collapsed} onCollapse={setCollapsed} theme="dark" breakpoint="lg" trigger={null} className="no-print raval-sider"
          style={{ overflow: "auto", height: "100vh", position: "sticky", top: 0 }}>
          {brand(!collapsed)}
          {menu}
        </Sider>
      )}
      {narrow && (
        // the side menu's look (brand.css: .raval-menu-drawer, and .raval-sider for the selected pill); the focus stays in it
        // while it is open (AntD's trap) and goes back to the header's button when it closes, however it closed
        <Drawer id={MENU_DRAWER_ID} open={menuOpen} onClose={() => setMenuOpen(false)} placement="right" size={272} closable={false}
          aria-label="منوی اصلی" rootClassName="raval-menu-drawer no-print" className="raval-sider" styles={{ body: { padding: 0 } }}
          focusable={{ trap: true, focusTriggerAfterClose: false }}
          afterOpenChange={(open) => {
            if (open) focusCurrentPage();
            else menuButton.current?.focus();
          }}>
          <div onKeyDown={keepTab}>
            <div className="raval-menu-drawer-head">
              {brand(true)}
              <Button type="text" icon={<CloseOutlined />} aria-label="بستن منو" className="raval-menu-close" onClick={() => setMenuOpen(false)} />
            </div>
            {menu}
          </div>
        </Drawer>
      )}
      <Layout>
        <DemoBanner />
        <Header className="no-print" style={{ background: token.colorBgContainer, paddingInline: narrow ? 12 : 16, display: "flex", alignItems: "center", gap: narrow ? 8 : 12, borderBottom: `1px solid ${token.colorBorderSecondary}` }}>
          {narrow ? (
            <Button ref={menuButton} type="text" icon={<MenuOutlined />} aria-label="منو" aria-haspopup="dialog" aria-expanded={menuOpen}
              aria-controls={menuOpen ? MENU_DRAWER_ID : undefined} onClick={() => setMenuOpen(true)} />
          ) : (
            <Button type="text" icon={<MenuOutlined />} aria-label="منو" onClick={() => setCollapsed(!collapsed)} />
          )}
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
