// «خروجی کامل» and «بازگردانی از فایل» (server: Modules/Admin/Exports.cs, Imports.cs and StagedRestore.cs;
// docs/spec/DEMO.md §2). An export is the whole server in one .ravbak file, written by a job and downloaded from the
// backups list. A file of it (or the demo package the server has) replaces everything here: uploaded and described first,
// confirmed with the word «بازگردانی» and the person's password or second-factor code, then applied when the server
// starts again — the page waits on a full-screen state meanwhile and sends everyone to the sign-in page. Both are for a
// system administrator who manages backups, in a session of their own.
import { useEffect, useRef, useState } from "react";
import { Alert, Button, Card, Descriptions, Form, Input, Modal, Progress, Result, Space, Spin, Tooltip, Typography, Upload, theme } from "antd";
import { CloudDownloadOutlined, CloudUploadOutlined, DownloadOutlined, InboxOutlined, UploadOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, apiError, errorMessage, networkError } from "@/app/api";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { Ltr, bytes, run, useRefresh } from "../shared";

/** What a restore hands over, said before it is confirmed (the CLI's `raval restore` says the same: RestoreCommand.Trust). */
const RESTORE_TRUST =
  "حساب‌ها و گذرواژه‌های این فایل جای حساب‌ها و گذرواژه‌های این سرور را می‌گیرد: هر کس این فایل را ساخته، با آن‌ها وارد این سرور می‌شود و مدیر آن است. فقط فایلی را بازگردانید که از منبعی مطمئن رسیده است.";

export interface PackageManifest {
  format: number;
  app: string;
  kind: "export" | "demo" | "backup";
  version: string;
  createdAt: string;
  jalali: string;
  keyId?: string | null;
  database: string;
  pgVersion?: string | null;
  dump: { file: string; bytes: number; sha256: string };
  blobs: { count: number; bytes: number; missing?: number };
  counts: { users: number; workspaces: number; forms: number; processes: number; cases: number; records: number; documents: number };
  organization?: string | null;
}

/** What the server says of a package put among its uploads (POST /admin/backups/import, …/import/demo). */
export interface ImportedPackage {
  id: string;
  fileName: string;
  size: number;
  sha256: string;
  uploadedAt: string;
  source: "upload" | "demo";
  manifest: PackageManifest;
  key: { situation: "sameKey" | "otherKey"; packageKeyId?: string | null; serverKeyId?: string | null };
  version: { package: string; server: string; ok: boolean };
  /** what confirms the restore: the password, the second factor's code, or nothing this server can check */
  reauth: "password" | "code" | null;
  confirmWord: string;
  /** the server is a service its recovery starts again (else it must be started by hand) */
  automaticRestart: boolean;
}

export const PACKAGE_KINDS: Record<string, string> = { export: "خروجی کامل", demo: "بستهٔ نمایشی", backup: "پشتیبان" };

/** The file of an export, downloaded with the browser (ranges: a download cut off resumes). */
export const downloadUrl = (id: string) => `/api/admin/backups/${id}/download`;

/** «خروجی کامل»: queues the export job; the list shows it and the person is told when it is ready. */
export function ExportButton() {
  const refresh = useRefresh();
  const [busy, setBusy] = useState(false);
  return (
    <Button icon={<CloudDownloadOutlined />} loading={busy}
      onClick={async () => {
        setBusy(true);
        await run(() => api.post("/admin/backups/export"), "خروجی کامل در صف قرار گرفت؛ آماده که شد در فهرست زیر دریافت‌شدنی است و خبر داده می‌شود.",
          () => refresh("admin-backups"));
        setBusy(false);
      }}>
      خروجی کامل
    </Button>
  );
}

/** «دریافت» of an export row: an icon in the backups table, its name in a tooltip and for screen readers. */
export function DownloadButton({ id }: { id: string }) {
  return (
    <Tooltip title="دریافت">
      <Button size="small" type="link" href={downloadUrl(id)} icon={<DownloadOutlined />}><span className="sr-only">دریافت</span></Button>
    </Tooltip>
  );
}

