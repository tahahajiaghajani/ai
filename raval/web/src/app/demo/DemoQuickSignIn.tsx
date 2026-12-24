// «ورود سریع (نسخهٔ نمایشی)» under the sign-in form (docs/spec/DEMO.md §3): while demo mode is on, the demo accounts as
// cards in two columns — name, title, unit and small tags of the workspaces they show up in —, each person once and in the
// server's order (the org chart's: the CEO first, then unit by unit), with filter chips («همه» and each workspace) above
// them; one click signs in as that person. The server applies what the password sign-in does (the network policy, the
// account's status, two-step sign-in): a session that owes the code goes on to the two-step page as after a password.
// Off, nothing shows.
import { useState } from "react";
import { Alert, Avatar, Button, Divider, Typography } from "antd";
import { api, errorMessage } from "@/app/api";
import { ALL, demoWorkspaces, inWorkspace, initials, noticeAfterTitle, useDemo, type DemoAccount } from "./demo";
import { WorkspaceChips, WorkspaceTags } from "./parts";

const line = { display: "block", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" } as const;

export function DemoQuickSignIn({ onDone }: { onDone: () => void }) {
  const demo = useDemo();
  const [busy, setBusy] = useState<string>();
  const [error, setError] = useState<string>();
  const [chosen, setChosen] = useState(ALL);
  const accounts = demo.data?.accounts ?? [];
  if (accounts.length === 0) return null;
  const workspaces = demoWorkspaces(accounts);
  const workspace = workspaces.includes(chosen) ? chosen : ALL;
  const notice = noticeAfterTitle(demo.data?.notice);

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
      {notice && (
        <Typography.Paragraph type="secondary" style={{ fontSize: 12, textAlign: "center", marginBottom: 12 }}>
          {notice}
        </Typography.Paragraph>
      )}
      {error && <Alert type="error" showIcon title={error} style={{ marginBottom: 12 }} />}
      <div style={{ marginBottom: 10 }}>
        <WorkspaceChips workspaces={workspaces} value={workspace} onChange={setChosen} />
      </div>
      <div className="demo-accounts" style={{ display: "grid", gridTemplateColumns: "repeat(2, minmax(0, 1fr))", gap: 8 }}>
        {accounts.filter((a) => inWorkspace(a, workspace)).map((a) => (
          <Button
            key={a.id}
            className="demo-account"
            block
            loading={busy === a.id}
            disabled={busy !== undefined && busy !== a.id}
            title={a.roles.length ? a.roles.join("، ") : undefined}
            onClick={() => signIn(a)}
            style={{ height: "auto", padding: "8px 10px", justifyContent: "flex-start", alignItems: "flex-start", gap: 8, textAlign: "start", whiteSpace: "normal" }}
          >
            {/* the tags under the whole card, not beside the avatar: a person's three workspaces fit on one line */}
            <span style={{ display: "block", minWidth: 0, flex: 1 }}>
              <span style={{ display: "flex", alignItems: "flex-start", gap: 8 }}>
                <Avatar size={32} style={{ background: a.color, flex: "none" }}>
                  {initials(a.displayName)}
                </Avatar>
                <span style={{ display: "block", minWidth: 0, flex: 1 }}>
                  <span className="demo-account-name" style={{ ...line, fontWeight: 600 }}>{a.displayName}</span>
                  {a.title && <span className="muted" style={{ ...line, fontSize: 12 }}>{a.title}</span>}
                  {a.unit && <span className="muted" style={{ ...line, fontSize: 12 }}>{a.unit}</span>}
                </span>
              </span>
              <WorkspaceTags account={a} workspaces={workspaces} />
            </span>
          </Button>
        ))}
      </div>
    </section>
  );
}
