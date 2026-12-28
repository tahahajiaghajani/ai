import { useMemo, useState } from "react";
import { useNavigate, useParams } from "react-router";
import { Alert, Button, Card, Input, Modal, Result, Space, Spin, Tabs, Tag, Typography, Upload, message } from "antd";
import { FileSearchOutlined, InboxOutlined, SaveOutlined, SendOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied } from "@/components/AccessDenied";
import { NotFound } from "@/components/NotFound";
import { FormRenderer, validateForm, type FormErrors } from "@/components/forms/FormRenderer";
import { useFormContext } from "@/components/forms/context";
import { fieldByKey, type FieldStates, type FormSchema } from "@/components/forms/schema";
import { formatValue } from "@/components/forms/format";
import { faNum } from "@/lib/persian";
import { fieldErrors, type FormSummary } from "./api";
import { withoutStatus, workflowView } from "./workflow/model";

interface ByKey {
  form: FormSummary;
  version: number;
  schema: FormSchema;
  fieldAccess: FieldStates;
  canSubmit: boolean;
  allowDraft: boolean;
}

/** Filling a published form: validation in the browser and again on the server, drafts, fill from a document. */
export function FillPage() {
  const { key } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const def = useQuery({ queryKey: ["form-by-key", key], queryFn: () => api.get<ByKey>(`/forms/by-key/${key}`) });
  const [data, setData] = useState<Record<string, any>>({});
  const [errors, setErrors] = useState<FormErrors>({});
  const [saving, setSaving] = useState<"draft" | "submitted" | null>(null);
  const [done, setDone] = useState<{ id: string; number?: string } | null>(null);
  const [extracting, setExtracting] = useState(false);
  // the person and the day the form's expressions read (as the server reads them when it saves)
  const { context } = useFormContext(def.data?.schema);
  // a form with a workflow: a new record starts in its initial status (shown, not chosen)
  const shown = useMemo(() => (def.data ? workflowView(def.data.schema, def.data.fieldAccess, true) : null), [def.data]);

  if (def.isLoading) return <div className="page"><Spin /></div>;
  if (def.error || !def.data || !shown) return (def.error as any)?.status === 404 ? <NotFound /> : <div className="page"><Alert type="error" title={errorMessage(def.error)} /></div>;
  const d = { ...def.data, schema: shown.schema, fieldAccess: shown.states ?? def.data.fieldAccess };
  const settings = d.schema.settings ?? {};

  if (!d.canSubmit)
    return <div className="page"><AccessDenied securableId={d.form.securableId} title={d.form.title} subTitle="اجازهٔ ثبت در این فرم را ندارید." extra={<Button onClick={() => nav(-1)}>بازگشت</Button>} /></div>;

  if (done)
    return (
      <div className="page">
        <Result
          status="success"
          title="ثبت شد"
          subTitle={done.number ? <span>شمارهٔ پیگیری: <Tag className="ltr" style={{ fontSize: 15 }}>{done.number}</Tag></span> : "اطلاعات شما ثبت شد."}
          extra={[
            <Button key="v" type="primary" onClick={() => nav(`/forms/${d.form.id}/records/${done.id}`)}>مشاهدهٔ ثبت</Button>,
            <Button key="n" onClick={() => { setData({}); setErrors({}); setDone(null); }}>ثبت دیگر</Button>,
            <Button key="m" onClick={() => nav("/forms")}>فرم‌های من</Button>,
          ]}
        />
      </div>
    );

  const save = async (status: "draft" | "submitted") => {
    if (status === "submitted") {
      const errs = validateForm(d.schema, data, d.fieldAccess, { context });
      setErrors(errs);
      if (Object.keys(errs).length > 0) {
        message.error(`${faNum(Object.keys(errs).length)} مورد نیاز به اصلاح دارد.`);
        return;
      }
    }
    setSaving(status);
    try {
      const r = await api.post<{ id: string; number?: string }>(`/forms/${d.form.id}/records`, { data, status });
      qc.invalidateQueries({ queryKey: ["forms-mine"] });
      if (status === "draft") {
        message.success("پیش‌نویس ذخیره شد.");
        nav(`/forms/${d.form.id}/records/${r.id}?edit=1`);
      } else setDone(r);
    } catch (e) {
      const fe = fieldErrors(e);
      if (fe) {
        setErrors(fe);
        message.error(Object.entries(fe).map(([k, m]) => (k === "_" || fieldByKey(d.schema, k) ? m : `${k}: ${m}`)).slice(0, 3).join(" "));
      } else message.error(errorMessage(e));
    } finally {
      setSaving(null);
    }
  };

  return (
    <div className="page">
      <PageHeader
        title={d.form.title}
        subtitle={d.form.description ?? d.form.workspaceName}
        actions={<Button icon={<FileSearchOutlined />} onClick={() => setExtracting(true)}>پر کردن از سند</Button>}
      />
      <Card>
        <FormRenderer schema={d.schema} value={data} onChange={(v) => { setData(v); if (Object.keys(errors).length) setErrors(validateForm(d.schema, v, d.fieldAccess, { context })); }}
          errors={errors} fieldStates={d.fieldAccess} formId={d.form.id} version={d.version} newRecord />
        <Space style={{ marginTop: 8 }}>
          <Button type="primary" icon={<SendOutlined />} loading={saving === "submitted"} onClick={() => save("submitted")}>{settings.submitLabel || "ثبت"}</Button>
          {d.allowDraft && <Button icon={<SaveOutlined />} loading={saving === "draft"} onClick={() => save("draft")}>ذخیرهٔ پیش‌نویس</Button>}
        </Space>
      </Card>
      <ExtractModal open={extracting} onClose={() => setExtracting(false)} formId={d.form.id} schema={d.schema}
        onValues={(values) => { setData((cur) => ({ ...cur, ...withoutStatus(d.schema, values) })); setExtracting(false); }} />
    </div>
  );
}

