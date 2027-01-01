// «شروع سریع» on the home page (docs/spec/DEMO.md §2.3): a system administrator of a system with no forms or processes of
// its own is offered the restore of an export, and of the demo package when the server has one. Kept apart from the
// restore dialog (pages/PackageRestore.tsx) so the home page loads only this.
import { Button, Card, Space, Typography } from "antd";
import { RocketOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useNavigate } from "react-router";
import { api } from "@/app/api";
import { useAuth } from "@/app/auth";
import { isWeb } from "@/app/edition";

/** A system administrator who manages backups: the only one who exports or restores the whole server (a server of one's
 *  own: the web edition's database is backed up where it is). */
export function useMayRestore(): boolean {
  const { me, can } = useAuth();
  return !isWeb() && !!me?.user?.isSystemAdmin && can("backups");
}

export function QuickStart() {
  const may = useMayRestore();
  const nav = useNavigate();
  const q = useQuery({ queryKey: ["quick-start"], queryFn: () => api.get<any>("/admin/backups/quick-start"), enabled: may, staleTime: 60_000 });
  const d = q.data;
  if (!may || !d?.show) return null;
  return (
    <Card size="small" title={<Space><RocketOutlined />شروع سریع</Space>}>
      <Typography.Paragraph>
        این سامانه هنوز فرم یا فرایندی ندارد. خروجی کامل سرور دیگری را بازگردانید
        {d.demo ? <>، یا بستهٔ نمایشی (نسخهٔ <span className="ltr">{d.demo.version}</span>) را برای دیدن روال با داده‌های نمونه.</> : "."}
      </Typography.Paragraph>
      <Space wrap>
        {d.demo && <Button type="primary" onClick={() => nav("/admin/ops?tab=backup&restore=demo")}>بازگردانی بستهٔ نمایشی</Button>}
        <Button onClick={() => nav("/admin/ops?tab=backup&restore=file")}>بازگردانی از فایل</Button>
      </Space>
    </Card>
  );
}
