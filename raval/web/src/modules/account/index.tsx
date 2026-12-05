import { useState } from "react";
import { Alert, Button, Card, Col, Descriptions, Form, Input, Row, Table, Tag, Typography, message } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import type { RavalModule } from "@/app/modules";
import { api, errorMessage } from "@/app/api";
import { ChangePasswordPage, MfaEnrolment, useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { formatJalali } from "@/lib/jalali";

/** Two-step sign-in of one's own account: enrolment (QR code, then a code), and switching it off with a code (and the
 *  password of a local account) unless the security policy demands it of the person. */
function TwoStepCard() {
  const { me, refresh } = useAuth();
  const [enrolling, setEnrolling] = useState(false);
  const [saving, setSaving] = useState(false);
  const local = me.user.source === "local";
  const disable = async (v: { password?: string; code: string }) => {
    setSaving(true);
    try {
      await api.post("/auth/mfa/disable", v);
      message.success("ورود دومرحله‌ای خاموش شد.");
      await refresh();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  if (me.user.mfaEnabled)
    return (
      <Card title="ورود دومرحله‌ای" size="small">
        <Typography.Paragraph><Tag color="green">فعال</Tag></Typography.Paragraph>
        {me.mfaRequired ? (
          <Typography.Paragraph type="secondary" style={{ marginBottom: 0 }}>سیاست امنیتی سازمان آن را برای شما الزامی کرده است.</Typography.Paragraph>
        ) : (
          <Form layout="vertical" onFinish={disable}>
            {local && (
              <Form.Item name="password" label="گذرواژه" rules={[{ required: true, message: "گذرواژه را وارد کنید" }]}>
                <Input.Password className="ltr" autoComplete="current-password" />
              </Form.Item>
            )}
            <Form.Item name="code" label="کد شش‌رقمی برنامهٔ احراز هویت" rules={[{ required: true, message: "کد را وارد کنید" }]}>
              <Input className="ltr" inputMode="numeric" maxLength={6} />
            </Form.Item>
            <Button danger htmlType="submit" loading={saving}>خاموش کردن ورود دومرحله‌ای</Button>
          </Form>
        )}
      </Card>
    );
  return (
    <Card title="ورود دومرحله‌ای" size="small">
      {enrolling ? (
        <MfaEnrolment
          intro={<Typography.Paragraph>این کد را با برنامهٔ احراز هویت (مثل Google Authenticator) اسکن کنید و کد شش‌رقمی آن را وارد کنید.</Typography.Paragraph>}
          onDone={async () => {
            message.success("ورود دومرحله‌ای فعال شد.");
            setEnrolling(false);
            await refresh();
          }}
        />
      ) : (
        <>
          <Typography.Paragraph><Tag>غیرفعال</Tag></Typography.Paragraph>
          <Button type="primary" onClick={() => setEnrolling(true)}>فعال کردن ورود دومرحله‌ای</Button>
        </>
      )}
    </Card>
  );
}

function MyAccount() {
  const { me } = useAuth();
  const qc = useQueryClient();
  const sessions = useQuery({ queryKey: ["my-sessions"], queryFn: () => api.get<any[]>("/auth/sessions") });
  return (
    <div className="page">
      <PageHeader title="حساب من" />
      {me.passwordExpiresAt && (
        <Alert type="warning" showIcon style={{ marginBottom: 16 }}
          title={`گذرواژهٔ شما ${formatJalali(me.passwordExpiresAt, true)} منقضی می‌شود؛ پیش از آن گذرواژهٔ تازه‌ای بگذارید.`} />
      )}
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
        <Col xs={24} lg={12}>
          <TwoStepCard />
        </Col>
        {me.user.source === "local" && (
          <Col xs={24} lg={12}>
            {/* a new password ends the other sessions (server side): the list shows what is left */}
            <Card title="تغییر گذرواژه" size="small"><ChangePasswordPage onDone={() => qc.invalidateQueries({ queryKey: ["my-sessions"] })} /></Card>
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
