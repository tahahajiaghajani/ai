import { createContext, useContext, useEffect, useState, type ReactNode } from "react";
import { useQuery, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { Alert, Button, Card, Form, Input, Result, Space, Spin, Typography, message } from "antd";
import { CopyOutlined, DownloadOutlined } from "@ant-design/icons";
import QRCode from "qrcode";
import { faNum } from "@/lib/persian";
import { api, ApiError, errorMessage } from "./api";
import { isWeb, setEdition } from "./edition";
import { isStarting } from "./queryClient";
import { DemoQuickSignIn } from "./demo/DemoQuickSignIn";
import { BrandLockup } from "./Brand";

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
  /** the security policy demands two-step sign-in of this person (it cannot be switched off) */
  mfaRequired?: boolean;
  /** within the policy's warning days: when the password of this (local) account expires */
  passwordExpiresAt?: string | null;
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
  /** "server": a server of the organisation's own; "web": the web edition on a cloud host (docs/spec/WEB.md) */
  edition?: "server" | "web";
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
  const meta = useQuery({
    queryKey: ["meta"],
    queryFn: async () => {
      const m = await api.get<Meta>("/meta");
      // known before any page is rendered: this waits for it
      setEdition(m.edition);
      return m;
    },
    retry: (n, e) => n < (isStarting(e) ? 40 : 2),
  });
  const me = useQuery({
    queryKey: ["me"],
    queryFn: async () => {
      try {
        return await api.get<Me>("/auth/me");
      } catch (e) {
        // no session, or one the network policy does not let work from here: the login page, where sign-in says why
        if (e instanceof ApiError && (e.status === 401 || e.code === "network_not_allowed")) return null;
        throw e;
      }
    },
    retry: (n, e) => isStarting(e) && n < 40,
  });

  useEffect(() => {
    const onUnauth = () => qc.setQueryData(["me"], null);
    window.addEventListener("raval:unauthorized", onUnauth);
    return () => window.removeEventListener("raval:unauthorized", onUnauth);
  }, [qc]);

  if (meta.isLoading || me.isLoading) return <FullSpin tip={isStarting(meta.failureReason ?? me.failureReason) ? "در حال آماده‌سازی سامانه…" : undefined} />;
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
    logout: () => signOut(qc),
    refresh: async () => {
      await qc.invalidateQueries({ queryKey: ["me"] });
    },
  };
  return <Ctx.Provider value={state}>{children}</Ctx.Provider>;
}

/** Signs out and starts over at the login page: from the app, and from the steps a session must pass first. */
export async function signOut(qc?: QueryClient): Promise<void> {
  try {
    await api.post("/auth/logout");
  } catch {
    /* the session may have ended already: the login page is where this goes either way */
  }
  qc?.clear();
  // the tab's per-person state (the assistant's conversation) must not wait there for the next person
  try {
    sessionStorage.clear();
  } catch {
    /* storage blocked */
  }
  location.href = "/";
}

/** «خروج» on the pages a session must pass before the app (no phone at hand, the wrong account on a shared PC). */
function SignOutLink() {
  const qc = useQueryClient();
  return (
    <Button type="link" block style={{ marginTop: 8 }} onClick={() => signOut(qc)}>
      خروج
    </Button>
  );
}

export function FullSpin({ tip }: { tip?: string }) {
  return (
    <div style={{ height: "100vh", display: "grid", placeContent: "center", justifyItems: "center", gap: 16 }}>
      <Spin size="large" />
      {tip && <Typography.Text type="secondary" role="status">{tip}</Typography.Text>}
    </div>
  );
}

/**
 * The pages before the app (sign-in, first run, two-step sign-in, a new password): a gradient brand panel — the brand's
 * Persian lockup, which the heading's hidden text names, and the app's one line — beside the page's card, and what goes
 * under the card (`below`). Styles: brand.css.
 */
