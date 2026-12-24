// The pieces the quick sign-in (DemoQuickSignIn) and the header's «تغییر کاربر» (DemoSwitcher) share: a row of filter
// chips — «همه» and each workspace the demo people show up in — and a person's small tags of those workspaces. Every person
// is listed once, in the server's order (the org chart's); the chips narrow the list instead of grouping it.
import { Tag } from "antd";
import { ALL, workspaceColor, type DemoAccount } from "./demo";

const small = { marginInlineEnd: 0, fontSize: 11, lineHeight: "18px", paddingInline: 6 } as const;

/** «همه» and one chip per workspace; one is chosen at a time (choosing the chosen workspace again goes back to «همه»). */
export function WorkspaceChips({ workspaces, value, onChange }: { workspaces: string[]; value: string; onChange: (workspace: string) => void }) {
  if (workspaces.length === 0) return null;
  return (
    <Tag.CheckableTagGroup
      className="demo-workspace-chips"
      aria-label="فضای کاری"
      value={value}
      onChange={(v) => onChange(v ?? ALL)}
      options={[{ value: ALL, label: "همه" }, ...workspaces.map((w) => ({ value: w, label: w }))]}
      style={{ display: "flex", flexWrap: "wrap", gap: 6 }}
    />
  );
}

/** The workspaces a person shows up in (and «مدیر سامانه» for a system administrator), as small tags. */
export function WorkspaceTags({ account, workspaces }: { account: DemoAccount; workspaces: string[] }) {
  if (account.hints.length === 0 && !account.admin) return null;
  return (
    <span className="demo-workspace-tags" style={{ display: "flex", flexWrap: "wrap", gap: 4, marginTop: 4 }}>
      {account.admin && <Tag color="magenta" style={small}>مدیر سامانه</Tag>}
      {account.hints.map((h) => <Tag key={h} color={workspaceColor(workspaces, h)} style={small}>{h}</Tag>)}
    </span>
  );
}
