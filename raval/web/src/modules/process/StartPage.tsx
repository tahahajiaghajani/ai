// Starting a case: the start form (FormRenderer with the start event's field states), business key, drafts.
import { useEffect, useState } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Alert, Button, Card, Form, Input, Result, Spin, message } from "antd";
import { PlayCircleOutlined, SaveOutlined } from "@ant-design/icons";
import { api, ApiError, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, refusedSecurable } from "@/components/AccessDenied";
import { FormRenderer, validateForm, type FormErrors } from "@/components/forms/FormRenderer";
import { useFormContext } from "@/components/forms/context";
import { flattenFields, type FieldStates, type FormSchema } from "@/components/forms/schema";
import { CaseNumber } from "./shared";

interface StartInfo {
  id: string;
  key: string;
  name: string;
  description?: string;
  version: number;
  canStart: boolean;
  businessKey?: string | null;
  form: null | { formId?: string; formKey: string; version?: number; schema?: FormSchema | null; fieldStates?: FieldStates | null; available: boolean };
}

/**
 * The title of a start-form draft in «پیش‌نویس‌ها»: the process name and the first thing the person chose or wrote, in the
 * form's order — the label of a chosen option (its value is a key such as "annual") or typed text.
 */
export function draftTitle(processName: string, schema: FormSchema | null, data: Record<string, any>): string {
  const text = (schema ? firstAnswer(schema, data) : Object.values(data).find((v): v is string => typeof v === "string" && !!v.trim()))?.trim();
  return text ? `${processName} — ${text.slice(0, 60)}` : processName;
}

function firstAnswer(schema: FormSchema, data: Record<string, any>): string | undefined {
  for (const f of flattenFields(schema.components ?? [])) {
    const v = data[f.key];
    if (typeof v !== "string" || !v.trim()) continue;
    if (f.type === "select" || f.type === "radio") {
      const label = f.options?.find((o) => o.value === v)?.label;
      if (label) return label;
    } else if (f.type === "text" || f.type === "textarea") return v;
  }
  return undefined;
}

