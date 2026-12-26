// A person beside their name: their initials (lib/initials) on the brand's tint, the same wherever people are shown —
// the header, the demo's people, the principal picker, comments, the kartable. The name next to it is what screen readers
// read, so the avatar is decoration; `tooltip` names the person on it too (the header, where a phone hides the name).
import type { CSSProperties } from "react";
import { Avatar, Tooltip, theme, type AvatarProps } from "antd";
import { UserOutlined } from "@ant-design/icons";
import { initials } from "@/lib/initials";

export function PersonAvatar({ name, size = "small", tooltip = false, style }: {
  name?: string | null;
  size?: AvatarProps["size"];
  tooltip?: boolean;
  style?: CSSProperties;
}) {
  const { token } = theme.useToken();
  const text = initials(name);
  const avatar = (
    <Avatar
      size={size}
      aria-hidden
      className="raval-person-avatar"
      icon={text ? undefined : <UserOutlined />}
      style={{ background: token.colorPrimaryBg, color: token.colorPrimary, fontWeight: 600, flex: "none", ...style }}
    >
      {text || null}
    </Avatar>
  );
  return tooltip && name ? <Tooltip title={name}>{avatar}</Tooltip> : avatar;
}

/** A person's avatar and name, as a table's cell shows them; «—» without a name. */
export function PersonName({ name }: { name?: string | null }) {
  if (!name) return <>—</>;
  return (
    <span className="raval-person" style={{ display: "inline-flex", alignItems: "center", gap: 6 }}>
      <PersonAvatar name={name} />
      {name}
    </span>
  );
}
