// The pieces the quick sign-in (DemoQuickSignIn) and the header's «تغییر کاربر» (DemoSwitcher) share: a row of filter
// chips — «همه» and each workspace the demo people show up in — and a person's small tags of those workspaces. Every person
// is listed once, in the server's order (the org chart's); the chips narrow the list instead of grouping it.
import { Tag } from "antd";
import { normalize } from "@/lib/persian";
import { ALL, workspaceColor, type DemoAccount } from "./demo";

const ADMIN = "مدیر سامانه";

const small = { marginInlineEnd: 0, fontSize: 11, lineHeight: "18px", paddingInline: 4 } as const;

/** «همه» and one chip per workspace; one is chosen at a time (choosing the chosen workspace again goes back to «همه»).
 *  The chips are checkboxes (AntD's checkable tags) and AntD's group of them a div without a role, where a name says
 *  nothing: the group is named «فضای کاری» around it. */
export function WorkspaceChips({ workspaces, value, onChange }: { workspaces: string[]; value: string; onChange: (workspace: string) => void }) {
  if (workspaces.length === 0) return null;
  return (
    <div role="group" aria-label="فضای کاری">
      <Tag.CheckableTagGroup
        className="demo-workspace-chips"
        value={value}
        onChange={(v) => onChange(v ?? ALL)}
        options={[{ value: ALL, label: "همه" }, ...workspaces.map((w) => ({ value: w, label: w }))]}
        style={{ display: "flex", flexWrap: "wrap", gap: 6 }}
      />
    </div>
  );
}

/** The workspaces a person shows up in, in the chips' order (and «مدیر سامانه» for a system administrator whose name does
 *  not say it already, as the demo's own «مدیر سامانه» does), as small tags. */
export function WorkspaceTags({ account, workspaces }: { account: DemoAccount; workspaces: string[] }) {
  const admin = account.admin && !normalize(account.displayName).includes(normalize(ADMIN));
  if (account.hints.length === 0 && !admin) return null;
  return (
    <span className="demo-workspace-tags" style={{ display: "flex", flexWrap: "wrap", gap: 4, marginTop: 4 }}>
      {admin && <Tag color="magenta" variant="filled" style={small}>{ADMIN}</Tag>}
      {[...account.hints].sort((a, b) => workspaces.indexOf(a) - workspaces.indexOf(b)).map((h) => (
        <Tag key={h} color={workspaceColor(workspaces, h)} variant="filled" style={small}>{h}</Tag>
      ))}
    </span>
  );
}
