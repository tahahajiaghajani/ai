// A composition (docs/spec/COMPOSER.md §7): its stages while it is made, the questions it could not settle alone, the
// Persian preview (diagram, steps, forms, review) and «ساخت فرایند و فرم‌ها», which creates the forms and the process
// draft. The page follows the server: live «composer.updated» events and, while it works, a poll every 3 s.
import { useCallback, useMemo, useState } from "react";
import { Link, useNavigate, useParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Alert, Button, Card, Empty, Input, List, Modal, Radio, Result, Space, Spin, Steps, Table, Tabs, Tag, Typography, message,
} from "antd";
import { PlusOutlined, WarningOutlined } from "@ant-design/icons";
import { errorMessage } from "@/app/api";
import { useLiveEvent } from "@/app/live";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import { BpmnViewerView } from "../bpmn/bpmn";
import {
  composerApi, STATUS_LABELS, type ComposedForm, type ComposedStep, type Composition, type CompositionDetail, type ComposerIssue,
  type ComposerQuestion,
} from "./api";

export const COMMITTED_MESSAGE = "فرایند به‌صورت پیش‌نویس ساخته شد؛ فرم‌های جدید منتشر شدند.";
const WORKING = new Set(["queued", "running"]);

export function CompositionPage() {
  const { id = "" } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const q = useQuery({
    queryKey: ["composer", id],
    queryFn: () => composerApi.get(id),
    refetchInterval: (query) => (query.state.data && WORKING.has(query.state.data.status) ? 3000 : false),
  });
  const onLive = useCallback((d: { id?: string }) => {
    if (d?.id === id) qc.invalidateQueries({ queryKey: ["composer", id] });
  }, [id, qc]);
  useLiveEvent("composer.updated", onLive);
  const refresh = () => {
    qc.invalidateQueries({ queryKey: ["composer", id] });
    qc.invalidateQueries({ queryKey: ["composer", "list"] });
  };

  if (q.isLoading) return <Spin />;
  if (q.error || !q.data) return <Result status="404" title="پیدا نشد" subTitle={errorMessage(q.error)} extra={<Link to="/processes/compose">ساخت فرایند با هوش مصنوعی</Link>} />;
  const d = q.data;
  const status = STATUS_LABELS[d.status];
  return (
    <div className="page">
      <PageHeader
        title={d.preview?.name || d.name || "ساخت فرایند با هوش مصنوعی"}
        subtitle={<Tag color={status?.color}>{status?.label ?? d.status}</Tag>}
        actions={<Button icon={<PlusOutlined />} onClick={() => nav("/processes/compose")}>ساخت تازه</Button>}
      />
      {d.notes.length > 0 && d.status !== "committed" && (
        <Alert type="info" style={{ marginBottom: 12 }} title={d.notes.length === 1 ? d.notes[0] : <ul style={{ margin: 0 }}>{d.notes.map((n, i) => <li key={i}>{n}</li>)}</ul>} />
      )}
      {WORKING.has(d.status) && <Progress d={d} onChange={refresh} />}
      {d.status === "questions" && d.preview && <Questions id={d.id} questions={d.preview.questions} onDone={refresh} />}
      {d.status === "ready" && d.preview && <Ready d={d} preview={d.preview} onChange={refresh} />}
      {d.status === "failed" && <Failed d={d} onChange={refresh} />}
      {d.status === "committed" && <Committed d={d} />}
      {d.status === "cancelled" && <Result status="info" title="ساخت این فرایند لغو شد." extra={<Link to="/processes/compose">ساخت تازه</Link>} />}
      <Card size="small" title="شرح شما" style={{ marginTop: 16 }}>
        <Typography.Paragraph style={{ whiteSpace: "pre-wrap", margin: 0 }}>{d.description}</Typography.Paragraph>
      </Card>
    </div>
  );
}

// ------------------------------------------------------------------------------------------ progress