/** Streams a package to the server (up to tens of gigabytes: XMLHttpRequest for the progress bar; the body is the file). */
export function uploadPackage(file: File, onProgress: (percent: number) => void, signal?: AbortSignal): Promise<ImportedPackage> {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open("POST", `/api/admin/backups/import?fileName=${encodeURIComponent(file.name)}`);
    xhr.setRequestHeader("X-Raval-Request", "1");
    xhr.setRequestHeader("Content-Type", "application/octet-stream");
    xhr.upload.onprogress = (e) => {
      if (e.lengthComputable && e.total > 0) onProgress(Math.floor((e.loaded * 100) / e.total));
    };
    xhr.onload = () => {
      let data: any;
      try {
        data = xhr.responseText ? JSON.parse(xhr.responseText) : undefined;
      } catch {
        data = undefined;
      }
      if (xhr.status >= 200 && xhr.status < 300) resolve(data);
      else reject(apiError(xhr.status, data));
    };
    xhr.onerror = () => reject(networkError());
    xhr.onabort = () => reject(new DOMException("aborted", "AbortError"));
    signal?.addEventListener("abort", () => xhr.abort());
    xhr.send(file);
  });
}

interface Restoring {
  id: string;
  fileName: string;
  automatic: boolean;
  message: string;
}

/**
 * «بازگردانی از فایل»: the button and its dialog, then the full-screen state while the server restores. `start` opens the
 * dialog at once (the home page's «شروع سریع» links here): "demo" stages the demo package the server has.
 */
export function RestoreFromFile({ start, onClosed }: { start?: "file" | "demo"; onClosed?: () => void }) {
  const [open, setOpen] = useState<null | "file" | "demo">(start ?? null);
  const [restoring, setRestoring] = useState<Restoring | null>(null);
  const refresh = useRefresh();
  const close = () => {
    setOpen(null);
    onClosed?.();
  };
  return (
    <>
      <Button icon={<CloudUploadOutlined />} onClick={() => setOpen("file")}>بازگردانی از فایل</Button>
      {open && <RestoreDialog demo={open === "demo"} onClose={close} onRestoring={(r) => { close(); setRestoring(r); }} />}
      {restoring && <RestoringScreen restoring={restoring} onBack={() => { setRestoring(null); void refresh("admin-backups", "restore-last"); }} />}
    </>
  );
}

