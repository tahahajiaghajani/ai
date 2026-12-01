import { createContext, useContext, useEffect, useState, type ReactNode } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Alert, Button, Card, Form, Input, Result, Spin, Typography, message } from "antd";
import QRCode from "qrcode";
import { api, ApiError, errorMessage } from "./api";

export interface Me {
  user: {
    id: string;
    username: string;
    displayName: string;
    email?: string;
    mobile?: string;
    title?: string;
    orgUnitId?: string;
    orgUnitName?: string;
    isSystemAdmin: boolean;
    mfaEnabled: boolean;
    mustChangePassword: boolean;
    source: string;
    preferences?: Record<string, any>;
  };
  mfaPassed: boolean;
  permissions: string[];
  org: { name: string };
  app: { name: string; nameEn: string; version: string };
}

export interface Meta {
  app: { name: string; nameEn: string; tagline: string; version: string };
  org: { name: string; loginMessage?: string; logoBlobId?: string };
  firstRun: boolean;
  directory: boolean;
  /** Windows single sign-on offered (directory on, its SSO switch on, Windows auth enabled on the server) */
  sso: boolean;
}

interface AuthState {
  me: Me;
  can: (permission: string) => boolean;
  canAny: (permissions: string[]) => boolean;
  logout: () => Promise<void>;
  refresh: () => Promise<void>;
}

const Ctx = createContext<AuthState | null>(null);

export function useAuth(): AuthState {
  const v = useContext(Ctx);
  if (!v) throw new Error("useAuth outside AuthProvider");
  return v;
}

/** Signed-in gate: login, first run, MFA setup and forced password change before the app. */
export function AuthProvider({ children }: { children: ReactNode }) {
  const qc = useQueryClient();
  const meta = useQuery({ queryKey: ["meta"], queryFn: () => api.get<Meta>("/meta"), retry: 2 });
  const me = useQuery({
    queryKey: ["me"],
    queryFn: async () => {
      try {
        return await api.get<Me>("/auth/me");
      } catch (e) {
        if (e instanceof ApiError && e.status === 401) return null;
        throw e;
      }
    },
    retry: false,
  });

  useEffect(() => {
    const onUnauth = () => qc.setQueryData(["me"], null);
    window.addEventListener("raval:unauthorized", onUnauth);
    return () => window.removeEventListener("raval:unauthorized", onUnauth);
  }, [qc]);

  if (meta.isLoading || me.isLoading) return <FullSpin />;
  if (meta.error) return <Result status="warning" title="سرور در دسترس نیست" subTitle={errorMessage(meta.error)} extra={<Button onClick={() => location.reload()}>تلاش دوباره</Button>} />;
  if (meta.data?.firstRun) return <FirstRunPage meta={meta.data} onDone={() => { qc.invalidateQueries(); }} />;
  if (!me.data) return <LoginPage meta={meta.data!} onDone={() => qc.invalidateQueries({ queryKey: ["me"] })} />;
  if (!me.data.mfaPassed) return <MfaPage me={me.data} onDone={() => qc.invalidateQueries({ queryKey: ["me"] })} />;
  if (me.data.user.mustChangePassword) return <ChangePasswordPage forced onDone={() => qc.invalidateQueries({ queryKey: ["me"] })} />;

  const perms = new Set(me.data.permissions);
  const state: AuthState = {
    me: me.data,
    can: (p) => perms.has(p),
    canAny: (ps) => ps.some((p) => perms.has(p)),
    logout: async () => {
      await api.post("/auth/logout");
      qc.clear();
      // the tab's per-person state (the assistant's conversation) must not wait there for the next person
      try {
        sessionStorage.clear();
      } catch {
        /* storage blocked */
      }
      location.href = "/";
    },
    refresh: async () => {
      await qc.invalidateQueries({ queryKey: ["me"] });
    },
  };
  return <Ctx.Provider value={state}>{children}</Ctx.Provider>;
}