function CenterCard({ title, children, width = 400, below }: { title: ReactNode; children: ReactNode; width?: number; below?: ReactNode }) {
  // read before any of these pages shows (AuthProvider waits for it)
  const app = useQueryClient().getQueryData<Meta>(["meta"])?.app;
  const name = app?.name ?? document.title;
  return (
    <div className="raval-signin">
      <aside className="raval-signin-brand">
        <div className="raval-signin-brand-inner">
          <h1 className="raval-signin-name">
            <BrandLockup />
            <span className="sr-only">{name}</span>
          </h1>
          {app?.tagline && <p className="raval-signin-tagline">{app.tagline}</p>}
        </div>
      </aside>
      <main className="raval-signin-main">
        <Card title={title} className="raval-signin-card" style={{ width }}>
          {children}
        </Card>
        {below && <div className="raval-signin-below" style={{ width }}>{below}</div>}
      </main>
    </div>
  );
}

/** The field of a second factor: the six digits of the authenticator app or, once the person says they cannot reach
 *  the app, one of their recovery codes (the server tells the two apart). */
function SecondFactorItem({ name, recovery }: { name: string; recovery: boolean }) {
  return recovery ? (
    <Form.Item key="recovery" name={name} label="کد بازیابی" rules={[{ required: true, message: "کد بازیابی را وارد کنید" }]}>
      <Input className="ltr" placeholder="XXXXX-XXXXX-XXXXX" maxLength={23} autoComplete="off" autoFocus />
    </Form.Item>
  ) : (
    <Form.Item key="app" name={name} label="کد شش‌رقمی برنامهٔ احراز هویت" rules={[{ required: true, message: "کد را وارد کنید" }]}>
      <Input className="ltr" inputMode="numeric" maxLength={6} autoComplete="one-time-code" autoFocus />
    </Form.Item>
  );
}

function RecoveryToggle({ recovery, onChange }: { recovery: boolean; onChange: (recovery: boolean) => void }) {
  return (
    <Button type="link" size="small" style={{ padding: 0, marginBottom: 12 }} onClick={() => onChange(!recovery)}>
      {recovery ? "کد برنامهٔ احراز هویت را وارد می‌کنم" : "برنامهٔ احراز هویت در دسترس نیست (کد بازیابی)"}
    </Button>
  );
}

/** After a sign-in with a recovery code: how many are left, and what to do next. */
function recoveryWarning(left?: number | null) {
  if (left === undefined || left === null) return;
  message.warning({
    content: left > 0
      ? `با کد بازیابی وارد شدید؛ ${faNum(left)} کد دیگر مانده است. اگر برنامهٔ احراز هویت را ندارید، در «حساب من» آن را جایگزین کنید.`
      : "با آخرین کد بازیابی وارد شدید؛ در «حساب من» برنامهٔ احراز هویت را جایگزین کنید و کدهای تازه بسازید.",
    duration: 12,
  });
}

/** The notice of a restore from a file («?restored=1», where the page that waited for it sends everyone), taken off the address. */
function takeRestoredNotice(): boolean {
  const params = new URLSearchParams(location.search);
  if (!params.has("restored")) return false;
  params.delete("restored");
  history.replaceState(history.state, "", location.pathname + (params.size ? `?${params}` : "") + location.hash);
  return true;
}

