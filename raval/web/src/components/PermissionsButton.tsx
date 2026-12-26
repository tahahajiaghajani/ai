// «دسترسی‌ها» beside an item's main actions (docs/spec/DEMO.md §5): permissions decide who may see, start, fill or manage
// an item — that is how work is assigned —, so wherever an item has them they are a visible button, not only an entry of
// its «…» menu (which keeps its own). The page opens its PermissionsPanel from onClick, as its menu entry does.
import { Button, Tooltip, type ButtonProps } from "antd";
import { TeamOutlined } from "@ant-design/icons";

/** The kinds of items whose permissions a page offers (a list is a form of kind «list»). */
export type PermissionsItem =
  | "process" | "form" | "list" | "workspace" | "library" | "folder" | "document" | "record" | "report" | "dashboard" | "connection";

/** What the permissions of each kind of item decide: the button's tooltip. */
export const PERMISSIONS_HINT: Record<PermissionsItem, string> = {
  process: "چه کسانی این فرایند را ببینند، شروع کنند یا مدیریت کنند",
  form: "چه کسانی این فرم را ببینند، ثبت کنند یا مدیریت کنند",
  list: "چه کسانی این فهرست را ببینند، در آن ثبت کنند یا مدیریت کنند",
  workspace: "چه کسانی این فضای کاری و فرم‌ها، فرایندها، اسناد و گزارش‌های آن را ببینند، به کار ببرند یا مدیریت کنند",
  library: "چه کسانی اسناد این کتابخانه را ببینند، بارگذاری کنند یا مدیریت کنند",
  folder: "چه کسانی اسناد این پوشه را ببینند، بارگذاری کنند یا مدیریت کنند",
  document: "چه کسانی این سند را ببینند، ویرایش کنند یا مدیریت کنند",
  record: "چه کسانی این رکورد را ببینند، ویرایش کنند یا مدیریت کنند",
  report: "چه کسانی این گزارش را ببینند، ویرایش کنند یا مدیریت کنند",
  dashboard: "چه کسانی این داشبورد را ببینند، ویرایش کنند یا مدیریت کنند",
  connection: "چه کسانی این اتصال را در فرایندها به کار ببرند یا مدیریت کنند",
};

/** The visible «دسترسی‌ها» button of an item (TeamOutlined and the text; the tooltip says what it decides). */
export function PermissionsButton({ item, onClick, size, type }: {
  item: PermissionsItem;
  onClick: () => void;
  size?: ButtonProps["size"];
  type?: ButtonProps["type"];
}) {
  return (
    <Tooltip title={PERMISSIONS_HINT[item]}>
      <Button size={size} type={type} icon={<TeamOutlined />} onClick={onClick}>دسترسی‌ها</Button>
    </Tooltip>
  );
}
