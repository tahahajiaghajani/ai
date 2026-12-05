import { useState } from "react";
import { Alert, Button, Card, Empty, Form, Input, Modal, Popconfirm, Select, Space, Spin, Table, Tabs, Tag, Tooltip, Typography, message } from "antd";
import { DeleteOutlined, EditOutlined, RobotOutlined, SaveOutlined, SendOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate, useSearchParams } from "react-router";
import { api, errorMessage } from "@/app/api";
import type { Workspace } from "@/app/modules";
import { PageHeader } from "@/components/PageHeader";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { reportsApi, type NlAnswer, type QuerySpec, type ReportOutput, type Visual } from "./api";
import { Builder, datasetOptions } from "./Builder";
import { CHART_NAMES, faPagination } from "./format";
import { ReportView } from "./ReportView";
import { realignVisual } from "./visual";

export function useCatalog() {
  return useQuery({ queryKey: ["reports-catalog"], queryFn: reportsApi.catalog, staleTime: 60_000 });
}

export function useReportWorkspaces() {
  const ws = useQuery({ queryKey: ["workspaces"], queryFn: () => api.get<Workspace[]>("/workspaces") });
  return (ws.data ?? []).filter((w) => w.permissions.includes("manage_reports"));
}

/** What the question was understood as, by which path, and the words that were not. */
function Understanding({ answer }: { answer: NlAnswer }) {
  return (
    <div style={{ margin: "8px 0" }}>
      <div className="rpt-understood">
        <Tag icon={answer.source === "ai" ? <RobotOutlined /> : undefined} color={answer.source === "ai" ? "blue" : "default"}>
          {answer.source === "ai" ? "هوش مصنوعی" : "تحلیل‌گر قاعده‌محور"}
        </Tag>
        {answer.source === "rules" && answer.ok && (
          <Tooltip title="سهم واژه‌های فهمیده‌شدهٔ پرسش"><Tag>اطمینان {faNum(Math.round(answer.confidence * 100))}٪</Tag></Tooltip>
        )}
        {answer.understood && <Typography.Text>{answer.understood}</Typography.Text>}
      </div>
      {answer.unknown?.length > 0 && (
        <Typography.Text type="secondary" style={{ fontSize: 12 }}>
          واژه‌هایی که در نظر گرفته نشد: {answer.unknown.join("، ")} — در صورت نیاز گزارش را در «ویرایش دستی» اصلاح کنید.
        </Typography.Text>
      )}
      {answer.notes?.map((n, i) => <div key={i}><Typography.Text type="secondary" style={{ fontSize: 12 }}>{n}</Typography.Text></div>)}
    </div>
  );
}

