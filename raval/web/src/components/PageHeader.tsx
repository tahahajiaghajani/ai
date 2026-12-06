import type { ReactNode } from "react";
import { Space, Typography } from "antd";

/** Every page starts with this: a title, an optional subtitle line and at most a couple of actions. */
export function PageHeader({ title, subtitle, actions, extra }: { title: ReactNode; subtitle?: ReactNode; actions?: ReactNode; extra?: ReactNode }) {
  return (
    <div style={{ display: "flex", alignItems: "center", gap: 12, marginBottom: 16, flexWrap: "wrap" }}>
      <div style={{ flex: 1, minWidth: 200 }}>
        <Typography.Title level={4} style={{ margin: 0 }}>
          {title}
        </Typography.Title>
        {subtitle && <Typography.Text type="secondary">{subtitle}</Typography.Text>}
      </div>
      {extra}
      {actions && <Space wrap>{actions}</Space>}
    </div>
  );
}
