import { useEffect, useRef, useState } from "react";
import { Alert, Button, Card, Col, Collapse, Divider, Form, Input, InputNumber, Modal, Row, Select, Space, Spin, Switch, Table, Tag, Typography, message } from "antd";
import { EditOutlined, SaveOutlined, UndoOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { isWeb } from "@/app/edition";
import { formatJalali } from "@/lib/jalali";
import { SettingsHistoryButton, fieldLabels } from "@/components/SettingsHistory";
import { FEATURE_LABELS, featureOn } from "../labels";
import type { AiSettings, PromptInfo } from "../types";
import { settingsBody } from "./settingsBody";

const num = (label: string, name: keyof AiSettings, extra?: string, min = 0, max?: number) => (
  <Col xs={24} md={12} xl={8} key={name}>
    <Form.Item name={name} label={label} extra={extra} rules={[{ required: true, message: `«${label}» را وارد کنید.` }]}>
      <InputNumber min={min} max={max} style={{ width: "100%" }} />
    </Form.Item>
  </Col>
);

/** Fields inside the collapsed panels (an error there opens its panel). */
const PANEL_FIELDS: Record<string, string[]> = {
  timeouts: ["interactiveTimeoutSeconds", "standardTimeoutSeconds", "backgroundTimeoutSeconds", "bulkTimeoutSeconds", "stallTimeoutSeconds",
    "brownoutMaxTokens", "brownoutContextTokens", "assistantMaxTokens", "assistantMaxInputChars"],
  runtime: ["backend", "slots", "contextPerSlot", "threads", "gpuLayers", "loadTimeoutSeconds", "idleUnloadMinutes", "unloadIdleOnlyUnderPressure", "preloadChat", "extraArgs"],
};

/** The "ai" settings section (/api/admin/settings/ai) and prompt overrides. */
export function SettingsTab() {
  const qc = useQueryClient();
  const settings = useQuery({ queryKey: ["ai-settings"], queryFn: () => api.get<AiSettings>("/admin/settings/ai") });
  const [form] = Form.useForm();
  const [saving, setSaving] = useState(false);
  const [open, setOpen] = useState<string[]>([]);
  const fields = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (settings.data) form.setFieldsValue({ ...settings.data, extraArgs: settings.data.extraArgs.join(" ") });
  }, [settings.data, form]);

  if (settings.isLoading) return <Spin />;
  if (settings.error || !settings.data) return <Alert type="error" showIcon title={errorMessage(settings.error)} />;

  const save = async () => {
    try {
      await form.validateFields();
    } catch (e) {
      // a field of a collapsed panel: open it and say which field
      const first = (e as { errorFields?: { name: (string | number)[]; errors: string[] }[] }).errorFields?.[0];
      if (!first) return;
      const panel = Object.keys(PANEL_FIELDS).find((k) => PANEL_FIELDS[k].includes(String(first.name[0])));
      if (panel) setOpen((o) => (o.includes(panel) ? o : [...o, panel]));
      message.error(first.errors[0]);
      return;
    }
    setSaving(true);
    try {
      // the whole store: fields of panels never opened are not in validateFields' result
      const body = settingsBody(settings.data!, form.getFieldsValue(true));
      await api.put("/admin/settings/ai", body);
      message.success(isWeb() ? "تنظیمات ذخیره شد." : "تنظیمات ذخیره شد؛ بخش موتور محلی پس از راه‌اندازی دوبارهٔ مدل اعمال می‌شود.");
      await qc.invalidateQueries({ predicate: (q) => String(q.queryKey[0]).startsWith("ai-") });
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };

  const features = Object.keys(FEATURE_LABELS);
  return (
    <Space orientation="vertical" size={16} style={{ width: "100%" }}>
      <Card size="small" title="تنظیمات هوش مصنوعی" extra={
        <Space wrap>
          <Button type="primary" icon={<SaveOutlined />} loading={saving} onClick={save}>ذخیره</Button>
          {/* a restored version replaces the form's values like a save does */}
          <SettingsHistoryButton section="ai" labels={() => ({ features: "قابلیت‌ها", ...fieldLabels(fields.current) })}
            onRestored={() => qc.invalidateQueries({ predicate: (q) => String(q.queryKey[0]).startsWith("ai-") })} />
        </Space>
      }>
        <div ref={fields}>
        <Form form={form} layout="vertical">
          <Row gutter={16}>
            <Col xs={24} md={8}>
              <Form.Item name="enabled" label="هوش مصنوعی روشن باشد" valuePropName="checked"><Switch /></Form.Item>
            </Col>
            <Col xs={24} md={8}>
              <Form.Item name="sensitiveData" label="داده‌های شخصی" extra="پوشاندن کد ملی، کارت، شبا، موبایل و ایمیل پیش از ارسال">
                <Select options={[
                  { value: "redact_external", label: "پوشاندن برای سرویس‌های بیرونی" },
                  { value: "redact_all", label: "پوشاندن برای همهٔ سرویس‌ها" },
                  { value: "none", label: "بدون پوشاندن" },
                ]} />
              </Form.Item>
            </Col>
            <Col xs={24} md={8}>
              <Form.Item name="allowExternalProviders" label="استفاده از سرویس‌های بیرون از بانک" valuePropName="checked"><Switch /></Form.Item>
            </Col>
          </Row>
          <Divider titlePlacement="start">قابلیت‌ها</Divider>
          <Row gutter={16}>
            {features.map((f) => (
              <Col xs={24} md={12} xl={8} key={f}>
                <Form.Item name={["features", f]} label={FEATURE_LABELS[f]} valuePropName="checked" initialValue={featureOn(settings.data!.features, f)}>
                  <Switch />
                </Form.Item>
              </Col>
            ))}
          </Row>
          <Divider titlePlacement="start">صف و سهمیه</Divider>
          <Row gutter={16}>
            {num("سهمیهٔ روزانهٔ هر نفر (توکن)", "dailyTokenQuota", "۰ = نامحدود")}
            {num("درخواست هم‌زمان هر نفر", "perUserConcurrency", undefined, 1, 50)}
            {num("slotهای رزرو برای کار تعاملی", "reservedInteractiveSlots", undefined, 0, 16)}
            {num("بیشینهٔ صف", "maxQueue", undefined, 1)}
            {num("بیشینهٔ صف هر نفر", "maxQueuePerUser", undefined, 1)}
            {num("بیشینهٔ انتظار درخواست تعاملی (ثانیه)", "maxInteractiveWaitSeconds", "بیشتر از این: پاسخ «شلوغ است» و مسیر بدون هوش مصنوعی")}
            {num("ارتقای اولویت پس از انتظار (ثانیه)", "agingSeconds", undefined, 1)}
            {num("اندازهٔ دستهٔ embedding", "embedBatchSize", undefined, 1, 512)}
          </Row>
          <Row gutter={16}>
            <Col xs={24} md={12} xl={8}>
              <Form.Item name="adaptiveConcurrency" label="هم‌زمانی تطبیقی (کاهش هنگام کندی مدل)" valuePropName="checked"><Switch /></Form.Item>
            </Col>
            {num("هدف زمان تا نخستین توکن (میلی‌ثانیه)", "targetFirstTokenMs", undefined, 100)}
            {num("کمینهٔ سرعت تولید (توکن در ثانیه)", "minTokensPerSecond")}
          </Row>
          <Collapse
            ghost
            activeKey={open}
            onChange={(keys) => setOpen(Array.isArray(keys) ? keys.map(String) : [String(keys)])}
            items={[
              {
                key: "timeouts",
                label: "مهلت‌ها و حالت اضطرار حافظه",
                forceRender: true,
                children: (
                  <Row gutter={16}>
                    {num("مهلت تعاملی (ثانیه)", "interactiveTimeoutSeconds", undefined, 5)}
                    {num("مهلت عادی (ثانیه)", "standardTimeoutSeconds", undefined, 5)}
                    {num("مهلت پس‌زمینه (ثانیه)", "backgroundTimeoutSeconds", undefined, 5)}
                    {num("مهلت انبوه (ثانیه)", "bulkTimeoutSeconds", undefined, 5)}
                    {num("توقف پاسخ مدل (ثانیه)", "stallTimeoutSeconds", "بی‌پاسخی بیشتر از این: سرویس بعدی", 10)}
                    {num("پاسخ در فشار بحرانی حافظه (توکن)", "brownoutMaxTokens", undefined, 32)}
                    {num("متن ورودی در فشار بحرانی (توکن)", "brownoutContextTokens", undefined, 256)}
                    {num("بیشینهٔ پاسخ دستیار (توکن)", "assistantMaxTokens", undefined, 16)}
                    {num("بیشینهٔ متن گفتگوی دستیار (نویسه)", "assistantMaxInputChars", undefined, 500)}
                  </Row>
                ),
              },
              // no local runtime in the web edition (its values stay as they are)
              ...(isWeb() ? [] : [{
                key: "runtime",
                label: "موتور محلی (llama.cpp)",
                forceRender: true,
                children: (
                  <Row gutter={16}>
                    <Col xs={24} md={12} xl={8}>
                      <Form.Item name="backend" label="شتاب‌دهنده">
                        <Select options={[{ value: "auto", label: "خودکار" }, { value: "cuda", label: "NVIDIA CUDA" }, { value: "vulkan", label: "Vulkan" }, { value: "cpu", label: "فقط پردازنده" }]} />
                      </Form.Item>
                    </Col>
                    {num("slotهای مدل گفتگو", "slots", "۰ = از نمایهٔ سخت‌افزار")}
                    {num("طول متن هر slot", "contextPerSlot", "۰ = از نمایهٔ سخت‌افزار")}
                    {num("رشته‌های پردازشی", "threads", "۰ = از نمایهٔ سخت‌افزار")}
                    {num("لایه‌های روی GPU", "gpuLayers", "۱- = خودکار از حافظهٔ گرافیکی", -1)}
                    {num("مهلت بارگذاری مدل (ثانیه)", "loadTimeoutSeconds", undefined, 30)}
                    {num("خروج مدل بی‌کار از حافظه (دقیقه)", "idleUnloadMinutes", "۰ = هرگز")}
                    <Col xs={24} md={12} xl={8}>
                      <Form.Item name="unloadIdleOnlyUnderPressure" label="فقط هنگام کمبود حافظه" valuePropName="checked"><Switch /></Form.Item>
                    </Col>
                    <Col xs={24} md={12} xl={8}>
                      <Form.Item name="preloadChat" label="بارگذاری مدل گفتگو با شروع سرویس" valuePropName="checked"><Switch /></Form.Item>
                    </Col>
                    <Col span={24}>
                      <Form.Item name="extraArgs" label="آرگومان‌های اضافی llama-server" extra="مثلاً --jinja -fa on">
                        <Input className="ltr" />
                      </Form.Item>
                    </Col>
                  </Row>
                ),
              }]),
            ]}
          />
        </Form>
        </div>
      </Card>
      <PromptsCard />
    </Space>
  );
}