function SaveReport({ open, onClose, spec, visual, question, source }: { open: boolean; onClose: () => void; spec: QuerySpec; visual: Visual; question?: string; source?: string }) {
  const workspaces = useReportWorkspaces();
  const nav = useNavigate();
  const qc = useQueryClient();
  const [form] = Form.useForm();
  const [saving, setSaving] = useState(false);
  const save = async (v: any) => {
    setSaving(true);
    try {
      const r = await reportsApi.create({ workspaceId: v.workspaceId, title: v.title, description: v.description, spec, visual, source, prompt: question });
      message.success("گزارش ذخیره شد.");
      qc.invalidateQueries({ queryKey: ["reports"] });
      onClose();
      nav(`/reports/${r.id}`);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <Modal title="ذخیرهٔ گزارش" open={open} onCancel={onClose} footer={null} destroyOnHidden>
      {workspaces.length === 0 ? (
        <Alert type="info" showIcon title="در هیچ فضای کاری دسترسی «ساخت گزارش» ندارید." />
      ) : (
        <Form form={form} layout="vertical" onFinish={save} initialValues={{ title: question, workspaceId: workspaces[0]?.id }}>
          <Form.Item name="title" label="عنوان" rules={[{ required: true, max: 200 }]}><Input /></Form.Item>
          <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
          <Form.Item name="workspaceId" label="فضای کاری" rules={[{ required: true }]}>
            <Select options={workspaces.map((w) => ({ value: w.id, label: w.name }))} />
          </Form.Item>
          <Button type="primary" htmlType="submit" loading={saving} block>ذخیره</Button>
        </Form>
      )}
    </Modal>
  );
}

function Ask() {
  const catalog = useCatalog();
  const recent = useQuery({ queryKey: ["report-questions"], queryFn: reportsApi.questions });
  const qc = useQueryClient();
  const [question, setQuestion] = useState("");
  const [dataset, setDataset] = useState<string | undefined>();
  const [answer, setAnswer] = useState<NlAnswer | null>(null);
  const [output, setOutput] = useState<ReportOutput | null>(null);
  const [visual, setVisual] = useState<Visual>({});
  const [busy, setBusy] = useState(false);
  const [builder, setBuilder] = useState(false);
  const [saving, setSaving] = useState(false);

  const ask = async (q: string) => {
    if (!q.trim()) return;
    setQuestion(q);
    setBusy(true);
    try {
      const a = await reportsApi.nl(q, dataset);
      setAnswer(a);
      if (a.ok && a.spec && a.result && a.chart && a.narrative) {
        setOutput({ spec: a.spec, understood: a.understood ?? "", result: a.result, chart: a.chart, narrative: a.narrative, canExport: a.canExport });
        setVisual({});
      }
      qc.invalidateQueries({ queryKey: ["report-questions"] });
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const run = async (spec: QuerySpec) => {
    setBusy(true);
    try {
      const o = await reportsApi.query(spec);
      // the visual set so far follows its measures to the new columns
      const from = output?.spec;
      if (from) setVisual((v) => realignVisual(v, from, o.spec));
      setOutput(o);
      setAnswer((a) => (a ? { ...a, understood: o.understood, unknown: [], notes: [] } : a));
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const examples = catalog.data?.examples ?? [];
  const recentList = (recent.data ?? []).map((r) => r.question).filter((q) => !examples.includes(q)).slice(0, 6);
  return (
    <>
      <Card className="rpt-ask no-print" style={{ marginBottom: 16 }}>
        <Input.TextArea
          autoSize={{ minRows: 2, maxRows: 5 }}
          value={question}
          onChange={(e) => setQuestion(e.target.value)}
          placeholder="پرسش خود را بنویسید؛ مثلاً «مجموع مبلغ وام‌های تأییدشده به تفکیک شعبه در ۶ ماه اخیر به صورت ستونی»"
          onPressEnter={(e) => { if (!e.shiftKey) { e.preventDefault(); ask(question); } }}
        />
        <Space style={{ marginTop: 8 }} wrap>
          <Button type="primary" icon={<SendOutlined />} loading={busy} onClick={() => ask(question)}>بپرس</Button>
          <Select style={{ minWidth: 220 }} allowClear placeholder="همهٔ منبع‌های داده" value={dataset} onChange={setDataset}
            options={catalog.data ? datasetOptions(catalog.data) : []} showSearch optionFilterProp="label" />
          <Button icon={<EditOutlined />} onClick={() => setBuilder((b) => !b)}>{builder ? "بستن ویرایش دستی" : "ویرایش دستی"}</Button>
          {output && <Button icon={<SaveOutlined />} onClick={() => setSaving(true)}>ذخیره</Button>}
        </Space>
        {(examples.length > 0 || recentList.length > 0) && (
          <div style={{ marginTop: 10 }}>
            {examples.map((q) => <Tag key={q} className="rpt-example" color="blue" onClick={() => ask(q)}>{q}</Tag>)}
            {recentList.map((q) => <Tag key={q} className="rpt-example" onClick={() => ask(q)}>{q}</Tag>)}
          </div>
        )}
        {answer && answer.ok && <Understanding answer={answer} />}
        {answer && !answer.ok && (
          <Alert style={{ marginTop: 10 }} type="warning" showIcon title={answer.error}
            description={answer.suggestions?.length ? <div>نمونه‌ها: {answer.suggestions.map((s) => <Tag key={s} className="rpt-example" onClick={() => ask(s)}>{s}</Tag>)}</div> : undefined} />
        )}
      </Card>
      {builder && catalog.data && (
        <div style={{ marginBottom: 16 }}>
          <Builder catalog={catalog.data} spec={output?.spec ?? null} onRun={run} running={busy} />
        </div>
      )}
      <Spin spinning={busy}>
        {output ? (
          <ReportView output={output} title={answer?.question ?? output.understood} visual={visual} onVisualChange={setVisual} />
        ) : (
          !busy && <Empty description="پرسشی بپرسید یا گزارش را دستی بسازید." />
        )}
      </Spin>
      {output && (
        <SaveReport open={saving} onClose={() => setSaving(false)} spec={{ ...output.spec, chart: visual.type ?? output.spec.chart ?? null }} visual={visual}
          question={answer?.question ?? output.understood} source={answer?.source} />
      )}
    </>
  );
}

export function SavedReports({ workspaceId, compact }: { workspaceId?: string; compact?: boolean }) {
  const [q, setQ] = useState("");
  const qc = useQueryClient();
  const list = useQuery({ queryKey: ["reports", workspaceId ?? "all", q], queryFn: () => reportsApi.list(workspaceId, q || undefined) });
  const catalog = useCatalog();
  const datasetLabel = (k?: string) => catalog.data?.datasets.find((d) => d.key === k)?.label ?? k;
  return (
    <div>
      {!compact && <Input.Search allowClear placeholder="جستجو در گزارش‌ها" style={{ maxWidth: 320, marginBottom: 12 }} onSearch={setQ} />}
      <Table
        size="small"
        rowKey="id"
        loading={list.isLoading}
        dataSource={list.data ?? []}
        locale={{ emptyText: <Empty description="گزارشی ذخیره نشده است" /> }}
        pagination={faPagination(20)}
        columns={[
          { key: "title", title: "عنوان", render: (_, r) => <Link to={`/reports/${r.id}`}>{r.title}</Link> },
          ...(compact ? [] : [{ key: "ws", title: "فضای کاری", dataIndex: "workspaceName" }]),
          { key: "ds", title: "منبع داده", render: (_, r) => datasetLabel(r.dataset) },
          { key: "chart", title: "نمایش", render: (_, r) => (r.chart ? CHART_NAMES[r.chart] ?? r.chart : "—") },
          { key: "source", title: "ساخته‌شده با", render: (_, r) => (r.source === "ai" ? <Tag color="blue">هوش مصنوعی</Tag> : r.source === "rules" ? <Tag>پرسش فارسی</Tag> : <Tag>دستی</Tag>) },
          { key: "updated", title: "آخرین تغییر", render: (_, r) => formatJalali(r.updatedAt, true) },
          {
            key: "x",
            title: "",
            width: 50,
            render: (_, r) =>
              r.permissions.includes("manage_reports") && (
                <Popconfirm title="این گزارش حذف شود؟" onConfirm={async () => { await reportsApi.remove(r.id); qc.invalidateQueries({ queryKey: ["reports"] }); }}>
                  <Button type="text" danger size="small" icon={<DeleteOutlined />} />
                </Popconfirm>
              ),
          },
        ]}
      />
    </div>
  );
}

export function ReportsPage() {
  const [params, setParams] = useSearchParams();
  const tab = params.get("tab") ?? "ask";
  return (
    <div className="page">
      <PageHeader title="گزارش‌ساز هوشمند" />
      <Tabs
        activeKey={tab}
        onChange={(k) => setParams(k === "ask" ? {} : { tab: k })}
        destroyOnHidden={false}
        items={[
          { key: "ask", label: "گزارش تازه", children: <Ask /> },
          { key: "saved", label: "گزارش‌های ذخیره‌شده", children: <SavedReports /> },
        ]}
      />
    </div>
  );
}
