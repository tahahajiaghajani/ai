import { createContext, useContext, type ReactNode } from "react";
import { Space, Typography } from "antd";

/** The icon of the menu section a page belongs to: AppShell gives it, and PageHeader shows it in a soft badge. */
export const SectionIcon = createContext<ReactNode>(null);

/**
 * Every page starts with this: a title (20px/600), an optional subtitle line and at most a couple of actions, at the end.
 * The badge shows `icon`, else the section's icon (SectionIcon); `icon={null}` shows none.
 */
export function PageHeader({ title, subtitle, actions, extra, icon }: {
  title: ReactNode; subtitle?: ReactNode; actions?: ReactNode; extra?: ReactNode; icon?: ReactNode;
}) {
  const section = useContext(SectionIcon);
  const badge = icon === undefined ? section : icon;
  return (
    <div className="raval-page-header">
      {badge ? <span className="raval-page-icon" aria-hidden>{badge}</span> : null}
      <div className="raval-page-heading">
        <Typography.Title level={4} className="raval-page-title" style={{ margin: 0 }}>
          {title}
        </Typography.Title>
        {subtitle && <Typography.Text type="secondary">{subtitle}</Typography.Text>}
      </div>
      {extra}
      {actions && <Space wrap className="raval-page-actions">{actions}</Space>}
    </div>
  );
}