function PromptsCard() {
  const qc = useQueryClient();
  const prompts = useQuery({ queryKey: ["ai-prompts"], queryFn: () => api.get<PromptInfo[]>("/ai/admin/prompts") });
  const [edit, setEdit] = useState<PromptInfo | null>(null);
  const [text, setText] = useState("");
  const save = async () => {
    const p = edit!;
    try {
      await api.put(`/ai/admin/prompts/${p.key}`, { template: text });
      setEdit(null);
      message.success(`«${p.title}» ذخیره شد.`);
      await qc.invalidateQueries({ queryKey: ["ai-prompts"] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  const reset = async (p: PromptInfo) => {
    try {
      await api.del(`/ai/admin/prompts/${p.key}`);
      message.success(`«${p.title}» به متن پیش‌فرض بازگشت.`);
      await qc.invalidateQueries({ queryKey: ["ai-prompts"] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <Card size="small" title="دستورهای مدل (prompt)">
      <Table<PromptInfo>
        size="small"
        rowKey="key"
        loading={prompts.isLoading}
        pagination={false}
        dataSource={prompts.data ?? []}
        columns={[
          { title: "دستور", render: (_, p) => <Space orientation="vertical" size={0}><span>{p.title}</span><Typography.Text type="secondary" className="ltr" style={{ fontSize: 12 }}>{p.key}</Typography.Text></Space> },
          { title: "وضعیت", render: (_, p) => (p.override ? <Tag color="blue">تغییریافته {p.updatedAt && `(${formatJalali(p.updatedAt)})`}</Tag> : <Tag>پیش‌فرض</Tag>) },
          {
            title: "",
            render: (_, p) => (
              <Space size={4}>
                <Button size="small" icon={<EditOutlined />} onClick={() => { setEdit(p); setText(p.override ?? p.default); }}>ویرایش</Button>
                {p.override && <Button size="small" icon={<UndoOutlined />} onClick={() => reset(p)}>بازگشت به پیش‌فرض</Button>}
              </Space>
            ),
          },
        ]}
      />
      <Modal open={!!edit} title={edit?.title} onCancel={() => setEdit(null)} onOk={save} okText="ذخیره" width={760} destroyOnHidden>
        {edit?.description && <Typography.Paragraph type="secondary">{edit.description}</Typography.Paragraph>}
        <Input.TextArea value={text} onChange={(e) => setText(e.target.value)} autoSize={{ minRows: 8, maxRows: 24 }} dir="auto" />
      </Modal>
    </Card>
  );
}