function RestoreDialog({ demo, onClose, onRestoring }: { demo: boolean; onClose: () => void; onRestoring: (r: Restoring) => void }) {
  const [form] = Form.useForm();
  const [info, setInfo] = useState<ImportedPackage | null>(null);
  const [percent, setPercent] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [escrow, setEscrow] = useState<{ name: string; text: string } | null>(null);
  const upload = useRef<AbortController | null>(null);

  // the demo package the server has, staged as if it had been uploaded
  useEffect(() => {
    if (!demo) return;
    let gone = false;
    setBusy(true);
    api.post<ImportedPackage>("/admin/backups/import/demo")
      .then((r) => { if (!gone) setInfo(r); }, (e) => { if (!gone) setError(errorMessage(e)); })
      .finally(() => { if (!gone) setBusy(false); });
    return () => { gone = true; };
  }, [demo]);
  useEffect(() => () => upload.current?.abort(), []);

  const send = async (file: File) => {
    setError(null);
    setPercent(0);
    const abort = new AbortController();
    upload.current = abort;
    try {
      setInfo(await uploadPackage(file, setPercent, abort.signal));
    } catch (e: any) {
      if (e?.name !== "AbortError") setError(errorMessage(e));
    } finally {
      upload.current = null;
      setPercent(null);
    }
  };

  const cancel = () => {
    upload.current?.abort();
    // the uploaded file is not kept for nothing
    if (info) void api.del(`/admin/backups/import/${info.id}`).catch(() => undefined);
    onClose();
  };

  const submit = async (v: { confirm: string; secret?: string; passphrase?: string }) => {
    if (!info) return;
    setBusy(true);
    setError(null);
    try {
      const r = await api.post<{ restarting: boolean; automatic: boolean; message: string }>(`/admin/backups/import/${info.id}/restore`, {
        confirm: v.confirm,
        password: info.reauth === "password" ? v.secret : undefined,
        code: info.reauth === "code" ? v.secret?.trim() : undefined,
        escrow: escrow?.text,
        passphrase: escrow ? v.passphrase : undefined,
      });
      onRestoring({ id: info.id, fileName: info.fileName, automatic: r.automatic, message: r.message });
    } catch (e) {
      setError(errorMessage(e));
      setBusy(false);
    }
  };

  return (
    <Modal open title="بازگردانی از فایل" width={720} onCancel={cancel} maskClosable={false} destroyOnHidden
      footer={info ? [
        <Button key="cancel" onClick={cancel} disabled={busy}>انصراف</Button>,
        <Button key="ok" type="primary" danger loading={busy} disabled={!info.reauth} onClick={() => form.submit()}>بازگردانی</Button>,
      ] : [<Button key="cancel" onClick={cancel}>انصراف</Button>]}>
      {error && <Alert type="error" showIcon style={{ marginBottom: 12 }} title={error} />}
      {!info && !demo && (
        percent === null ? (
          <Upload.Dragger accept=".ravbak" multiple={false} showUploadList={false}
            beforeUpload={(f) => { void send(f); return Upload.LIST_IGNORE; }}>
            <p className="ant-upload-drag-icon"><InboxOutlined /></p>
            <p className="ant-upload-text">فایل خروجی کامل (<Ltr>.ravbak</Ltr>) را اینجا بکشید یا برای انتخاب کلیک کنید</p>
            <p className="ant-upload-hint">پیش از هر کاری محتوای فایل نشان داده می‌شود.</p>
          </Upload.Dragger>
        ) : (
          <div>
            <Typography.Paragraph>در حال بارگذاری…</Typography.Paragraph>
            <Progress percent={percent} />
          </div>
        )
      )}
      {!info && demo && busy && <Spin />}
      {info && (
        <>
          <PackageSummary info={info} />
          <KeySituation info={info} />
          <Alert type="error" showIcon style={{ marginBottom: 12 }} title="همهٔ داده‌ها و فایل‌های این سرور با محتوای این فایل جایگزین می‌شود."
            description={(
              <>
                <div>{RESTORE_TRUST}</div>
                <div>سرور دوباره راه‌اندازی می‌شود و همه باید دوباره وارد شوند. پایگاه دادهٔ کنونی با نام دیگری کنار نگه داشته می‌شود.</div>
              </>
            )} />
          <Form form={form} name="packageRestore" layout="vertical" onFinish={submit} disabled={busy}>
            {info.key.situation === "otherKey" && (
              <Card size="small" title="فایل امانی کلید اصلی بسته (اختیاری)" style={{ marginBottom: 12 }}>
                <Space wrap>
                  <Upload accept=".json,application/json" maxCount={1} showUploadList={false}
                    beforeUpload={(f) => { void f.text().then((text) => setEscrow({ name: f.name, text })); return false; }}>
                    <Button icon={<UploadOutlined />}>انتخاب فایل امانی</Button>
                  </Upload>
                  {escrow && <Ltr>{escrow.name}</Ltr>}
                  {escrow && <Button size="small" type="link" onClick={() => setEscrow(null)}>کنار گذاشتن</Button>}
                </Space>
                {escrow && (
                  <Form.Item name="passphrase" label="گذرواژهٔ فایل امانی" style={{ marginTop: 12, marginBottom: 0 }}
                    rules={[{ required: true, message: "گذرواژهٔ فایل امانی را وارد کنید." }]}>
                    <Input.Password autoComplete="off" />
                  </Form.Item>
                )}
              </Card>
            )}
            <Form.Item name="confirm" label={`برای تأیید، واژهٔ «${info.confirmWord}» را بنویسید`}
              rules={[{ validator: (_, v) => ((v ?? "").trim() === info.confirmWord ? Promise.resolve() : Promise.reject(new Error(`واژهٔ «${info.confirmWord}» را بنویسید.`))) }]}>
              <Input autoComplete="off" />
            </Form.Item>
            {info.reauth === "password" && (
              <Form.Item name="secret" label="گذرواژهٔ حساب شما" rules={[{ required: true, message: "گذرواژهٔ حساب را وارد کنید." }]}>
                <Input.Password autoComplete="current-password" />
              </Form.Item>
            )}
            {info.reauth === "code" && (
              <Form.Item name="secret" label="کد ورود دومرحله‌ای (یا یک کد بازیابی)" rules={[{ required: true, message: "کد را وارد کنید." }]}>
                <Input className="ltr" autoComplete="one-time-code" />
              </Form.Item>
            )}
            {!info.reauth && (
              <Alert type="warning" showIcon title="گذرواژهٔ حساب شما اینجا بررسی‌شدنی نیست؛ برای بازگردانی، ورود دومرحله‌ای را فعال کنید." />
            )}
          </Form>
        </>
      )}
    </Modal>
  );
}

