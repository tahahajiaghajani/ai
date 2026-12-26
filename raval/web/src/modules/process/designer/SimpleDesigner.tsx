// The simple designer: a linear approval chain (steps, approvers, conditions, deadlines) turned into BPMN with
// auto-layout by the server; saved as the process's draft and refined in the full designer when needed.
import { useState } from "react";
import { useNavigate, useParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Alert, AutoComplete, Button, Card, Col, Form, Input, Row, Select, Space, Spin, Switch, message } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, EyeOutlined, PlusOutlined, SaveOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import { BpmnViewerView } from "../bpmn/bpmn";
import { processApi, useReference, type ProcessDetail } from "../api";
import { AssignmentEditor, DurationInput, personVariablesOf } from "./editors";

interface Step {
  name: string;
  assignment?: Record<string, any>;
  condition?: string;
  conditionLabel?: string;
  due?: string;
  onReject?: "end" | "initiator";
  exclusive?: boolean;
  defaultFieldState?: string;
}

/** Approval steps show the requester's form read-only unless the designer says otherwise (the select shows this value). */
const READONLY = "readonly";
const newStep = (name: string, extra: Partial<Step> = {}): Step => ({ name, due: "P1D", defaultFieldState: READONLY, ...extra });

export function SimpleDesigner() {
  const { id } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const proc = useQuery({ queryKey: ["process", id], queryFn: () => processApi.get(id!) });
  const ref = useReference();
  const [name, setName] = useState<string>();
  const [startForm, setStartForm] = useState<string>();
  const [due, setDue] = useState<string>();
  const [steps, setSteps] = useState<Step[]>([newStep("تأیید مدیر مستقیم", { assignment: { rule: "initiatorManager" } })]);
  const [preview, setPreview] = useState<string>();
  const [busy, setBusy] = useState(false);
  // the start form's person fields: whose manager a step goes to, and whom it is about
  const startFields = useQuery({ queryKey: ["form-fields", startForm], queryFn: () => processApi.formFields(startForm!), enabled: !!startForm, retry: false });
  const personVariables = personVariablesOf([startFields.data]);

  if (proc.isLoading) return <div className="page"><Spin /></div>;
  if (!proc.data) return <div className="page"><Alert type="error" title={errorMessage(proc.error)} /></div>;
  const p = proc.data;
  const setStep = (i: number, patch: Partial<Step>) => setSteps(steps.map((s, j) => (j === i ? { ...s, ...patch } : s)));
  const move = (i: number, d: number) => {
    const next = [...steps];
    [next[i], next[i + d]] = [next[i + d], next[i]];
    setSteps(next);
  };

  const build = async () => {
    const r = await api.post<{ xml: string }>("/processes/simple", {
      name: name ?? p.name, key: p.key, due, startForm: startForm ? { key: startForm } : undefined,
      steps: steps.map((s) => ({ ...s, defaultFieldState: s.defaultFieldState ?? READONLY, form: startForm ? { key: startForm } : undefined })),
    });
    return r.xml;
  };

  const doPreview = async () => {
    setBusy(true);
    try { setPreview(await build()); } catch (e) { message.error(errorMessage(e)); } finally { setBusy(false); }
  };

  const save = async () => {
    setBusy(true);
    try {
      const xml = await build();
      await api.put(`/processes/${id}/draft`, { xml });
      // the designer opens from this cache: it must hold the chain just saved, not the draft it replaced
      await qc.cancelQueries({ queryKey: ["process", id] });
      qc.setQueryData<ProcessDetail>(["process", id], (o) => (o ? { ...o, draftXml: xml, draftUpdatedAt: new Date().toISOString() } : o));
      qc.invalidateQueries({ queryKey: ["process", id] });
      message.success("نمودار در پیش‌نویس فرایند ذخیره شد.");
      nav(`/processes/${id}/design`);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const userTasks = steps.map((s, i) => ({ id: `Activity_Step${i + 1}`, name: s.name }));
  return (
    <div className="page">
      <PageHeader
        title={`طراح ساده: ${p.name}`}
        subtitle="زنجیرهٔ تأیید: هر مرحله تأیید یا رد؛ رد یعنی پایان یا برگشت به آغازگر"
        actions={
          <>
            <Button icon={<EyeOutlined />} onClick={doPreview} loading={busy}>پیش‌نمایش</Button>
            <Button type="primary" icon={<SaveOutlined />} onClick={save} loading={busy}>ذخیره در پیش‌نویس</Button>
          </>
        }
      />
      <Alert type="warning" showIcon style={{ marginBottom: 12 }} title="ذخیره، پیش‌نویس فعلی این فرایند را جایگزین می‌کند." />
      <Row gutter={16}>
        <Col xs={24} lg={12}>
          <Card size="small" title="فرایند">
            <Form layout="vertical">
              <Form.Item label="نام"><Input value={name ?? p.name} onChange={(e) => setName(e.target.value)} /></Form.Item>
              <Form.Item label="فرم شروع (اختیاری)"><AutoComplete value={startForm} onChange={setStartForm} placeholder="کلید فرم" options={[]} /></Form.Item>
              <Form.Item label="مهلت کل پرونده (اختیاری)"><DurationInput value={due} onChange={setDue} /></Form.Item>
            </Form>
          </Card>
          {steps.map((s, i) => (
            <Card key={i} size="small" style={{ marginTop: 12 }} title={`مرحلهٔ ${faNum(i + 1)}`}
              extra={
                <Space>
                  <Button size="small" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => move(i, -1)} />
                  <Button size="small" icon={<ArrowDownOutlined />} disabled={i === steps.length - 1} onClick={() => move(i, 1)} />
                  <Button size="small" danger icon={<DeleteOutlined />} disabled={steps.length === 1} onClick={() => setSteps(steps.filter((_, j) => j !== i))} />
                </Space>
              }>
              <Form layout="vertical" size="small">
                <Form.Item label="عنوان مرحله"><Input value={s.name} onChange={(e) => setStep(i, { name: e.target.value })} /></Form.Item>
                <Form.Item label="تأییدکننده">
                  <AssignmentEditor value={s.assignment} onChange={(assignment) => setStep(i, { assignment })} roles={ref.data?.roles ?? []}
                    unitKinds={(ref.data?.unitKinds ?? []).map((u: any) => u.kind)} skills={ref.data?.skills ?? []} userTasks={userTasks.filter((_, j) => j < i)}
                    personVariables={personVariables} />
                </Form.Item>
                <Row gutter={8}>
                  <Col span={12}><Form.Item label="مهلت"><DurationInput value={s.due} onChange={(d) => setStep(i, { due: d })} /></Form.Item></Col>
                  <Col span={12}>
                    <Form.Item label="اگر رد شد">
                      <Select value={s.onReject ?? "end"} onChange={(onReject) => setStep(i, { onReject })}
                        options={[{ value: "end", label: "پایان پرونده (رد)" }, { value: "initiator", label: "برگشت به آغازگر برای اصلاح" }]} />
                    </Form.Item>
                  </Col>
                </Row>
                <Form.Item label="فقط وقتی (اختیاری)" help="عبارت روی فیلدهای فرم، مثل amount > 5000000000">
                  <Input className="ltr" value={s.condition} onChange={(e) => setStep(i, { condition: e.target.value || undefined })} />
                </Form.Item>
                <Row gutter={8}>
                  <Col span={12}>
                    <Form.Item label="فیلدهای فرم در این مرحله">
                      <Select value={s.defaultFieldState ?? READONLY} onChange={(defaultFieldState) => setStep(i, { defaultFieldState })}
                        options={[{ value: "readonly", label: "فقط خواندنی" }, { value: "editable", label: "قابل ویرایش" }]} />
                    </Form.Item>
                  </Col>
                  <Col span={12}><Form.Item label="مرحلهٔ انحصاری"><Switch checked={!!s.exclusive} onChange={(exclusive) => setStep(i, { exclusive })} /></Form.Item></Col>
                </Row>
              </Form>
            </Card>
          ))}
          <Button icon={<PlusOutlined />} block style={{ marginTop: 12 }} onClick={() => setSteps([...steps, newStep("تأیید")])}>مرحلهٔ تازه</Button>
        </Col>
        <Col xs={24} lg={12}>
          <Card size="small" title="پیش‌نمایش نمودار">
            {preview ? <BpmnViewerView xml={preview} height={560} /> : <div className="muted">برای دیدن نمودار «پیش‌نمایش» را بزنید.</div>}
          </Card>
        </Col>
      </Row>
    </div>
  );
}
