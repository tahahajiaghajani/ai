// «تغییر کاربر» in the header (docs/spec/DEMO.md §3): while demo mode is on, a button with the current person's avatar
// opens a list of the demo accounts — each person once, in the server's order (the org chart's), with title, unit and
// small tags of the workspaces they show up in — narrowed by a search box and filter chips («همه» and each workspace);
// one click ends this session and opens the chosen person's (POST /api/auth/demo/switch), and the app starts over at "/"
// as them. Off, nothing shows.
import { useMemo, useState } from "react";
import { Alert, Button, Input, Popover, Tag, Typography } from "antd";
import { PersonAvatar } from "@/components/PersonAvatar";
import { SearchOutlined, UserSwitchOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { ALL, demoMatches, demoNavigation, demoWorkspaces, inWorkspace, useDemo, type DemoAccount } from "./demo";
import { WorkspaceChips, WorkspaceTags } from "./parts";

const line = { display: "block", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" } as const;

/** `compact` on a phone: an icon alone, the button named «تغییر کاربر» for screen readers. */
export function DemoSwitcher({ compact = false }: { compact?: boolean }) {
  const { me } = useAuth();
  const demo = useDemo();
  const [open, setOpen] = useState(false);
  const [q, setQ] = useState("");
  const [busy, setBusy] = useState<string>();
  const [error, setError] = useState<string>();
  const [chosen, setChosen] = useState(ALL);
  const accounts = demo.data?.accounts ?? [];
  const workspaces = useMemo(() => demoWorkspaces(accounts), [accounts]);
  const workspace = workspaces.includes(chosen) ? chosen : ALL;
  const shown = useMemo(() => accounts.filter((a) => inWorkspace(a, workspace) && demoMatches(a, q)), [accounts, workspace, q]);
  if (accounts.length === 0) return null;

  const switchTo = async (a: DemoAccount) => {
    setBusy(a.id);
    setError(undefined);
    try {
      await api.post("/auth/demo/switch", { userId: a.id });
      demoNavigation.startOver();
    } catch (e) {
      setError(errorMessage(e));
      setBusy(undefined);
    }
  };

  const list = (
    <div className="demo-switcher" style={{ width: 320, maxWidth: "calc(100vw - 32px)" }}>
      <Input allowClear autoFocus prefix={<SearchOutlined />} placeholder="جستجوی نام، سمت یا واحد" value={q} onChange={(e) => setQ(e.target.value)}
        aria-label="جستجوی حساب نمایشی" style={{ marginBottom: 8 }} />
      <div style={{ marginBottom: 8 }}>
        <WorkspaceChips workspaces={workspaces} value={workspace} onChange={setChosen} />
      </div>
      {error && <Alert type="error" showIcon title={error} style={{ marginBottom: 8 }} />}
      <div className="demo-accounts" style={{ maxHeight: 380, overflowY: "auto" }}>
        {shown.length === 0 && <Typography.Text type="secondary">کسی پیدا نشد.</Typography.Text>}
        {shown.map((a) => {
          const mine = a.id === me.user.id;
          return (
            <Button
              key={a.id}
              type="text"
              block
              className="demo-account"
              loading={busy === a.id}
              disabled={mine || (busy !== undefined && busy !== a.id)}
              title={a.roles.length ? a.roles.join("، ") : undefined}
              onClick={() => switchTo(a)}
              style={{ height: "auto", padding: "6px 8px", justifyContent: "flex-start", alignItems: "flex-start", gap: 8, textAlign: "start", whiteSpace: "normal" }}
            >
              <PersonAvatar name={a.displayName} style={{ marginTop: 2 }} />
              <span style={{ display: "block", minWidth: 0, flex: 1 }}>
                <span className="demo-account-name" style={{ ...line, fontWeight: 500 }}>
                  {a.displayName}
                  {mine && <Tag style={{ marginInlineStart: 6 }}>شما</Tag>}
                </span>
                {(a.title || a.unit) && (
                  <span className="muted" style={{ ...line, fontSize: 12 }}>
                    {[a.title, a.unit].filter(Boolean).join(" · ")}
                  </span>
                )}
                <WorkspaceTags account={a} workspaces={workspaces} />
              </span>
            </Button>
          );
        })}
      </div>
    </div>
  );

  return (
    // on a phone the list is nearly as wide as the screen: under the button, moved to stay on it (AntD shifts a
    // bottom placement, while bottomLeft would run off the screen's edge)
    <Popover content={list} trigger="click" placement={compact ? "bottom" : "bottomLeft"} open={open} destroyOnHidden
      onOpenChange={(o) => {
        setOpen(o);
        if (!o) {
          setQ("");
          setChosen(ALL);
          setError(undefined);
        }
      }}>
      {compact ? (
        // the account's avatar is beside it: a second one would read as the same button
        <Button type="text" className="demo-switch-button" icon={<UserSwitchOutlined />} aria-label="تغییر کاربر" />
      ) : (
        <Button type="text" className="demo-switch-button">
          <PersonAvatar name={me.user.displayName} tooltip />
          تغییر کاربر
        </Button>
      )}
    </Popover>
  );
}