/** What the package holds, from its manifest: kind, organisation, when, version, counts and attachments. */
function PackageSummary({ info }: { info: ImportedPackage }) {
  const m = info.manifest;
  const c = m.counts;
  return (
    <Descriptions size="small" column={1} bordered style={{ marginBottom: 12 }}
      items={[
        { key: "file", label: "فایل", children: <Ltr>{info.fileName}</Ltr> },
        { key: "kind", label: "نوع", children: PACKAGE_KINDS[m.kind] ?? m.kind },
        ...(m.organization ? [{ key: "org", label: "سازمان", children: m.organization }] : []),
        { key: "at", label: "زمان ساخت", children: formatJalali(m.createdAt, true) },
        {
          key: "version",
          label: "نسخه",
          children: (
            <>
              <Ltr>{m.version}</Ltr>
              {m.version !== info.version.server && (
                <span className="muted"> (این سرور <Ltr>{info.version.server}</Ltr>؛ پایگاه داده پس از بازگردانی به‌روز می‌شود)</span>
              )}
            </>
          ),
        },
        {
          key: "counts",
          label: "محتوا",
          children: `${faNum(c.users)} کاربر، ${faNum(c.workspaces)} فضای کاری، ${faNum(c.forms)} فرم، ${faNum(c.processes)} فرایند، ` +
            `${faNum(c.cases)} پرونده، ${faNum(c.records)} رکورد، ${faNum(c.documents)} سند`,
        },
        { key: "blobs", label: "فایل‌های پیوست", children: `${faNum(m.blobs.count)} فایل (${bytes(m.blobs.bytes)})` },
        { key: "size", label: "اندازهٔ فایل", children: bytes(info.size) },
      ]} />
  );
}

/** The master key the package was written with: this server's, or another one (its escrow is then asked for). */
function KeySituation({ info }: { info: ImportedPackage }) {
  if (info.key.situation === "sameKey")
    return <Alert type="success" showIcon style={{ marginBottom: 12 }} title="با کلید اصلی همین سرور نوشته شده است: رمزهای ذخیره‌شده خوانده می‌شوند." />;
  return (
    <Alert type="warning" showIcon style={{ marginBottom: 12 }}
      title={<>با کلید اصلی دیگری نوشته شده است (شناسهٔ <Ltr>{info.key.packageKeyId ?? "نامعلوم"}</Ltr>).</>}
      description={info.manifest.kind === "demo"
        ? "رمزهای ذخیره‌شدهٔ بسته خوانده نمی‌شوند و رویدادهای ممیزی بستهٔ نمایشی کنار گذاشته می‌شوند."
        : "بدون فایل امانی آن کلید، رمزهای ذخیره‌شده (ایمیل، پیامک، Active Directory، هوش مصنوعی و ورود دومرحله‌ای) باید دوباره وارد شوند و رویدادهای ممیزی بسته جدا نگه داشته می‌شوند. با فایل امانی، کلید بسته به کار گرفته می‌شود."} />
  );
}

/** How the full-screen state waits, replaceable in tests: how often it looks and where it goes once the restore is done. */
export const restoreScreen = {
  pollMs: 2000,
  signIn: () => window.location.assign("/?restored=1"),
};

type RestoreCheck = { kind: "down" } | { kind: "waiting" } | { kind: "restored" } | { kind: "failed"; error: string };

/**
 * One look at the server: /api/health (anonymous) first; once it answers, what became of the restore. The restored
 * database knows no session of before, so a refusal means it went through; the outcome of a failed one is read while the
 * session still works (the database it would have replaced is still the live one).
 */
export async function checkRestore(id: string): Promise<RestoreCheck> {
  try {
    const health = await fetch("/api/health", { cache: "no-store" });
    if (!health.ok) return { kind: "down" };
    const r = await fetch("/api/admin/backups/restore/last", { cache: "no-store", credentials: "same-origin", headers: { Accept: "application/json" } });
    if (r.status === 401 || r.status === 403) return { kind: "restored" };
    if (!r.ok) return { kind: "waiting" };
    const d = JSON.parse(await r.text());
    // still waiting for the server to stop (or, not a service, to be started again)
    if (d?.pending || d?.last?.id !== id) return { kind: "waiting" };
    return d.last.ok ? { kind: "restored" } : { kind: "failed", error: d.last.error ?? "بازگردانی انجام نشد." };
  } catch {
    return { kind: "down" };
  }
}

