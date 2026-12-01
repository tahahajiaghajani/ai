import { Button, Card, Col, Descriptions, Row, Table, Tag, message } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import type { RavalModule } from "@/app/modules";
import { api, errorMessage } from "@/app/api";
import { ChangePasswordPage, useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { formatJalali } from "@/lib/jalali";

function MyAccount() {
  const { me } = useAuth();
  const qc = useQueryClient();
  const sessions = useQuery({ queryKey: ["my-sessions"], queryFn: () => api.get<any[]>("/auth/sessions") });
  return (
    <div className="page">
      <PageHeader title="حساب من" />
      <Row gutter={[16, 16]}>
        <Col xs={24} lg={12}>
          <Card title="مشخصات" size="small">
            <Descriptions column={1} size="small" items={[
              { key: "n", label: "نام", children: me.user.displayName },
              { key: "u", label: "نام کاربری", children: <span className="ltr">{me.user.username}</span> },
              { key: "o", label: "واحد", children: me.user.orgUnitName ?? "—" },
              { key: "s", label: "نوع حساب", children: me.user.source === "ldap" ? "Active Directory" : "محلی" },
              { key: "m", label: "ورود دومرحله‌ای", children: me.user.mfaEnabled ? <Tag color="green">فعال</Tag> : <Tag>غیرفعال</Tag> },
            ]} />
          </Card>
        </Col>
        {me.user.source === "local" && (
          <Col xs={24} lg={12}>
            <Card title="تغییر گذرواژه" size="small"><ChangePasswordPage onDone={() => {}} /></Card>
          </Col>
        )}
        <Col xs={24}>
          <Card title="نشست‌های فعال" size="small">
            <Table size="small" rowKey="id" pagination={false} dataSource={sessions.data ?? []} columns={[
              { title: "آغاز", render: (_, s: any) => formatJalali(s.createdAt, true) },
              { title: "آخرین فعالیت", render: (_, s: any) => formatJalali(s.lastSeenAt, true) },
              { title: "نشانی", dataIndex: "ip", render: (v) => <span className="ltr">{v}</span> },
              { title: "", render: (_, s: any) => s.current ? <Tag color="blue">همین نشست</Tag> : (
                <Button size="small" danger onClick={async () => { try { await api.del(`/auth/sessions/${s.id}`); qc.invalidateQueries({ queryKey: ["my-sessions"] }); } catch (e) { message.error(errorMessage(e)); } }}>پایان</Button>
              ) },
            ]} />
          </Card>
        </Col>
      </Row>
    </div>
  );
}

export default { id: "account", routes: [{ path: "me", element: <MyAccount /> }] } satisfies RavalModule;