export function FullSpin() {
  return (
    <div style={{ height: "100vh", display: "grid", placeItems: "center" }}>
      <Spin size="large" />
    </div>
  );
}

function CenterCard({ title, children, width = 380 }: { title: ReactNode; children: ReactNode; width?: number }) {
  return (
    <div style={{ minHeight: "100vh", display: "grid", placeItems: "center", padding: 16 }}>
      <Card title={title} style={{ width, maxWidth: "100%" }}>
        {children}
      </Card>
    </div>
  );
}

function LoginPage({ meta, onDone }: { meta: Meta; onDone: () => void }) {
  const [loading, setLoading] = useState(false);
  const [needCode, setNeedCode] = useState(false);
  const [error, setError] = useState<string>();
  const submit = async (v: { username: string; password: string; mfaCode?: string }) => {
    setLoading(true);
    setError(undefined);
    try {
      const r = await api.post<{ status: string }>("/auth/login", v);
      if (r.status === "mfa_code_required") setNeedCode(true);
      else onDone();
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setLoading(false);
    }
  };
  return (
    <CenterCard
      title={
        <div>
          <Typography.Title level={4} style={{ margin: 0 }}>
            {meta.app.name}
          </Typography.Title>
          <Typography.Text type="secondary">{meta.org.name}</Typography.Text>
        </div>
      }
    >
      {meta.org.loginMessage && <Alert type="info" title={meta.org.loginMessage} style={{ marginBottom: 12 }} />}
      {error && <Alert type="error" title={error} style={{ marginBottom: 12 }} />}
      <Form layout="vertical" onFinish={submit} disabled={loading}>
        <Form.Item name="username" label="نام کاربری" rules={[{ required: true, message: "نام کاربری را وارد کنید" }]}>
          <Input autoFocus className="ltr" autoComplete="username" />
        </Form.Item>
        <Form.Item name="password" label="گذرواژه" rules={[{ required: true, message: "گذرواژه را وارد کنید" }]}>
          <Input.Password className="ltr" autoComplete="current-password" />
        </Form.Item>
        {needCode && (
          <Form.Item name="mfaCode" label="کد شش‌رقمی برنامهٔ احراز هویت" rules={[{ required: true }]}>
            <Input className="ltr" inputMode="numeric" maxLength={6} autoFocus />
          </Form.Item>
        )}
        <Button type="primary" htmlType="submit" block loading={loading}>
          ورود
        </Button>
        {meta.sso && (
          <Button type="link" block href="/api/auth/sso" style={{ marginTop: 8 }}>
            ورود با حساب ویندوز
          </Button>
        )}
      </Form>
      <Typography.Paragraph type="secondary" style={{ marginTop: 16, marginBottom: 0, fontSize: 12, textAlign: "center" }}>
        {meta.app.tagline} · نسخهٔ <span className="ltr">{meta.app.version}</span>
      </Typography.Paragraph>
    </CenterCard>
  );
}

function FirstRunPage({ meta, onDone }: { meta: Meta; onDone: () => void }) {
  const [loading, setLoading] = useState(false);
  const token = new URLSearchParams(location.search).get("token") ?? "";
  const submit = async (v: any) => {
    if (v.password !== v.password2) return message.error("تکرار گذرواژه یکسان نیست.");
    setLoading(true);
    try {
      await api.post("/setup/first-admin", { ...v, token: v.token ?? token });
      history.replaceState(null, "", "/");
      onDone();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setLoading(false);
    }
  };
  return (
    <CenterCard title={`راه‌اندازی نخست ${meta.app.name}`} width={460}>
      <Form layout="vertical" onFinish={submit} initialValues={{ token }} disabled={loading}>
        <Form.Item name="orgName" label="نام سازمان">
          <Input placeholder="مثلاً بانک نمونه" />
        </Form.Item>
        <Form.Item name="displayName" label="نام مدیر سامانه" rules={[{ required: true }]}>
          <Input />
        </Form.Item>
        <Form.Item name="username" label="نام کاربری مدیر" rules={[{ required: true }]}>
          <Input className="ltr" />
        </Form.Item>
        <Form.Item name="password" label="گذرواژه" rules={[{ required: true }]}>
          <Input.Password className="ltr" />
        </Form.Item>
        <Form.Item name="password2" label="تکرار گذرواژه" rules={[{ required: true }]}>
          <Input.Password className="ltr" />
        </Form.Item>
        {!token && (
          <Form.Item name="token" label="کد راه‌اندازی (از فایل setup-url.txt پوشهٔ داده‌ها)">
            <Input className="ltr" />
          </Form.Item>
        )}
        <Button type="primary" htmlType="submit" block loading={loading}>
          ساخت حساب مدیر
        </Button>
      </Form>
    </CenterCard>
  );
}

