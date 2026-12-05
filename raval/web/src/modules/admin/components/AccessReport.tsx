import { useState } from "react";
import { Alert, Button, Empty, Input, Space, Spin, Table, Tag, Tooltip, Typography } from "antd";
import { LockOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { faNum, normalize } from "@/lib/persian";
import { ErrorAlert, ExportButton, PRINCIPAL_TYPES, SECURABLE_TYPES, When } from "../shared";

/**
 * "Everything this principal can access": each place a grant applies to (with how it reaches the principal),
 * its level, conditions and validity, how many items inherit it and — for a person — the effective rights there.
 */
export function AccessReport({ type, id }: { type: "user" | "group" | "org_unit" | "role"; id: string }) {
  const q = useQuery({ queryKey: ["access-report", type, id], queryFn: () => api.get<any>("/admin/access/principal", { type, id }) });
  const catalog = useQuery({ queryKey: ["perm-catalog"], queryFn: () => api.get<any[]>("/permission-levels/catalog"), staleTime: 300_000 });
  const [filter, setFilter] = useState("");
  const [perms, setPerms] = useState<{ id: string; title: string } | null>(null);
  const name = (c: string) => catalog.data?.find((x) => x.code === c)?.name ?? c;
  if (q.isLoading) return <Spin />;
  if (q.error) return <ErrorAlert error={q.error} />;
  const d = q.data;
  const items = (d.items as any[]).filter((i) => !filter || normalize(`${i.securable.title ?? ""} ${i.securable.workspaceName ?? ""}`).includes(normalize(filter)));
  return (
    <>
      {d.systemAdmin && <Alert type="warning" showIcon style={{ marginBottom: 12 }} title="مدیر سامانه است: جز داده‌هایی که تفکیک وظایف پنهان می‌کند، به همه چیز دسترسی دارد." />}
      {d.active === false && <Alert type="info" showIcon style={{ marginBottom: 12 }} title="این حساب غیرفعال است؛ دسترسی‌های زیر اکنون اثری ندارند." />}
      {d.global && d.global.length > 0 && (
        <Typography.Paragraph>
          <Typography.Text strong>دسترسی‌های سامانه‌ای: </Typography.Text>
          {(d.global as string[]).filter((c) => c !== "directory").map((c) => <Tag key={c} color="magenta">{name(c)}</Tag>)}
        </Typography.Paragraph>
      )}
      <Space wrap style={{ marginBottom: 12 }}>
        <Input.Search allowClear placeholder="جستجو در موارد" onChange={(e) => setFilter(e.target.value)} style={{ maxWidth: 320 }} />
        <ExportButton path="/admin/access/principal/export" query={{ type, id }} />
      </Space>
      {items.length === 0 ? (
        <Empty description="دسترسی صریحی پیدا نشد" />
      ) : (
        <Table
          size="small"
          rowKey={(r: any) => r.securable.id}
          dataSource={items}
          pagination={{ pageSize: 20, hideOnSinglePage: true }}
          columns={[
            {
              title: "مورد",
              render: (_, r: any) => (
                <Space orientation="vertical" size={0}>
                  <span>
                    <Tag>{SECURABLE_TYPES[r.securable.type] ?? r.securable.type}</Tag>
                    {r.securable.title ?? "—"}
                    {r.securable.sensitivity !== "internal" && <Tag color="red" style={{ marginInlineStart: 6 }}>{r.securable.sensitivity}</Tag>}
                  </span>
                  {r.securable.workspaceName && <Typography.Text type="secondary" style={{ fontSize: 12 }}>{r.securable.workspaceName}</Typography.Text>}
                </Space>
              ),
            },
            {
              title: "دسترسی",
              render: (_, r: any) => (
                <Space orientation="vertical" size={2}>
                  {(r.grants as any[]).map((g) => (
                    <span key={g.assignmentId}>
                      {g.effect === "deny" ? <Tag color="red">منع</Tag> : null}
                      <Tag color="blue">{g.level}</Tag>
                      <Typography.Text type="secondary">از طریق {PRINCIPAL_TYPES[g.via.type] ?? g.via.type} «{g.via.name}»</Typography.Text>
                      {g.condition && <Tag color="gold">شرط</Tag>}
                      {g.rowFilter && <Tag color="cyan">فیلتر ردیف</Tag>}
                      {g.validTo && <Tag color={g.active ? "default" : "red"}>تا <When value={g.validTo} time={false} /></Tag>}
                      {!g.active && <Tag color="red">غیرفعال</Tag>}
                    </span>
                  ))}
                </Space>
              ),
            },
            {
              title: "به ارث رسیده به",
              width: 140,
              render: (_, r: any) =>
                r.inheritedCount > 0 ? (
                  <Tooltip title={Object.entries(r.inheritedByType).map(([t, n]) => `${SECURABLE_TYPES[t] ?? t}: ${faNum(n as number)}`).join("، ")}>
                    <Tag>{faNum(r.inheritedCount)} مورد</Tag>
                  </Tooltip>
                ) : (
                  <span className="muted">—</span>
                ),
            },
            ...(type === "user"
              ? [{
                  title: "دسترسی مؤثر",
                  render: (_: unknown, r: any) =>
                    r.effective?.length ? (
                      <Tooltip title={(r.effective as string[]).map(name).join("، ")}>
                        <Tag color="green">{faNum(r.effective.length)} مجوز</Tag>
                      </Tooltip>
                    ) : (
                      <Tag>بدون دسترسی</Tag>
                    ),
                }]
              : []),
            {
              title: "",
              width: 60,
              render: (_, r: any) => (
                <Button size="small" type="text" icon={<LockOutlined />} title="دسترسی‌های این مورد" onClick={() => setPerms({ id: r.securable.id, title: r.securable.title ?? "" })} />
              ),
            },
          ]}
        />
      )}
      {perms && <PermissionsPanel securableId={perms.id} open onClose={() => setPerms(null)} title={`دسترسی‌های «${perms.title}»`} />}
    </>
  );
}
