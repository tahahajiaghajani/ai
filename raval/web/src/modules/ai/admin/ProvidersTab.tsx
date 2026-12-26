import { useEffect, useRef, useState } from "react";
import { Alert, App, Button, Card, Col, Form, Input, InputNumber, Modal, Popconfirm, Row, Select, Space, Spin, Switch, Table, Tag, Tooltip, Typography, message } from "antd";
import { ApiOutlined, DeleteOutlined, EditOutlined, PlusOutlined, ReloadOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { faNum } from "@/lib/persian";
import { CAPABILITY_LABELS, msText } from "../labels";
import type { ProviderOptions, ProviderRow, ProviderTestResult } from "../types";
import { looksExternal } from "./network";

const MASK = "••••••••";
const DEFAULT_OPTIONS: ProviderOptions = { external: false, useProxy: false, contextTokens: 0, jsonSchema: "auto" };

const BREAKER: Record<string, { label: string; color: string }> = {
  closed: { label: "سالم", color: "green" },
  halfOpen: { label: "آزمایش دوباره", color: "orange" },
  open: { label: "قطع موقت", color: "red" },
};

export function ProvidersTab() {
  const qc = useQueryClient();
  const providers = useQuery({ queryKey: ["ai-providers"], queryFn: () => api.get<ProviderRow[]>("/ai/admin/providers"), refetchInterval: 10_000 });
  const [editing, setEditing] = useState<ProviderRow | "new" | null>(null);
  const [test, setTest] = useState<{ name: string; result?: ProviderTestResult; running: boolean } | null>(null);

  const refresh = () => Promise.all([qc.invalidateQueries({ queryKey: ["ai-providers"] }), qc.invalidateQueries({ queryKey: ["ai-overview"] })]);

  const runTest = async (name: string, call: () => Promise<ProviderTestResult>) => {
    setTest({ name, running: true });
    try {
      setTest({ name, running: false, result: await call() });
    } catch (e) {
      setTest(null);
      message.error(errorMessage(e));
    }
  };

  if (providers.isLoading) return <Spin />;
  if (providers.error || !providers.data) return <Alert type="error" showIcon title={errorMessage(providers.error)} />;

  return (
    <Card size="small" title="سرویس‌های مدل" extra={<Button type="primary" icon={<PlusOutlined />} onClick={() => setEditing("new")}>سرویس تازه</Button>}>
      <Table<ProviderRow>
        size="small"
        rowKey={(r) => r.provider.id}
        pagination={false}
        scroll={{ x: true }}
        dataSource={providers.data}
        columns={[
          { title: "ترتیب", render: (_, r) => faNum(r.provider.priority), width: 60 },
          {
            title: "نام",
            render: (_, r) => (
              <Space orientation="vertical" size={0}>
                <span>{r.provider.name}</span>
                <Typography.Text type="secondary" className="ltr" style={{ fontSize: 12 }}>{r.provider.managed ? "llama.cpp (bundled)" : r.provider.baseUrl}</Typography.Text>
              </Space>
            ),
          },
          { title: "روشن", render: (_, r) => (r.provider.enabled ? <Tag color="green">روشن</Tag> : <Tag>خاموش</Tag>) },
          {
            title: "مدل‌ها و وضعیت",
            render: (_, r) =>
              r.targets.length === 0 ? (
                <Typography.Text type="secondary">{r.provider.managed ? "مدل فعالی در موتور محلی نیست" : r.provider.enabled ? "در حال حاضر استفاده نمی‌شود" : "—"}</Typography.Text>
              ) : (
                <Space orientation="vertical" size={2}>
                  {r.targets.map((t) => {
                    const b = BREAKER[t.breaker] ?? { label: t.breaker, color: "default" };
                    return (
                      <span key={t.id}>
                        {CAPABILITY_LABELS[t.role]}: <span className="ltr">{t.model}</span> · {faNum(t.capacity)} هم‌زمان{" "}
                        <Tooltip title={t.lastError ?? undefined}>
                          <Tag color={b.color}>{b.label}{t.breaker === "open" && t.retryIn > 0 ? ` (${faNum(t.retryIn)} ثانیه)` : ""}</Tag>
                        </Tooltip>
                      </span>
                    );
                  })}
                </Space>
              ),
          },
          {
            title: "بیرون از بانک",
            render: (_, r) =>
              r.provider.options?.external ? (
                <Tag color="orange">بیرونی</Tag>
              ) : !r.provider.managed && looksExternal(r.provider.baseUrl) ? (
                <Tooltip title="نشانی بیرون از شبکهٔ بانک به نظر می‌رسد، ولی سرویس درون‌سازمانی ثبت شده است: داده‌های شخصی برای آن پوشانده نمی‌شود.">
                  <Tag color="red">درون‌سازمانی؟</Tag>
                </Tooltip>
              ) : (
                <Tag>درون‌سازمانی</Tag>
              ),
          },
          {
            title: "",
            render: (_, r) => (
              <Space size={4}>
                <Tooltip title="آزمون اتصال"><Button size="small" icon={<ApiOutlined />} onClick={() => runTest(r.provider.name, () => api.post(`/ai/admin/providers/${r.provider.id}/test`))} /></Tooltip>
                <Tooltip title="ویرایش"><Button size="small" icon={<EditOutlined />} onClick={() => setEditing(r)} /></Tooltip>
                {r.targets.some((t) => t.breaker !== "closed") && (
                  <Tooltip title="وصل دوباره (بازنشانی قطع موقت)">
                    <Button size="small" icon={<ReloadOutlined />} onClick={async () => { await api.post(`/ai/admin/providers/${r.provider.id}/reset`); await refresh(); }} />
                  </Tooltip>
                )}
                {!r.provider.managed && (
                  <Popconfirm title="سرویس حذف شود؟" onConfirm={async () => {
                    try {
                      await api.del(`/ai/admin/providers/${r.provider.id}`);
                      await refresh();
                    } catch (e) {
                      message.error(errorMessage(e));
                    }
                  }}>
                    <Button size="small" danger icon={<DeleteOutlined />} />
                  </Popconfirm>
                )}
              </Space>
            ),
          },
        ]}
      />
      <Typography.Paragraph type="secondary" style={{ marginTop: 8, marginBottom: 0, fontSize: 12 }}>
        درخواست‌ها به سرویس با ترتیب کمتر می‌روند؛ سرویس‌های هم‌ترتیب بار را میان خود تقسیم می‌کنند و اگر سرویسی پاسخ ندهد، سرویس بعدی جایگزین می‌شود.
      </Typography.Paragraph>
      <ProviderForm
        row={editing}
        onClose={() => setEditing(null)}
        onSaved={async () => {
          setEditing(null);
          await refresh();
        }}
        onTest={(body, id) => runTest(body.name || "سرویس تازه", () => api.post("/ai/admin/providers/test", body, { id }))}
      />
      <Modal open={!!test} title={`آزمون اتصال — ${test?.name ?? ""}`} onCancel={() => setTest(null)} footer={null}>
        {test?.running ? <Spin /> : test?.result && (
          <Space orientation="vertical" style={{ width: "100%" }}>
            <Alert type={test.result.ok ? "success" : "error"} showIcon title={test.result.ok ? "اتصال برقرار است." : "اتصال کامل برقرار نشد."} />
            <Table
              size="small"
              rowKey="name"
              pagination={false}
              dataSource={test.result.checks}
              columns={[
                { title: "بررسی", dataIndex: "name", render: (v) => CAPABILITY_LABELS[v as keyof typeof CAPABILITY_LABELS] ?? (v === "models" ? "فهرست مدل‌ها" : v) },
                { title: "نتیجه", dataIndex: "ok", render: (v) => (v ? <Tag color="green">موفق</Tag> : <Tag color="red">ناموفق</Tag>) },
                { title: "زمان", dataIndex: "ms", render: (v) => msText(v) },
                { title: "جزئیات", dataIndex: "detail", render: (v) => <span dir="auto" style={{ fontSize: 12 }}>{v}</span> },
              ]}
            />
          </Space>
        )}
      </Modal>
    </Card>
  );
}

function ProviderForm({ row, onClose, onSaved, onTest }: { row: ProviderRow | "new" | null; onClose: () => void; onSaved: () => void; onTest: (body: any, id?: string) => void }) {
  const [form] = Form.useForm();
  const { modal } = App.useApp();
  const isNew = row === "new";
  const p = row && row !== "new" ? row.provider : null;
  const managed = !!p?.managed;
  const initial = p
    ? { ...p, apiKey: p.apiKey ? MASK : "", options: { ...DEFAULT_OPTIONS, ...p.options } }
    : { enabled: true, priority: 10, maxConcurrency: 4, models: {}, options: DEFAULT_OPTIONS };
  // the «بیرون از شبکهٔ بانک» switch follows the address until the administrator sets it by hand (in this dialog)
  const externalSetByHand = useRef(false);
  useEffect(() => {
    externalSetByHand.current = false;
  }, [row]);
  const baseUrl = Form.useWatch("baseUrl", form);
  const external = Form.useWatch(["options", "external"], form);
  const body = (v: any) => ({ ...v, models: v.models ?? {}, options: { ...initial.options, ...v.options } });
  const submit = async (b: any) => {
    try {
      if (isNew) await api.post("/ai/admin/providers", b);
      else await api.put(`/ai/admin/providers/${p!.id}`, b);
      message.success("ذخیره شد.");
      onSaved();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const save = async () => {
    const b = body(await form.validateFields());
    if (managed || b.options.external || !looksExternal(b.baseUrl)) return submit(b);
    // an internal provider gets personal identifiers unmasked and is used even when external providers are off
    modal.confirm({
      title: "این نشانی بیرون از شبکهٔ بانک به نظر می‌رسد",
      content: "سرویس درون‌سازمانی بدون پوشاندن کد ملی، کارت، شبا و موبایل و حتی وقتی استفادهٔ سرویس‌های بیرونی خاموش است به کار می‌رود. فقط اگر مطمئنید این نشانی درون شبکهٔ بانک است، درون‌سازمانی ذخیره کنید.",
      okText: "درون‌سازمانی است",
      cancelText: "بازگشت",
      onOk: () => submit({ ...b, confirmInternal: true }),
    });
  };
  return (
    <Modal
      open={!!row}
      title={isNew ? "سرویس مدل تازه (سازگار با OpenAI)" : managed ? "موتور محلی" : `ویرایش ${p?.name}`}
      onCancel={onClose}
      destroyOnHidden
      width={720}
      footer={
        <Space>
          {!managed && <Button icon={<ApiOutlined />} onClick={async () => onTest(body(await form.validateFields()), p?.id)}>آزمون اتصال</Button>}
          <Button onClick={onClose}>انصراف</Button>
          <Button type="primary" onClick={save}>ذخیره</Button>
        </Space>
      }
    >
      <Form
        form={form}
        layout="vertical"
        initialValues={initial}
        preserve={false}
        onValuesChange={(changed) => {
          if (changed.options && "external" in changed.options) externalSetByHand.current = true;
          else if ("baseUrl" in changed && !externalSetByHand.current && !managed) form.setFieldValue(["options", "external"], looksExternal(changed.baseUrl));
        }}
      >
        <Row gutter={12}>
          <Col span={16}><Form.Item name="name" label="نام" rules={[{ required: true }]}><Input /></Form.Item></Col>
          <Col span={8}><Form.Item name="enabled" label="روشن" valuePropName="checked"><Switch /></Form.Item></Col>
        </Row>
        {!managed && (
          <>
            <Form.Item name="baseUrl" label="نشانی سرویس" rules={[{ required: true }]} extra="مثلاً http://10.0.0.5:8000/v1 (vLLM)، http://host:11434/v1 (Ollama)، http://host:1234/v1 (LM Studio)">
              <Input className="ltr" placeholder="http://server:8000/v1" />
            </Form.Item>
            <Form.Item name="apiKey" label="کلید API" extra="رمزگذاری‌شده ذخیره می‌شود؛ برای پاک کردن کلید «-» بنویسید.">
              <Input.Password className="ltr" autoComplete="new-password" />
            </Form.Item>
            <Typography.Text strong>نام مدل‌ها روی این سرویس</Typography.Text>
            <Row gutter={12} style={{ marginTop: 8 }}>
              <Col xs={24} md={12}><Form.Item name={["models", "chat"]} label={CAPABILITY_LABELS.chat}><Input className="ltr" /></Form.Item></Col>
              <Col xs={24} md={12}><Form.Item name={["models", "chatLarge"]} label={CAPABILITY_LABELS.chatLarge}><Input className="ltr" /></Form.Item></Col>
              <Col xs={24} md={12}><Form.Item name={["models", "embed"]} label={CAPABILITY_LABELS.embed}><Input className="ltr" /></Form.Item></Col>
              <Col xs={24} md={12}><Form.Item name={["models", "rerank"]} label={CAPABILITY_LABELS.rerank}><Input className="ltr" /></Form.Item></Col>
            </Row>
          </>
        )}
        <Row gutter={12}>
          <Col xs={12} md={8}><Form.Item name="priority" label="ترتیب" extra="کمتر = زودتر"><InputNumber min={-1000} max={1000} style={{ width: "100%" }} /></Form.Item></Col>
          {!managed && <Col xs={12} md={8}><Form.Item name="maxConcurrency" label="درخواست هم‌زمان"><InputNumber min={1} max={256} style={{ width: "100%" }} /></Form.Item></Col>}
          {!managed && <Col xs={12} md={8}><Form.Item name={["options", "contextTokens"]} label="طول متن مدل (توکن)" extra="۰ = نامعلوم"><InputNumber min={0} style={{ width: "100%" }} /></Form.Item></Col>}
        </Row>
        {!managed && (
          <Row gutter={12}>
            <Col xs={12} md={8}>
              <Form.Item name={["options", "external"]} label="بیرون از شبکهٔ بانک" valuePropName="checked"
                extra={!external && looksExternal(baseUrl) ? <Typography.Text type="warning">نشانی بیرونی به نظر می‌رسد</Typography.Text> : undefined}>
                <Switch />
              </Form.Item>
            </Col>
            <Col xs={12} md={8}><Form.Item name={["options", "useProxy"]} label="از راه پراکسی" valuePropName="checked"><Switch /></Form.Item></Col>
            <Col xs={24} md={8}>
              <Form.Item name={["options", "jsonSchema"]} label="خروجی ساخت‌یافته">
                <Select options={[{ value: "auto", label: "خودکار" }, { value: "on", label: "response_format" }, { value: "off", label: "فقط دستور متنی" }]} />
              </Form.Item>
            </Col>
          </Row>
        )}
      </Form>
    </Modal>
  );
}