function MfaPage({ me, onDone }: { me: Me; onDone: () => void }) {
  const [setup, setSetup] = useState<{ secret: string; uri: string; qr: string }>();
  const [loading, setLoading] = useState(false);
  const start = async () => {
    const r = await api.post<{ secret: string; uri: string }>("/auth/mfa/setup");
    setSetup({ ...r, qr: await QRCode.toDataURL(r.uri, { margin: 1, width: 220 }) });
  };
  useEffect(() => {
    if (!me.user.mfaEnabled) start().catch((e) => message.error(errorMessage(e)));
  }, [me.user.mfaEnabled]);
  const submit = async (v: { code: string }) => {
    setLoading(true);
    try {
      await api.post(me.user.mfaEnabled ? "/auth/mfa/verify" : "/auth/mfa/enable", v);
      onDone();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setLoading(false);
    }
  };
  return (
    <CenterCard title="ورود دومرحله‌ای" width={420}>
      {!me.user.mfaEnabled && setup && (
        <>
          <Typography.Paragraph>سیاست امنیتی سازمان ورود دومرحله‌ای را الزامی کرده است. این کد را با برنامهٔ احراز هویت (مثل Google Authenticator) اسکن کنید.</Typography.Paragraph>
          <div style={{ textAlign: "center" }}>
            <img src={setup.qr} alt="QR" />
            <div className="ltr muted" style={{ fontSize: 12, wordBreak: "break-all" }}>
              {setup.secret}
            </div>
          </div>
        </>
      )}
      <Form layout="vertical" onFinish={submit} style={{ marginTop: 12 }}>
        <Form.Item name="code" label="کد شش‌رقمی" rules={[{ required: true }]}>
          <Input className="ltr" inputMode="numeric" maxLength={6} autoFocus />
        </Form.Item>
        <Button type="primary" htmlType="submit" block loading={loading}>
          تأیید
        </Button>
      </Form>
    </CenterCard>
  );
}

export function ChangePasswordPage({ forced, onDone }: { forced?: boolean; onDone: () => void }) {
  const [loading, setLoading] = useState(false);
  const submit = async (v: { current: string; new: string; repeat: string }) => {
    if (v.new !== v.repeat) return message.error("تکرار گذرواژه یکسان نیست.");
    setLoading(true);
    try {
      await api.post("/auth/change-password", { current: v.current, new: v.new });
      message.success("گذرواژه تغییر کرد.");
      onDone();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setLoading(false);
    }
  };
  const form = (
    <Form layout="vertical" onFinish={submit}>
      <Form.Item name="current" label="گذرواژهٔ فعلی" rules={[{ required: true }]}>
        <Input.Password className="ltr" />
      </Form.Item>
      <Form.Item name="new" label="گذرواژهٔ جدید" rules={[{ required: true }]}>
        <Input.Password className="ltr" />
      </Form.Item>
      <Form.Item name="repeat" label="تکرار گذرواژهٔ جدید" rules={[{ required: true }]}>
        <Input.Password className="ltr" />
      </Form.Item>
      <Button type="primary" htmlType="submit" loading={loading} block>
        تغییر گذرواژه
      </Button>
    </Form>
  );
  return forced ? <CenterCard title="تغییر گذرواژه الزامی است">{form}</CenterCard> : form;
}