/** «در حال بازگردانی…» over the whole page until the server is back: then the sign-in page, or the error of a failed one. */
export function RestoringScreen({ restoring, onBack }: { restoring: Restoring; onBack: () => void }) {
  const { token } = theme.useToken();
  const [phase, setPhase] = useState<"stopping" | "down" | "failed">("stopping");
  const [error, setError] = useState("");
  useEffect(() => {
    let done = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const tick = async () => {
      const check = await checkRestore(restoring.id);
      if (done) return;
      if (check.kind === "restored") {
        done = true;
        restoreScreen.signIn();
        return;
      }
      if (check.kind === "failed") {
        done = true;
        setError(check.error);
        setPhase("failed");
        return;
      }
      if (check.kind === "down") setPhase("down");
      timer = setTimeout(tick, restoreScreen.pollMs);
    };
    timer = setTimeout(tick, restoreScreen.pollMs);
    return () => {
      done = true;
      clearTimeout(timer);
    };
  }, [restoring.id]);
  return (
    <div role="dialog" aria-modal="true" aria-label="در حال بازگردانی"
      style={{ position: "fixed", inset: 0, zIndex: 2000, background: token.colorBgContainer, display: "flex", alignItems: "center", justifyContent: "center", padding: 24 }}>
      {phase === "failed" ? (
        <Result status="error" title="بازگردانی انجام نشد" subTitle={<><div>{error}</div><div className="muted">پایگاه دادهٔ پیشین سر جای خود ماند.</div></>}
          extra={<Button type="primary" onClick={onBack}>بازگشت</Button>} />
      ) : (
        <Space orientation="vertical" align="center" size="large" style={{ maxWidth: 560, textAlign: "center" }}>
          <Spin size="large" />
          <Typography.Title level={3} style={{ margin: 0 }}>در حال بازگردانی…</Typography.Title>
          <Ltr>{restoring.fileName}</Ltr>
          <Typography.Paragraph style={{ margin: 0 }}>{restoring.message}</Typography.Paragraph>
          <Typography.Text type="secondary">
            {phase === "stopping" ? "سرور در حال ایستادن است…" : "سرور در دسترس نیست؛ بازگردانی در جریان است. این صفحه را نبندید."}
          </Typography.Text>
        </Space>
      )}
    </div>
  );
}

const recent = (at?: string | null) => !!at && Date.now() - new Date(at).getTime() < 7 * 24 * 3600 * 1000;

const SECRETS_UNREADABLE = "برخی رمزهای ذخیره‌شده با کلید اصلی باز نمی‌شوند و باید دوباره وارد شوند.";

/** What the last restore says of the stored secrets: asked again when the restored database holds secrets the key in use
 * cannot open (the server's `unreadableSecrets`, asked of the live database also when a restore cut off after the swap is
 * finished at the next start), whatever the key plan — so not after a package that holds none (a demo). A package of
 * another master key whose answer is not known (null, or a restore by an earlier version) is taken as so. */
const secretsNotice = (last: { keyPlan?: string; unreadableSecrets?: boolean | null }) =>
  last.keyPlan === "foreign"
    ? last.unreadableSecrets !== false ? "با کلید اصلی دیگری نوشته شده بود: رمزهای ذخیره‌شده را دوباره وارد کنید." : null
    : last.unreadableSecrets === true ? SECRETS_UNREADABLE : null;

/** What the outcome restored: a backup (`raval restore` of a backup folder or dump) or a file (a package). */
const restoreOf = (last: { source?: string }) => last.source === "backup" ? "بازگردانی پشتیبان" : "بازگردانی از فایل";

/** The last restore from a file (the server keeps it in <data>/restore/last.json, the database being replaced) and one waiting. */
export function LastRestore() {
  const q = useQuery({ queryKey: ["restore-last"], queryFn: () => api.get<any>("/admin/backups/restore/last") });
  const last = q.data?.last;
  const pending = q.data?.pending;
  return (
    <>
      {pending && (
        <Alert type="info" showIcon style={{ marginBottom: 8 }}
          title={<>بازگردانی «<Ltr>{pending.fileName}</Ltr>» در انتظار راه‌اندازی دوبارهٔ سرور است.</>} />
      )}
      {last && !last.ok && (
        <Alert type="error" showIcon style={{ marginBottom: 8 }} title={`آخرین ${restoreOf(last)} انجام نشد؛ پایگاه دادهٔ پیشین سر جای خود ماند.`}
          description={(
            <>
              <div>{last.error}</div>
              <div className="muted">
                {last.fileName && <><Ltr>{last.fileName}</Ltr> · </>}
                {formatJalali(last.at, true)}
                {last.requestedBy?.name && ` · ${last.requestedBy.name}`}
              </div>
            </>
          )} />
      )}
      {last?.ok && recent(last.at) && (
        <Alert type="success" showIcon closable style={{ marginBottom: 8 }}
          title={<>{restoreOf(last)} «<Ltr>{last.fileName}</Ltr>» در {formatJalali(last.at, true)} انجام شد.</>}
          description={(
            <>
              {secretsNotice(last) && <div>{secretsNotice(last)}</div>}
              {/* earlier versions put the notice among the warnings */}
              {((last.warnings ?? []) as string[]).filter((w) => w !== SECRETS_UNREADABLE).map((w) => <div key={w}>{w}</div>)}
              {last.before && <div className="muted">پایگاه دادهٔ پیشین: <Ltr>{last.before}</Ltr></div>}
            </>
          )} />
      )}
    </>
  );
}