export function StartPage() {
  const { id } = useParams();
  const [params, setParams] = useSearchParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const draftId = params.get("draft");
  const info = useQuery({ queryKey: ["process-start", id], queryFn: () => api.get<StartInfo>(`/processes/${id}/start`) });
  const draft = useQuery({
    queryKey: ["start-draft", draftId],
    queryFn: () => api.get<{ id: string; title?: string; data: Record<string, any> }>(`/kartable/drafts/${draftId}`),
    enabled: !!draftId,
  });
  const f = info.data?.form;
  const fallback = useQuery({
    queryKey: ["form-schema", f?.formId, f?.version],
    queryFn: () => api.get<any>(`/forms/${f!.formId}/schema`, { version: f!.version }),
    enabled: !!f?.formId && !f?.schema,
    retry: false,
  });
  const schema: FormSchema | null = (f?.schema ?? fallback.data?.schema ?? fallback.data ?? null) as FormSchema | null;
  const [data, setData] = useState<Record<string, any>>({});
  const [businessKey, setBusinessKey] = useState("");
  const [errors, setErrors] = useState<FormErrors>({});
  const [busy, setBusy] = useState<string | null>(null);
  const { context } = useFormContext(schema);
  useEffect(() => {
    if (draft.data) {
      const { __businessKey, ...rest } = draft.data.data ?? {};
      setData(rest);
      if (typeof __businessKey === "string") setBusinessKey(__businessKey);
    }
  }, [draft.data]);

  if (info.isLoading || (draftId && draft.isLoading)) return <div className="page"><Spin /></div>;
  if (refusedSecurable(info.error)) return <div className="page"><AccessDenied error={info.error} title="این فرایند را نمی‌توانید آغاز کنید" /></div>;
  if (info.error || !info.data) return <div className="page"><Result status="warning" title="این فرایند را نمی‌توانید آغاز کنید" subTitle={errorMessage(info.error)} /></div>;
  const p = info.data;
  const formMissing = !!f && !f.available;

  const saveDraft = async () => {
    setBusy("draft");
    try {
      const body = { processId: p.id, title: draftTitle(p.name, schema, data), data: { ...data, ...(businessKey ? { __businessKey: businessKey } : {}) } };
      if (draftId) await api.put(`/kartable/drafts/${draftId}`, body);
      else {
        const r = await api.post<{ id: string }>("/kartable/drafts", body);
        setParams({ draft: r.id }, { replace: true });
      }
      qc.invalidateQueries({ queryKey: ["kartable"] });
      message.success("پیش‌نویس ذخیره شد؛ از پوشهٔ «پیش‌نویس‌ها» در کارتابل ادامه دهید.");
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(null);
    }
  };

  const start = async () => {
    if (schema) {
      const errs = validateForm(schema, data, f?.fieldStates ?? undefined, { context });
      setErrors(errs);
      if (Object.keys(errs).length > 0) return message.error("فیلدهای فرم را کامل کنید.");
    }
    if (p.businessKey && !businessKey.trim()) return message.error(`«${p.businessKey}» لازم است.`);
    setBusy("start");
    try {
      const r = await api.post<{ instanceId: string; number?: string; taskId?: string }>(`/processes/${p.id}/start`, {
        data, businessKey: businessKey.trim() || undefined, draftId: draftId ?? undefined,
      });
      qc.invalidateQueries({ queryKey: ["kartable"] });
      qc.invalidateQueries({ queryKey: ["instances"] });
      message.success(r.number ? <>پروندهٔ <CaseNumber value={r.number} /> آغاز شد.</> : "پرونده آغاز شد.");
      nav(r.taskId ? `/tasks/${r.taskId}` : `/instances/${r.instanceId}`, { replace: true });
    } catch (e) {
      if (e instanceof ApiError && e.errors) setErrors(Object.fromEntries(Object.entries(e.errors).map(([k, v]) => [k, v.join(" ")])));
      message.error(errorMessage(e));
    } finally {
      setBusy(null);
    }
  };

  return (
    <div className="page">
      <PageHeader
        title={`شروع «${p.name}»`}
        subtitle={draftId ? "ادامهٔ پیش‌نویس" : undefined}
        actions={
          <>
            <Button icon={<SaveOutlined />} loading={busy === "draft"} disabled={!p.canStart} onClick={saveDraft}>پیش‌نویس</Button>
            <Button type="primary" icon={<PlayCircleOutlined />} loading={busy === "start"} disabled={!p.canStart || formMissing} onClick={start}>ارسال</Button>
          </>
        }
      />
      {!p.canStart && <Alert type="warning" style={{ marginBottom: 12 }} title="این فرایند رویداد شروع دستی ندارد؛ با پیام، سیگنال یا زمان‌بندی آغاز می‌شود." />}
      {formMissing && <Alert type="error" style={{ marginBottom: 12 }} title={`فرم شروع «${f!.formKey}» پیدا نشد یا منتشر نشده است.`} />}
      {p.description && <Alert type="info" style={{ marginBottom: 12 }} title={p.description} />}
      <Card size="small" style={{ maxWidth: 960 }}>
        {p.businessKey && (
          <Form layout="vertical">
            <Form.Item label={p.businessKey} required>
              <Input value={businessKey} onChange={(e) => setBusinessKey(e.target.value)} />
            </Form.Item>
          </Form>
        )}
        {schema ? (
          // the form's id and version: its lookups load their options (and fill fields) from the server, text fields suggest
          <FormRenderer schema={schema} value={data} onChange={setData} fieldStates={f?.fieldStates ?? undefined} errors={errors} newRecord
            formId={f?.formId} version={f?.version ?? fallback.data?.version} />
        ) : f?.formId && fallback.isLoading ? <Spin /> : (
          !formMissing && <div className="muted">این فرایند فرم شروع ندارد؛ با «ارسال» پرونده آغاز می‌شود.</div>
        )}
      </Card>
    </div>
  );
}
