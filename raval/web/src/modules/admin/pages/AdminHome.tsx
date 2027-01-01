import { Alert, Card, Col, Row, Statistic, Tag, Typography, theme } from "antd";
import { useQuery } from "@tanstack/react-query";
import { useNavigate } from "react-router";
import { api } from "@/app/api";
import { useAuth } from "@/app/auth";
import { isWeb } from "@/app/edition";
import { PageHeader } from "@/components/PageHeader";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { ErrorAlert, HEALTH } from "../shared";

interface Tile {
  title: string;
  value?: number | string | null;
  path: string;
  any: string[];
  warn?: boolean;
  suffix?: string;
}

/** Administration home: where attention is needed, and the way into every section. */
export default function AdminHome() {
  const { token } = theme.useToken();
  const { canAny, can } = useAuth();
  const nav = useNavigate();
  const o = useQuery({ queryKey: ["admin-overview"], queryFn: () => api.get<any>("/admin/overview"), refetchInterval: 60_000 });
  const health = useQuery({ queryKey: ["admin-health"], queryFn: () => api.get<any>("/admin/health"), enabled: can("health"), refetchInterval: 60_000 });
  const d = o.data;

  const tiles: Tile[] = d
    ? [
        { title: "کاربران فعال", value: d.users?.active, path: "/admin/users", any: ["manage_users", "reset_passwords"] },
        { title: "حساب‌های قفل‌شده", value: d.users?.locked, path: "/admin/users?status=locked", any: ["manage_users", "reset_passwords"], warn: d.users?.locked > 0 },
        { title: "گروه‌ها", value: d.groups, path: "/admin/groups", any: ["manage_groups"] },
        { title: "واحدهای سازمانی", value: d.units, path: "/admin/org", any: ["manage_org"] },
        { title: "درخواست‌های دسترسی در انتظار", value: d.pendingRequests, path: "/admin/access?tab=requests", any: ["manage_security", "audit_log"], warn: d.pendingRequests > 0 },
        { title: "بازبینی‌های باز", value: d.openReviews, path: "/admin/access?tab=reviews", any: ["manage_security", "audit_log"], warn: d.overdueReviews > 0, suffix: d.overdueReviews > 0 ? `(${d.overdueReviews} دیرکرد)` : undefined },
        { title: "دسترسی «همه» روی موارد", value: d.everyoneGrants, path: "/admin/access?tab=oversharing", any: ["manage_security", "audit_log"], warn: d.everyoneGrants > 0 },
        { title: "موارد با دسترسی اختصاصی", value: d.uniqueAcls, path: "/admin/access?tab=oversharing", any: ["manage_security", "audit_log"] },
        { title: "نشست‌های فعال (یک ساعت اخیر)", value: d.sessions, path: "/admin/security?tab=sessions", any: ["manage_security", "manage_users"] },
        { title: "توکن‌های API فعال", value: d.apiTokens, path: "/admin/security?tab=tokens", any: ["integrations", "manage_security"] },
        { title: "جانشینی‌های جاری", value: d.activeDelegations, path: "/admin/access?tab=delegations", any: ["manage_users", "audit_log"] },
        { title: "کارهای ناموفق (۲۴ ساعت)", value: d.failedJobs, path: "/admin/queue?status=failed", any: ["manage_queue"], warn: d.failedJobs > 0 },
      ].filter((t) => canAny(t.any))
    : [];

  return (
    <div className="page">
      <PageHeader title="پیشخوان مدیریت" />
      <ErrorAlert error={o.error} />
      {health.data && health.data.status !== "ok" && (
        <Alert
          type={health.data.status === "critical" ? "error" : "warning"}
          showIcon
          style={{ marginBottom: 16, cursor: "pointer" }}
          onClick={() => nav("/admin/ops")}
          title={`وضعیت سامانه: ${HEALTH[health.data.status]?.label}`}
          description={(health.data.checks as any[]).filter((c) => c.status !== "ok").map((c) => `${c.name}: ${c.message}`).join(" · ")}
        />
      )}
      <Row gutter={[16, 16]}>
        {tiles.map((t) => (
          <Col key={t.title} xs={12} md={8} lg={6}>
            <Card size="small" hoverable onClick={() => nav(t.path)}>
              <Statistic title={t.title} value={t.value ?? 0} formatter={(v) => faNum(Number(v))} suffix={t.suffix} styles={{ content: { color: t.warn ? token.colorError : undefined } }} />
            </Card>
          </Col>
        ))}
      </Row>
      {d && (
        <Row gutter={[16, 16]} style={{ marginTop: 16 }}>
          <Col xs={24} lg={12}>
            <Card size="small" title="حساب‌ها">
              <Typography.Paragraph style={{ marginBottom: 4 }}>
                <Tag color="green">فعال {faNum(d.users.active)}</Tag>
                <Tag color="red">غیرفعال {faNum(d.users.disabled)}</Tag>
                <Tag color="purple">دامنه {faNum(d.users.directory)}</Tag>
                <Tag color="cyan">سرویس {faNum(d.users.service)}</Tag>
                <Tag color="magenta">مدیر سامانه {faNum(d.users.admins)}</Tag>
                <Tag>دومرحله‌ای {faNum(d.users.mfa)}</Tag>
                <Tag>فعال در ماه اخیر {faNum(d.users.activeLastMonth)}</Tag>
              </Typography.Paragraph>
            </Card>
          </Col>
          <Col xs={24} lg={12}>
            <Card size="small" title={isWeb() ? "رویدادنگار" : "پشتیبان و رویدادنگار"}>
              {/* the web edition's database is backed up where it is */}
              {!isWeb() && (
                <Typography.Paragraph style={{ marginBottom: 4 }}>
                  آخرین پشتیبان:{" "}
                  {d.lastBackup ? (
                    <>
                      <Tag color={d.lastBackup.status === "ok" ? "green" : "red"}>{d.lastBackup.status === "ok" ? "موفق" : "ناموفق"}</Tag>
                      {formatJalali(d.lastBackup.startedAt, true)}
                    </>
                  ) : (
                    <Tag color="orange">هنوز گرفته نشده</Tag>
                  )}
                </Typography.Paragraph>
              )}
              <Typography.Paragraph style={{ marginBottom: 0 }}>
                آخرین بررسی زنجیرهٔ رویدادنگار:{" "}
                {d.lastAuditCheck ? (
                  <>
                    <Tag color={d.lastAuditCheck.ok ? "green" : "red"}>{d.lastAuditCheck.ok ? "سالم" : "شکسته"}</Tag>
                    {formatJalali(d.lastAuditCheck.at, true)}
                  </>
                ) : (
                  <Tag>بررسی نشده</Tag>
                )}
              </Typography.Paragraph>
            </Card>
          </Col>
        </Row>
      )}
    </div>
  );
}