interface Extracted { values: Record<string, any>; source: "ai" | "rules" | "ai+rules" | "none"; warnings: string[]; filled: string[] }

const SOURCE_LABEL: Record<string, string> = { ai: "هوش مصنوعی", rules: "قواعد", "ai+rules": "هوش مصنوعی و قواعد", none: "—" };

/** "Fill from document": a PDF, Word or text file (or pasted text) → values for the form's fields. */
export function ExtractModal({ open, onClose, formId, schema, onValues }: { open: boolean; onClose: () => void; formId: string; schema: FormSchema; onValues: (v: Record<string, any>) => void }) {
  const [text, setText] = useState("");
  const [busy, setBusy] = useState(false);
  const [result, setResult] = useState<Extracted | null>(null);
  const run = async (body: { blobId?: string; text?: string }) => {
    setBusy(true);
    try {
      setResult(await api.post<Extracted>(`/forms/${formId}/ai/extract`, body));
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  const close = () => { setResult(null); setText(""); onClose(); };
  return (
    <Modal title="پر کردن از سند" open={open} onCancel={close} destroyOnHidden width={640}
      footer={result ? [
        <Button key="c" onClick={() => setResult(null)}>دوباره</Button>,
        <Button key="a" type="primary" disabled={result.filled.length === 0} onClick={() => { onValues(result.values); setResult(null); setText(""); }}>
          اعمال {faNum(result.filled.length)} مقدار
        </Button>,
      ] : null}>
      {!result ? (
        <Spin spinning={busy}>
          <Tabs items={[
            {
              key: "file", label: "فایل",
              children: (
                <Upload.Dragger accept=".pdf,.docx,.txt" showUploadList={false} customRequest={async ({ file }) => {
                  try {
                    const [up] = await api.upload([file as File]);
                    await run({ blobId: up.id });
                  } catch (e) {
                    message.error(errorMessage(e));
                  }
                }}>
                  <p className="ant-upload-drag-icon"><InboxOutlined /></p>
                  <p>فایل PDF، Word یا متنی را اینجا بکشید یا انتخاب کنید</p>
                </Upload.Dragger>
              ),
            },
            {
              key: "text", label: "متن",
              children: (
                <Space orientation="vertical" style={{ width: "100%" }}>
                  <Input.TextArea rows={8} value={text} onChange={(e) => setText(e.target.value)} placeholder="متن نامه یا سند را اینجا بچسبانید" />
                  <Button type="primary" disabled={!text.trim()} onClick={() => run({ text })}>خواندن</Button>
                </Space>
              ),
            },
          ]} />
          <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginTop: 8 }}>
            فیلدهای حساس هرگز برای مدل فرستاده نمی‌شوند؛ شناسه‌ها (کد ملی، شبا، کارت، همراه) با قواعد خوانده می‌شوند.
          </Typography.Paragraph>
        </Spin>
      ) : (
        <>
          <Space style={{ marginBottom: 8 }}><span>منبع:</span><Tag>{SOURCE_LABEL[result.source]}</Tag></Space>
          {result.warnings.map((w, i) => <Alert key={i} type="warning" showIcon title={w} style={{ marginBottom: 6 }} />)}
          {result.filled.length === 0 ? <Typography.Text type="secondary">مقداری پیدا نشد.</Typography.Text> : (
            <ul>
              {result.filled.map((k) => (
                <li key={k}><b>{fieldByKey(schema, k)?.label ?? k}</b>: <ExtractedValue field={fieldByKey(schema, k)} value={result.values[k]} /></li>
              ))}
            </ul>
          )}
        </>
      )}
    </Modal>
  );
}

/** An extracted value as the form shows it (Jalali dates, option labels, «ریال»); identifiers left-to-right. */
function ExtractedValue({ field, value }: { field?: ReturnType<typeof fieldByKey>; value: unknown }) {
  const text = formatValue(field, value) || (typeof value === "object" && value !== null ? JSON.stringify(value) : String(value ?? ""));
  const code = field && ["nationalCode", "legalId", "sheba", "card", "postalCode", "mobile", "phone", "email"].includes(field.type);
  return code ? <span className="ltr">{text}</span> : <span>{text}</span>;
}
