// «ورود سریع (نسخهٔ نمایشی)» under the sign-in form (docs/spec/DEMO.md §3): while demo mode is on, the demo accounts as
// cards grouped by the workspaces they show up in — name, title and unit —, one click signing in as that person. The
// server applies what the password sign-in does (the network policy, the account's status, two-step sign-in): a session
// that owes the code goes on to the two-step page as after a password. Off, nothing shows.
import { useState } from "react";
import { Alert, Avatar, Button, Divider, Tag, Typography } from "antd";
import { api, errorMessage } from "@/app/api";
import { demoGroups, initials, useDemo, type DemoAccount } from "./demo";

const line = { display: "block", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" } as const;

export function DemoQuickSignIn({ onDone }: { onDone: () => void }) {
  const demo = useDemo();
  const [busy, setBusy] = useState<string>();
  const [error, setError] = useState<string>();
  const accounts = demo.data?.accounts ?? [];
  if (accounts.length === 0) return null;

  const signIn = async (a: DemoAccount) => {
    setBusy(a.id);
    setError(undefined);
    try {
      await api.post("/auth/demo/signin", { userId: a.id });
      onDone();
    } catch (e) {
      setError(errorMessage(e));
      setBusy(undefined);
    }
  };

  return (
    <section aria-label="ورود سریع (نسخهٔ نمایشی)" className="demo-quick-sign-in">
      <Divider plain style={{ marginBlock: 16 }}>
        ورود سریع (نسخهٔ نمایشی)
      </Divider>
      {demo.data?.notice && (
        <Typography.Paragraph type="secondary" style={{ fontSize: 12, textAlign: "center", marginBottom: 12 }}>
          {demo.data.notice}
        </Typography.Paragraph>
      )}
      {error && <Alert type="error" showIcon title={error} style={{ marginBottom: 12 }} />}
      {demoGroups(accounts).map((g) => (
        <div key={g.hint} role="group" aria-label={g.hint} style={{ marginBottom: 12 }}>
          <Typography.Text type="secondary" style={{ fontSize: 12 }}>
            {g.hint}
          </Typography.Text>
          <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fill, minmax(150px, 1fr))", gap: 8, marginTop: 4 }}>
            {g.accounts.map((a) => (
              <Button
                key={a.id}
                className="demo-account"
                block
                loading={busy === a.id}
                disabled={busy !== undefined && busy !== a.id}
                title={a.roles.length ? a.roles.join("، ") : undefined}
                onClick={() => signIn(a)}
                style={{ height: "auto", padding: "8px 10px", justifyContent: "flex-start", gap: 8, textAlign: "start", whiteSpace: "normal" }}
              >
                <Avatar size={32} style={{ background: a.color, flex: "none" }}>
                  {initials(a.displayName)}
                </Avatar>
                <span style={{ display: "block", minWidth: 0, flex: 1 }}>
                  <span style={{ ...line, fontWeight: 600 }}>{a.displayName}</span>
                  {a.title && <span className="muted" style={{ ...line, fontSize: 12 }}>{a.title}</span>}
                  {a.unit && <span className="muted" style={{ ...line, fontSize: 12 }}>{a.unit}</span>}
                  {a.admin && <Tag color="magenta" style={{ marginTop: 2, marginInlineEnd: 0 }}>مدیر سامانه</Tag>}
                </span>
              </Button>
            ))}
          </div>
        </div>
      ))}
    </section>
  );
}