function Progress({ d, onChange }: { d: CompositionDetail; onChange: () => void }) {
  const [busy, setBusy] = useState(false);
  const listed = d.stages.filter((s) => s.state !== "skipped");
  const current = Math.max(0, listed.findIndex((s) => s.state === "running"));
  const cancel = async () => {
    setBusy(true);
    try {
      await composerApi.cancel(d.id);
      onChange();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card>
      <Steps
        orientation="vertical" size="small" current={current}
        items={listed.map((s) => ({ title: s.label, status: s.state === "done" ? "finish" : s.state === "running" ? "process" : "wait" }))}
      />
      <Space style={{ marginTop: 12 }}>
        <Spin size="small" />
        <span className="muted">{d.status === "queued" ? "در صف ساخت…" : d.stageLabel ? `در حال ${d.stageLabel}…` : "در حال ساخت…"}</span>
        <Button danger onClick={cancel} loading={busy}>لغو</Button>
      </Space>
    </Card>
  );
}

// ------------------------------------------------------------------------------------------ questions

export function Questions({ id, questions, onDone }: { id: string; questions: ComposerQuestion[]; onDone: () => void }) {
  const open = questions.filter((x) => !x.answered && x.answer == null);
  const [values, setValues] = useState<Record<string, { choice?: string; text?: string }>>({});
  const [busy, setBusy] = useState(false);
  if (open.length === 0) return null;
  const valueOf = (x: ComposerQuestion) => {
    const v = values[x.id];
    if (!v) return undefined;
    return v.choice === "__text" ? v.text?.trim() || undefined : v.choice;
  };
  const missing = open.filter((x) => x.required && !valueOf(x));
  const send = async () => {
    setBusy(true);
    try {
      await composerApi.answer(id, open.flatMap((x) => (valueOf(x) ? [{ questionId: x.id, value: valueOf(x)! }] : [])));
      onDone();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card title="چند پرسش پیش از ساخت" style={{ marginBottom: 16 }}>
      <Space orientation="vertical" style={{ width: "100%" }} size="middle">
        {open.map((x) => (
          <Card key={x.id} size="small" type="inner" title={<span>{x.text}{x.required && <Tag color="gold" style={{ marginInlineStart: 8 }}>لازم</Tag>}</span>} data-question={x.id}>
            <Radio.Group value={values[x.id]?.choice} onChange={(e) => setValues((s) => ({ ...s, [x.id]: { ...s[x.id], choice: e.target.value } }))}>
              <Space orientation="vertical">
                {x.options.map((o) => (
                  <Radio key={o.value} value={o.value}>{o.label}{o.detail && <span className="muted"> — {o.detail}</span>}</Radio>
                ))}
                {x.allowText && <Radio value="__text">پاسخ دیگر</Radio>}
              </Space>
            </Radio.Group>
            {x.allowText && values[x.id]?.choice === "__text" && (
              <Input style={{ marginTop: 8 }} placeholder="پاسخ خود را بنویسید" value={values[x.id]?.text ?? ""}
                onChange={(e) => setValues((s) => ({ ...s, [x.id]: { ...s[x.id], text: e.target.value } }))} />
            )}
          </Card>
        ))}
        <Button type="primary" onClick={send} loading={busy} disabled={missing.length > 0}>ادامه</Button>
      </Space>
    </Card>
  );
}

// ------------------------------------------------------------------------------------------ ready: preview and create

function Ready({ d, preview, onChange }: { d: CompositionDetail; preview: Composition; onChange: () => void }) {
  const nav = useNavigate();
  const [target, setTarget] = useState<string>("new");
  const [busy, setBusy] = useState(false);
  const [instructing, setInstructing] = useState(false);
  const errors = preview.issues.filter((i) => i.severity === "error");
  const openRequired = preview.questions.filter((x) => x.required && !x.answered && x.answer == null);
  const blocked = errors.length > 0 || openRequired.length > 0;
  const commit = async () => {
    setBusy(true);
    try {
      const r = await composerApi.commit(d.id, { target: target === "new" ? { mode: "new" } : { mode: "existing", processId: target } });
      message.success(COMMITTED_MESSAGE);
      if (r.warnings.length > 0) message.warning(r.warnings.join("؛ "));
      onChange();
      nav(`/processes/${r.processId}/design`);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <>
      <Questions id={d.id} questions={preview.questions} onDone={onChange} />
      <Preview preview={preview} target={target} onTarget={setTarget} />
      <Card size="small" style={{ marginTop: 16 }}>
        <Space wrap>
          <Button type="primary" onClick={commit} loading={busy} disabled={blocked}>ساخت فرایند و فرم‌ها</Button>
          <Button onClick={() => setInstructing(true)}>اصلاح با توضیح بیشتر</Button>
          {errors.length > 0 && <span className="muted">{faNum(errors.length)} خطا باید پیش از ساخت برطرف شود (زبانهٔ «بررسی»).</span>}
          {errors.length === 0 && openRequired.length > 0 && <span className="muted">به پرسش‌های بالا پاسخ دهید.</span>}
        </Space>
      </Card>
      <Instruct id={d.id} open={instructing} onClose={() => setInstructing(false)} onDone={onChange} />
    </>
  );
}

function Instruct({ id, open, onClose, onDone }: { id: string; open: boolean; onClose: () => void; onDone: () => void }) {
  const [text, setText] = useState("");
  const [busy, setBusy] = useState(false);
  const send = async () => {
    if (!text.trim()) return;
    setBusy(true);
    try {
      await composerApi.answer(id, [], text.trim());
      setText("");
      onClose();
      onDone();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal title="اصلاح با توضیح بیشتر" open={open} onCancel={onClose} onOk={send} okText="اصلاح" cancelText="انصراف" confirmLoading={busy}
      okButtonProps={{ disabled: !text.trim() }} destroyOnHidden>
      <Input.TextArea rows={5} value={text} onChange={(e) => setText(e.target.value)} placeholder="مثلاً: مرحلهٔ بررسی حقوقی را پیش از تأیید رئیس شعبه اضافه کن." />
    </Modal>
  );
}

export function Preview({ preview, target, onTarget }: { preview: Composition; target: string; onTarget: (t: string) => void }) {
  const counts = preview.issues.reduce((m, i) => ({ ...m, [i.severity]: (m[i.severity] ?? 0) + 1 }), {} as Record<string, number>);
  return (
    <Card>
      {preview.summary && <Typography.Paragraph>{preview.summary}</Typography.Paragraph>}
      <Space wrap style={{ marginBottom: 8 }}>
        <Tag>{faNum(preview.steps.filter((s) => s.kind !== "start").length)} مرحله</Tag>
        <Tag color="green">{faNum(preview.reuse.newForms)} فرم تازه</Tag>
        <Tag color="blue">{faNum(preview.reuse.existingForms)} فرم موجود</Tag>
        <Tag>{faNum(preview.reuse.reusedFields)} فیلد موجود، {faNum(preview.reuse.newFields)} فیلد تازه</Tag>
      </Space>
      <Tabs
        defaultActiveKey="steps"
        items={[
          { key: "diagram", label: "نمودار", children: <BpmnViewerView xml={preview.xml} height={520} /> },
          { key: "steps", label: "مراحل", children: <StepsTable preview={preview} /> },
          { key: "forms", label: "فرم‌ها", children: <FormCards forms={preview.forms} /> },
          {
            key: "review",
            label: <span>بررسی {counts.error ? <Tag color="red">{faNum(counts.error)}</Tag> : counts.warning ? <Tag color="orange">{faNum(counts.warning)}</Tag> : null}</span>,
            children: <Review preview={preview} target={target} onTarget={onTarget} />,
          },
        ]}
      />
    </Card>
  );
}

function StepsTable({ preview }: { preview: Composition }) {
  const forms = useMemo(() => new Map(preview.forms.map((f) => [f.ref, f])), [preview.forms]);
  const names = useMemo(() => new Map(preview.steps.map((s) => [s.id, s.name])), [preview.steps]);
  return (
    <Table<ComposedStep>
      size="small" rowKey={(s) => s.nodeId || s.id} dataSource={preview.steps} pagination={false} scroll={{ x: 900 }}
      columns={[
        {
          title: "مرحله", render: (_, s) => (
            <span>
              {s.parentId && <span className="muted">↳ </span>}
              {s.name}
              {s.parentId && s.branch && <div className="muted" style={{ fontSize: 12 }}>در شاخهٔ «{s.branch}» از «{names.get(s.parentId) ?? s.parentId}»</div>}
              {s.said && <div className="muted" style={{ fontSize: 12 }} title="جمله‌ای از شرح شما که این مرحله از آن ساخته شده است">از شرح: «{s.said}»</div>}
            </span>
          ),
        },
        { title: "نوع", width: 110, render: (_, s) => s.kindLabel },
        {
          title: "چه کسی", width: 220, render: (_, s) => s.actor ? (
            <span>{s.actor}{!s.actorResolved && <Tag color="orange" icon={<WarningOutlined />} style={{ marginInlineStart: 6 }}>نامشخص</Tag>}</span>
          ) : <span className="muted">—</span>,
        },
        {
          title: "فرم و اطلاعات", render: (_, s) => {
            const f = s.formRef ? forms.get(s.formRef) : undefined;
            if (!f && s.editable.length + s.readOnly.length === 0) return <span className="muted">—</span>;
            const editable = s.editable.filter((x) => !s.required.includes(x));
            return (
              <div style={{ fontSize: 12 }}>
                {f && <div>{f.title}{s.formMode === "task" && <span className="muted"> (فرم این مرحله)</span>}</div>}
                {s.required.length > 0 && <div><Tag color="red">لازم</Tag>{s.required.join("، ")}</div>}
                {editable.length > 0 && <div><Tag color="blue">ویرایش</Tag>{editable.join("، ")}</div>}
                {s.readOnly.length > 0 && <div><Tag>فقط‌خواندنی</Tag>{s.readOnly.join("، ")}</div>}
              </div>
            );
          },
        },
        {
          title: "مهلت", width: 190, render: (_, s) => s.due || s.late?.length ? (
            <span>{s.due}{s.late?.map((x) => <div key={x} className="muted" style={{ fontSize: 12 }}>{x}</div>)}</span>
          ) : <span className="muted">—</span>,
        },
        { title: "شرط", width: 200, render: (_, s) => s.condition ?? <span className="muted">—</span> },
      ]}
    />
  );
}

function FormCards({ forms }: { forms: ComposedForm[] }) {
  if (forms.length === 0) return <Empty description="فرمی ندارد" />;
  return (
    <Space orientation="vertical" style={{ width: "100%" }}>
      {forms.map((f) => (
        <Card key={f.ref} size="small" type="inner" data-form={f.ref}
          title={<span>{f.title} {f.status === "new" ? <Tag color="green">تازه</Tag> : <Tag color="blue">موجود</Tag>}{f.role === "step" && <Tag>فرم یک مرحله</Tag>}</span>}
          extra={<span className="ltr muted">{f.key}</span>}>
          <Table
            size="small" rowKey="key" dataSource={f.fields} pagination={false}
            columns={[
              {
                title: "عنوان", dataIndex: "label",
                render: (_, x) => {
                  const said = [...(x.options.length > 0 ? [`گزینه‌ها: ${x.options.join("، ")}`] : []), ...(x.settings ?? [])];
                  return <>{x.label}{said.length > 0 && <div className="muted" style={{ fontSize: 12 }}>{said.join(" · ")}</div>}</>;
                },
              },
              { title: "نوع", dataIndex: "typeLabel", width: 130 },
              { title: "لازم", width: 70, render: (_, x) => (x.required ? "بله" : "") },
              { title: "حساس", width: 70, render: (_, x) => (x.sensitive ? <Tag color="red">حساس</Tag> : "") },
              { title: "منشأ", width: 200, render: (_, x) => (x.reusedFromForm ? <Tag color="blue">از فرم {x.reusedFromForm}</Tag> : <Tag>تازه</Tag>) },
            ]}
          />
        </Card>
      ))}
    </Space>
  );
}

const SEVERITY: Record<string, { label: string; color: string }> = {
  error: { label: "خطا", color: "red" },
  warning: { label: "هشدار", color: "orange" },
  info: { label: "نکته", color: "blue" },
};

function Review({ preview, target, onTarget }: { preview: Composition; target: string; onTarget: (t: string) => void }) {
  const order = { error: 0, warning: 1, info: 2 } as Record<string, number>;
  const issues = [...preview.issues].sort((a, b) => (order[a.severity] ?? 3) - (order[b.severity] ?? 3));
  const names = new Map(preview.steps.map((s) => [s.id, s.name]));
  return (
    <Space orientation="vertical" style={{ width: "100%" }} size="large">
      <List<ComposerIssue>
        size="small" bordered dataSource={issues} locale={{ emptyText: "ایرادی پیدا نشد." }}
        renderItem={(i) => (
          <List.Item>
            <Space align="start">
              <Tag color={SEVERITY[i.severity]?.color}>{SEVERITY[i.severity]?.label ?? i.severity}</Tag>
              <span>{i.message}{i.ref && names.get(i.ref) && <span className="muted"> («{names.get(i.ref)}»)</span>}</span>
            </Space>
          </List.Item>
        )}
      />
      {preview.similarProcesses.length > 0 && (
        <Card size="small" type="inner" title="فرایندهای مشابه">
          <Radio.Group value={target} onChange={(e) => onTarget(e.target.value)}>
            <Space orientation="vertical">
              <Radio value="new">فرایند تازه بساز</Radio>
              {preview.similarProcesses.map((p) => (
                <Radio key={p.id} value={p.id} disabled={!p.canReplaceDraft}>
                  پیش‌نویس تازهٔ «{p.name}» <span className="muted">({faNum(Math.round(p.score * 100))}٪ شباهت{!p.canReplaceDraft && "؛ طراحی آن در اختیار شما نیست یا تغییر منتشرنشده دارد"})</span>
                </Radio>
              ))}
            </Space>
          </Radio.Group>
        </Card>
      )}
    </Space>
  );
}

// ------------------------------------------------------------------------------------------ failed, committed

function Failed({ d, onChange }: { d: CompositionDetail; onChange: () => void }) {
  const [busy, setBusy] = useState(false);
  const retry = async () => {
    setBusy(true);
    try {
      await composerApi.retry(d.id);
      onChange();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Result status="error" title="ساخت فرایند ناتمام ماند" subTitle={d.error ?? undefined}
      extra={<Button type="primary" onClick={retry} loading={busy}>تلاش دوباره</Button>} />
  );
}

function Committed({ d }: { d: CompositionDetail }) {
  const forms = (d.preview?.forms ?? []).filter((f) => f.status === "new");
  return (
    <Result
      status="success" title={COMMITTED_MESSAGE}
      extra={
        <Space orientation="vertical">
          {d.processId && <Link to={`/processes/${d.processId}/design`}>باز کردن در طراح فرایند</Link>}
          {(d.formIds ?? []).map((fid, i) => (
            <Link key={fid} to={`/forms/${fid}/design`}>فرم «{forms[i]?.title ?? faNum(i + 1)}»</Link>
          ))}
        </Space>
      }
    />
  );
}
