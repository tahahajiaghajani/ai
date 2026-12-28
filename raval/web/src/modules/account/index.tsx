import { useState } from "react";
import { Alert, Button, Card, Col, Descriptions, Form, Input, Row, Space, Table, Tag, Typography, message } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import type { RavalModule } from "@/app/modules";
import { api, errorMessage } from "@/app/api";
import { AuthenticatorQr, ChangePasswordPage, MfaEnrolment, RecoveryCodesView, useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";

/** A code of the authenticator app or one of the person's recovery codes (the server tells them apart). */
const ANY_CODE = "کد شش‌رقمی برنامه یا یک کد بازیابی";

interface RecoveryStatus { remaining: number; total: number; createdAt?: string | null }

/** A new set of recovery codes in place of the old one: proven with a code, then shown once. */
function NewRecoveryCodes({ onClose }: { onClose: () => void }) {
  const [codes, setCodes] = useState<string[]>();
  const [saving, setSaving] = useState(false);
  const make = async (v: { code: string }) => {
    setSaving(true);
    try {
      setCodes((await api.post<{ codes: string[] }>("/auth/mfa/recovery-codes", v)).codes);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  if (codes) return <RecoveryCodesView codes={codes} onDone={onClose} />;
  return (
    <Form layout="vertical" onFinish={make}>
      <Typography.Paragraph type="secondary">کدهای تازه جای همهٔ کدهای پیشین را می‌گیرند.</Typography.Paragraph>
      <Form.Item name="code" label={ANY_CODE} rules={[{ required: true, message: "کد را وارد کنید" }]}>
        <Input className="ltr" maxLength={23} autoComplete="off" autoFocus />
      </Form.Item>
      <Space>
        <Button type="primary" htmlType="submit" loading={saving}>ساخت کدها</Button>
        <Button onClick={onClose}>انصراف</Button>
      </Space>
    </Form>
  );
}

/** Another authenticator app (a lost or new phone): its QR code, then a code of it, a code of the old app or a recovery
 *  code, and the password of a local account. The old app works until this is done. */
function ReplaceApp({ local, onClose }: { local: boolean; onClose: () => void }) {
  const [saving, setSaving] = useState(false);
  const replace = async (v: { code: string; proof: string; password?: string }) => {
    setSaving(true);
    try {
      await api.post("/auth/mfa/replace", v);
      message.success("برنامهٔ احراز هویت جایگزین شد؛ نشست‌های دیگر شما پایان یافت.");
      onClose();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <>
      <Typography.Paragraph>این کد را با برنامهٔ تازه اسکن کنید؛ تا پایان این کار برنامهٔ پیشین هم کار می‌کند.</Typography.Paragraph>
      <AuthenticatorQr path="/auth/mfa/replace/start" />
      <Form layout="vertical" onFinish={replace} style={{ marginTop: 12 }}>
        <Form.Item name="code" label="کد شش‌رقمی برنامهٔ تازه" rules={[{ required: true, message: "کد را وارد کنید" }]}>
          <Input className="ltr" inputMode="numeric" maxLength={6} autoComplete="off" />
        </Form.Item>
        <Form.Item name="proof" label="کد برنامهٔ پیشین یا یک کد بازیابی" rules={[{ required: true, message: "کد را وارد کنید" }]}>
          <Input className="ltr" maxLength={23} autoComplete="off" />
        </Form.Item>
        {local && (
          <Form.Item name="password" label="گذرواژه" rules={[{ required: true, message: "گذرواژه را وارد کنید" }]}>
            <Input.Password className="ltr" autoComplete="current-password" />
          </Form.Item>
        )}
        <Space>
          <Button type="primary" htmlType="submit" loading={saving}>جایگزینی</Button>
          <Button onClick={onClose}>انصراف</Button>
        </Space>
      </Form>
    </>
  );
}

/** Two-step sign-in of one's own account: enrolment (QR code, a code, then the recovery codes shown once); once on, the
 *  recovery codes left and a new set, replacing the app, and switching it off with a code or a recovery code (and the
 *  password of a local account) unless the security policy demands it of the person. */
function TwoStepCard() {
  const { me, refresh } = useAuth();
  const qc = useQueryClient();
  const [enrolling, setEnrolling] = useState(false);
  const [step, setStep] = useState<"codes" | "replace">();
  const [saving, setSaving] = useState(false);
  const local = me.user.source === "local";
  const recovery = useQuery({
    queryKey: ["recovery-codes"],
    queryFn: () => api.get<RecoveryStatus>("/auth/mfa/recovery-codes"),
    enabled: me.user.mfaEnabled,
  });
  // a replaced app ends the other sessions (server side): the list shows what is left
  const close = () => {
    setStep(undefined);
    recovery.refetch();
    qc.invalidateQueries({ queryKey: ["my-sessions"] });
  };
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
  if (me.user.mfaEnabled) {
    const left = recovery.data;
    return (
      <Card title="ورود دومرحله‌ای" size="small">
        <Typography.Paragraph><Tag color="green">فعال</Tag></Typography.Paragraph>
        {step === "codes" ? (
          <NewRecoveryCodes onClose={close} />
        ) : step === "replace" ? (
          <ReplaceApp local={local} onClose={close} />
        ) : (
          <>
            {left && (left.total === 0 || left.remaining <= 2 ? (
              <Alert type="warning" showIcon style={{ marginBottom: 12 }}
                title={left.total === 0 ? "کد بازیابی ندارید؛ اگر گوشی را گم کنید، بی آن‌ها وارد نمی‌شوید." : `فقط ${faNum(left.remaining)} کد بازیابی مانده است.`} />
            ) : (
              <Typography.Paragraph>کدهای بازیابی: {faNum(left.remaining)} از {faNum(left.total)} مانده</Typography.Paragraph>
            ))}
            <Space wrap style={{ marginBottom: 16 }}>
              <Button onClick={() => setStep("codes")}>ساخت کدهای بازیابی تازه</Button>
              <Button onClick={() => setStep("replace")}>جایگزینی برنامهٔ احراز هویت</Button>
            </Space>
            {me.mfaRequired ? (
              <Typography.Paragraph type="secondary" style={{ marginBottom: 0 }}>سیاست امنیتی سازمان آن را برای شما الزامی کرده است.</Typography.Paragraph>
            ) : (
              <Form layout="vertical" onFinish={disable}>
                {local && (
                  <Form.Item name="password" label="گذرواژه" rules={[{ required: true, message: "گذرواژه را وارد کنید" }]}>
                    <Input.Password className="ltr" autoComplete="current-password" />
                  </Form.Item>
                )}
                <Form.Item name="code" label={ANY_CODE} rules={[{ required: true, message: "کد را وارد کنید" }]}>
                  <Input className="ltr" maxLength={23} autoComplete="off" />
                </Form.Item>
                <Button danger htmlType="submit" loading={saving}>خاموش کردن ورود دومرحله‌ای</Button>
              </Form>
            )}
          </>
        )}
      </Card>
    );
  }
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
