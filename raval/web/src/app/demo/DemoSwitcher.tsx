// «تغییر کاربر» in the header (docs/spec/DEMO.md §3): while demo mode is on, a button with the current person's avatar
// opens a searchable list of the demo accounts, grouped by the workspaces they show up in, with title and unit; one click
// ends this session and opens the chosen person's (POST /api/auth/demo/switch), and the app starts over at "/" as them.
// Off, nothing shows.
import { useMemo, useState } from "react";
import { Alert, Avatar, Button, Input, Popover, Tag, Typography } from "antd";
import { SearchOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { demoGroups, demoMatches, demoNavigation, initials, useDemo, type DemoAccount } from "./demo";

const line = { display: "block", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" } as const;

export function DemoSwitcher() {
  const { me } = useAuth();
  const demo = useDemo();
  const [open, setOpen] = useState(false);
  const [q, setQ] = useState("");
  const [busy, setBusy] = useState<string>();
  const [error, setError] = useState<string>();
  const accounts = demo.data?.accounts ?? [];
  const groups = useMemo(() => demoGroups(accounts.filter((a) => demoMatches(a, q))), [accounts, q]);
  if (accounts.length === 0) return null;

  const current = accounts.find((a) => a.id === me.user.id);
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
      {error && <Alert type="error" showIcon title={error} style={{ marginBottom: 8 }} />}
      <div style={{ maxHeight: 380, overflowY: "auto" }}>
        {groups.length === 0 && <Typography.Text type="secondary">کسی پیدا نشد.</Typography.Text>}
        {groups.map((g) => (
          <div key={g.hint} role="group" aria-label={g.hint} style={{ marginBottom: 8 }}>
            <Typography.Text type="secondary" style={{ fontSize: 12, display: "block", paddingInline: 4 }}>
              {g.hint}
            </Typography.Text>
            {g.accounts.map((a) => {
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
                  style={{ height: "auto", padding: "6px 8px", justifyContent: "flex-start", gap: 8, textAlign: "start", whiteSpace: "normal" }}
                >
                  <Avatar size="small" style={{ background: a.color, flex: "none" }}>
                    {initials(a.displayName)}
                  </Avatar>
                  <span style={{ display: "block", minWidth: 0, flex: 1 }}>
                    <span style={{ ...line, fontWeight: 500 }}>
                      {a.displayName}
                      {mine && <Tag style={{ marginInlineStart: 6 }}>شما</Tag>}
                    </span>
                    {(a.title || a.unit) && (
                      <span className="muted" style={{ ...line, fontSize: 12 }}>
                        {[a.title, a.unit].filter(Boolean).join(" · ")}
                      </span>
                    )}
                  </span>
                </Button>
              );
            })}
          </div>
        ))}
      </div>
    </div>
  );

  return (
    <Popover content={list} trigger="click" placement="bottomLeft" open={open} destroyOnHidden
      onOpenChange={(o) => {
        setOpen(o);
        if (!o) {
          setQ("");
          setError(undefined);
        }
      }}>
      <Button type="text" className="demo-switch-button">
        <Avatar size="small" style={{ background: current?.color }}>
          {initials(me.user.displayName)}
        </Avatar>
        تغییر کاربر
      </Button>
    </Popover>
  );
}