function LoginPage({ meta, onDone }: { meta: Meta; onDone: () => void }) {
  const [restored] = useState(takeRestoredNotice);
  const [form] = Form.useForm();
  const [loading, setLoading] = useState(false);
  const [needCode, setNeedCode] = useState(false);
  const [recovery, setRecovery] = useState(false);
  const [error, setError] = useState<string>();
  const submit = async (v: { username: string; password: string; mfaCode?: string }) => {
    setLoading(true);
    setError(undefined);
    try {
      const r = await api.post<{ status: string; recoveryCodesLeft?: number | null }>("/auth/login", v);
      if (r.status === "mfa_code_required") setNeedCode(true);
      else {
        recoveryWarning(r.recoveryCodesLeft);
        onDone();
      }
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
            ورود به {meta.app.name}
          </Typography.Title>
          <Typography.Text type="secondary">{meta.org.name}</Typography.Text>
        </div>
      }
      // under the form card: the quick sign-in of demo mode (docs/spec/DEMO.md §3); it renders nothing while the mode is off
      below={<DemoQuickSignIn onDone={onDone} />}
    >
      {meta.org.loginMessage && <Alert type="info" title={meta.org.loginMessage} style={{ marginBottom: 12 }} />}
      {restored && <Alert type="success" showIcon title="بازگردانی از فایل انجام شد؛ دوباره وارد شوید." style={{ marginBottom: 12 }} />}
      {error && <Alert type="error" title={error} style={{ marginBottom: 12 }} />}
      <Form form={form} layout="vertical" onFinish={submit} disabled={loading}>
        <Form.Item name="username" label="نام کاربری" rules={[{ required: true, message: "نام کاربری را وارد کنید" }]}>
          <Input autoFocus className="ltr" autoComplete="username" autoCapitalize="none" autoCorrect="off" spellCheck={false} />
        </Form.Item>
        <Form.Item name="password" label="گذرواژه" rules={[{ required: true, message: "گذرواژه را وارد کنید" }]}>
          <Input.Password className="ltr" autoComplete="current-password" />
        </Form.Item>
        {needCode && (
          <>
            <SecondFactorItem name="mfaCode" recovery={recovery} />
            <RecoveryToggle recovery={recovery} onChange={(r) => { form.setFieldValue("mfaCode", undefined); setRecovery(r); }} />
          </>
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
        نسخهٔ <span className="ltr">{meta.app.version}</span>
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
          <Input className="ltr" autoCapitalize="none" autoCorrect="off" spellCheck={false} />
        </Form.Item>
        <Form.Item name="password" label="گذرواژه" rules={[{ required: true }]}>
          <Input.Password className="ltr" />
        </Form.Item>
        <Form.Item name="password2" label="تکرار گذرواژه" rules={[{ required: true }]}>
          <Input.Password className="ltr" />
        </Form.Item>
        {!token && (
          <Form.Item name="token" label={isWeb() ? <span>کد راه‌اندازی (متغیر <span className="ltr">SETUP_TOKEN</span> در Vercel)</span> : "کد راه‌اندازی (از فایل setup-url.txt پوشهٔ داده‌ها)"}>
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

/** A code, sent to <paramref name="path"/> ({code}): six digits of the app or, with <paramref name="allowRecovery"/>,
 *  a recovery code. */
function CodeForm<T = unknown>({ path, onDone, submitText = "تأیید", allowRecovery }: {
  path: string; onDone: (result: T) => void; submitText?: string; allowRecovery?: boolean;
}) {
  const [form] = Form.useForm();
  const [loading, setLoading] = useState(false);
  const [recovery, setRecovery] = useState(false);
  const submit = async (v: { code: string }) => {
    setLoading(true);
    try {
      onDone(await api.post<T>(path, v));
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setLoading(false);
    }
  };
  return (
    <Form form={form} layout="vertical" onFinish={submit} style={{ marginTop: 12 }}>
      <SecondFactorItem name="code" recovery={recovery} />
      {allowRecovery && <RecoveryToggle recovery={recovery} onChange={(r) => { form.setFieldValue("code", undefined); setRecovery(r); }} />}
      <Button type="primary" htmlType="submit" block loading={loading}>
        {submitText}
      </Button>
    </Form>
  );
}

/** A new authenticator secret from <paramref name="path"/> (enrolment, or a replacement app), as a QR code and text. */
export function AuthenticatorQr({ path }: { path: string }) {
  const [setup, setSetup] = useState<{ secret: string; qr: string }>();
  useEffect(() => {
    api.post<{ secret: string; uri: string }>(path)
      .then(async (r) => setSetup({ secret: r.secret, qr: await QRCode.toDataURL(r.uri, { margin: 1, width: 220 }) }))
      .catch((e) => message.error(errorMessage(e)));
  }, [path]);
  return setup ? (
    <div style={{ textAlign: "center" }}>
      <img src={setup.qr} alt="QR" />
      <div className="ltr muted" style={{ fontSize: 12, wordBreak: "break-all" }}>
        {setup.secret}
      </div>
    </div>
  ) : (
    <div style={{ textAlign: "center" }}>
      <Spin />
    </div>
  );
}

/** Recovery codes, shown this once: copied or saved to a file, then «کدها را نگه داشتم». */
export function RecoveryCodesView({ codes, onDone }: { codes: string[]; onDone: () => void }) {
  const text = codes.join("\n");
  const save = () => {
    const url = URL.createObjectURL(new Blob([`${text}\n`], { type: "text/plain" }));
    const a = document.createElement("a");
    a.href = url;
    a.download = "raval-recovery-codes.txt";
    a.click();
    URL.revokeObjectURL(url);
  };
  return (
    <div>
      <Alert type="warning" showIcon style={{ marginBottom: 12 }} title="کدهای بازیابی را جای امنی نگه دارید؛ دیگر نشان داده نمی‌شوند."
        description="اگر برنامهٔ احراز هویت در دسترس نباشد، هر کد یک بار به جای کد شش‌رقمی کار می‌کند." />
      <div className="ltr" style={{ display: "grid", gridTemplateColumns: "repeat(2, minmax(0, 1fr))", gap: 6, marginBottom: 12, textAlign: "center" }}>
        {codes.map((c) => (
          <Typography.Text key={c} code>{c}</Typography.Text>
        ))}
      </div>
      <Space wrap>
        <Button icon={<CopyOutlined />} onClick={() => navigator.clipboard?.writeText(text).then(() => message.success("رونوشت شد."))}>رونوشت</Button>
        <Button icon={<DownloadOutlined />} onClick={save}>ذخیره در فایل</Button>
        <Button type="primary" onClick={onDone}>کدها را نگه داشتم</Button>
      </Space>
    </div>
  );
}

/** Enrolment in two-step sign-in: a new secret as a QR code (and text), then a code of the app proves it; the first
 *  recovery codes are shown before it is done. */
export function MfaEnrolment({ onDone, intro }: { onDone: () => void; intro?: ReactNode }) {
  const [codes, setCodes] = useState<string[]>();
  if (codes) return <RecoveryCodesView codes={codes} onDone={onDone} />;
  return (
    <>
      {intro}
      <AuthenticatorQr path="/auth/mfa/setup" />
      <CodeForm<{ recoveryCodes?: string[] }> path="/auth/mfa/enable" onDone={(r) => (r?.recoveryCodes?.length ? setCodes(r.recoveryCodes) : onDone())} />
    </>
  );
}

function MfaPage({ me, onDone }: { me: Me; onDone: () => void }) {
  return (
    <CenterCard title="ورود دومرحله‌ای" width={420}>
      {me.user.mfaEnabled ? (
        <>
          <Typography.Paragraph>کد شش‌رقمی برنامهٔ احراز هویت را وارد کنید.</Typography.Paragraph>
          <CodeForm<{ recoveryCodesLeft?: number | null }> path="/auth/mfa/verify" allowRecovery
            onDone={(r) => { recoveryWarning(r?.recoveryCodesLeft); onDone(); }} />
        </>
      ) : (
        <MfaEnrolment
          onDone={onDone}
          intro={<Typography.Paragraph>سیاست امنیتی سازمان ورود دومرحله‌ای را الزامی کرده است. این کد را با برنامهٔ احراز هویت (مثل Google Authenticator) اسکن کنید.</Typography.Paragraph>}
        />
      )}
      <SignOutLink />
    </CenterCard>
  );
}

export function ChangePasswordPage({ forced, onDone }: { forced?: boolean; onDone: () => void }) {
  const [form] = Form.useForm();
  const [loading, setLoading] = useState(false);
  const submit = async (v: { current: string; new: string; repeat: string }) => {
    if (v.new !== v.repeat) return message.error("تکرار گذرواژه یکسان نیست.");
    setLoading(true);
    try {
      await api.post("/auth/change-password", { current: v.current, new: v.new });
      message.success("گذرواژه تغییر کرد.");
      // the typed passwords do not stay on the page
      form.resetFields();
      onDone();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setLoading(false);
    }
  };
  const body = (
    <Form form={form} layout="vertical" onFinish={submit}>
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
  return forced ? (
    <CenterCard title="تغییر گذرواژه الزامی است">
      <Typography.Paragraph type="secondary">گذرواژهٔ شما بازنشانی شده یا عمرش تمام شده است؛ برای ادامه گذرواژهٔ تازه‌ای بگذارید.</Typography.Paragraph>
      {body}
      <SignOutLink />
    </CenterCard>
  ) : body;
}
