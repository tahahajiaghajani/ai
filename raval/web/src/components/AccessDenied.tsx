// «درخواست دسترسی» (SharePoint «Request access») wherever access stops a person: a refusal page offers to ask the people
// who manage the item — the server names the securable it refused on (problem+json extra.securableId), the
// administration pages ask on the system root — and an item's menu offers it to people who do not manage its
// permissions. The request page (/access/request?securable=) shows the item's title only to someone who may browse it.
import type { ReactNode } from "react";
import { Button, Result, Tooltip } from "antd";
import { KeyOutlined } from "@ant-design/icons";
import { useNavigate } from "react-router";
import { ApiError } from "@/app/api";

/** The request page for a securable. */
export const requestAccessPath = (securableId: string) => `/access/request?securable=${encodeURIComponent(securableId)}`;

/** The securable a refusal (403) names, else null. */
export function refusedSecurable(error: unknown): string | null {
  return error instanceof ApiError && error.status === 403 && typeof error.extra?.securableId === "string" ? error.extra.securableId : null;
}

/** The «درخواست دسترسی» entry of an item's menu, or null when the item's securable is not known. */
export function requestAccessItem(securableId: string | null | undefined, go: (to: string) => void) {
  return securableId ? { key: "request-access", icon: <KeyOutlined />, label: "درخواست دسترسی", onClick: () => go(requestAccessPath(securableId)) } : null;
}

/** «درخواست دسترسی» as a page action (where a manager of the item has «دسترسی‌ها»). */
export function RequestAccessButton({ securableId, compact }: { securableId: string | null | undefined; compact?: boolean }) {
  const nav = useNavigate();
  if (!securableId) return null;
  const go = () => nav(requestAccessPath(securableId));
  return compact
    ? <Tooltip title="درخواست دسترسی"><Button icon={<KeyOutlined />} aria-label="درخواست دسترسی" onClick={go} /></Tooltip>
    : <Button icon={<KeyOutlined />} onClick={go}>درخواست دسترسی</Button>;
}

/**
 * A refusal page: what was refused and «درخواست دسترسی» for the securable — given, or the one the refusal (`error`)
 * names. Without one it is a plain «دسترسی ندارید».
 */
export function AccessDenied({ securableId, error, title = "دسترسی ندارید", subTitle, extra }: {
  securableId?: string | null;
  error?: unknown;
  title?: ReactNode;
  subTitle?: ReactNode;
  extra?: ReactNode;
}) {
  const nav = useNavigate();
  const target = securableId ?? refusedSecurable(error);
  return (
    <Result status="403" title={title} subTitle={subTitle ?? (error instanceof Error ? error.message : undefined)}
      extra={<>
        {target && <Button type="primary" icon={<KeyOutlined />} onClick={() => nav(requestAccessPath(target))}>درخواست دسترسی</Button>}
        {extra}
      </>} />
  );
}
