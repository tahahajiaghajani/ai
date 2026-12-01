import { Card, Checkbox, Col, Form, InputNumber, Row, Select, Space, Tabs } from "antd";
import { useSearchParams } from "react-router";
import { PageHeader } from "@/components/PageHeader";
import { isHostPattern, normalizeHosts } from "../hosts";
import { SecretInput, SettingsForm } from "../shared";

/**
 * What leaves the server and what runs on its own (permission «integrations»): the process settings (allow-list of
 * hosts for service tasks and webhooks, timeouts, attempts, AI in processes, engine limits) and the automation rules.
 */
export default function IntegrationsPage() {
  const [params, setParams] = useSearchParams();
  return (
    <div className="page">
      <PageHeader title="یکپارچه‌سازی" />
      <Tabs activeKey={params.get("tab") ?? "process"} onChange={(k) => setParams({ tab: k }, { replace: true })} destroyOnHidden items={[
        { key: "process", label: "تنظیمات فرایندها", children: <ProcessSettingsForm /> },
        { key: "automation", label: "اتوماسیون", children: <AutomationSettingsForm /> },
      ]} />
    </div>
  );
}

const required = [{ required: true, message: "مقدار لازم است." }];

/** A whole number the server needs (an empty input would not be read as one). */
function Count({ name, label, min, max }: { name: string; label: string; min: number; max: number }) {
  return (
    <Form.Item name={name} label={label} rules={required}>
      <InputNumber min={min} max={max} precision={0} style={{ width: 140 }} />
    </Form.Item>
  );
}

const hostsRule = {
  validator: (_: unknown, value?: string[]) => {
    const bad = (value ?? []).filter((h) => !isHostPattern(h));
    return bad.length === 0
      ? Promise.resolve()
      : Promise.reject(new Error(`${bad.map((h) => `«${h}»`).join("، ")} نام میزبان نیست؛ مانند esb.bank.local یا ‎*.bank.local بنویسید.`));
  },
};

/** The allow-list as the server matches it, also for entries stored before (through the API) with a scheme or a path. */
const hostsIn = (v: any) => ({ ...v, connectorAllowedHosts: normalizeHosts(v.connectorAllowedHosts ?? []) });

function ProcessSettingsForm() {
  return (
    <SettingsForm section="process" title="تنظیمات فرایندها" transformIn={hostsIn} transformOut={hostsIn}>
      <Card size="small" type="inner" title="فراخوانی سرویس‌های بیرونی" style={{ marginBottom: 16 }}>
        <Form.Item name="connectorAllowedHosts" label="میزبان‌های مجاز" normalize={(v?: string[]) => normalizeHosts(v ?? [])} rules={[hostsRule]}
          extra="نام کامل میزبان یا ‎*.دامنه. فهرست خالی: وظیفهٔ سرویس فرایندها هر میزبانی را فرا می‌خواند و وب‌هوک قاعده‌های اتوماسیون هیچ میزبانی را.">
          <Select mode="tags" className="ltr" tokenSeparators={[",", "،", " ", "\n"]} notFoundContent={null} placeholder="esb.bank.local" />
        </Form.Item>
        <Space wrap size="large">
          <Count name="connectorTimeoutSeconds" label="مهلت پاسخ (ثانیه)" min={1} max={600} />
          <Count name="connectorMaxResponseKb" label="بیشترین اندازهٔ پاسخ (کیلوبایت)" min={16} max={102400} />
          <Count name="connectorRetries" label="دفعات تلاش پیش از ثبت خطا" min={1} max={20} />
        </Space>
      </Card>
      <Card size="small" type="inner" title="هوش مصنوعی در فرایندها" style={{ marginBottom: 16 }}>
        <Space wrap size="large">
          <Form.Item name="aiProcessGeneration" valuePropName="checked" noStyle><Checkbox>ساخت فرایند از توضیح</Checkbox></Form.Item>
          <Form.Item name="aiCaseSummary" valuePropName="checked" noStyle><Checkbox>خلاصهٔ پرونده</Checkbox></Form.Item>
          <Form.Item name="aiTasks" valuePropName="checked" noStyle><Checkbox>وظیفهٔ هوش مصنوعی در فرایند</Checkbox></Form.Item>
        </Space>
      </Card>
      <Card size="small" type="inner" title="حدود موتور فرایند" style={{ marginBottom: 16 }}>
        <Row gutter={16}>
          <Col xs={24} md={12}><Count name="maxStepsPerTransaction" label="بیشترین گام در یک تراکنش (جلوگیری از حلقه)" min={100} max={1000000} /></Col>
          <Col xs={24} md={12}><Count name="livePushLimit" label="بیشترین افراد برای خبر زندهٔ کار گروهی تازه" min={0} max={10000} /></Col>
        </Row>
      </Card>
    </SettingsForm>
  );
}

function AutomationSettingsForm() {
  return (
    <SettingsForm section="automation" title="قاعده‌های اتوماسیون">
      <Form.Item name="enabled" valuePropName="checked" extra="خاموش: هیچ قاعده‌ای اجرا نمی‌شود و رویدادها کنار گذاشته می‌شوند.">
        <Checkbox>قاعده‌ها اجرا شوند</Checkbox>
      </Form.Item>
      <Row gutter={16}>
        <Col xs={24} md={8}><Count name="maxChainDepth" label="بیشترین عمق زنجیرهٔ قاعده‌ها" min={1} max={3} /></Col>
        <Col xs={24} md={8}><Count name="defaultRateLimit" label="سقف پیش‌فرض اجرا برای هر رکورد در ساعت" min={1} max={1000} /></Col>
        <Col xs={24} md={8}><Count name="maxRunsPerRulePerHour" label="سقف اجرای هر قاعده در ساعت" min={1} max={1000000} /></Col>
        <Col xs={24} md={8}><Count name="maxRecipients" label="بیشترین گیرندهٔ یک اعلان" min={1} max={5000} /></Col>
        <Col xs={24} md={8}><Count name="scheduleBatch" label="رکورد در هر دور زمان‌بندی" min={1} max={5000} /></Col>
        <Col xs={24} md={8}><Count name="dispatchSeconds" label="فاصلهٔ خواندن رویدادها (ثانیه)" min={1} max={60} /></Col>
        <Col xs={24} md={8}><Count name="keepRunsDays" label="نگهداری سابقهٔ اجرا (روز)" min={7} max={3650} /></Col>
        <Col xs={24} md={8}><Count name="keepSkippedRunsDays" label="نگهداری اجراهای انجام‌نشده (روز)" min={1} max={3650} /></Col>
      </Row>
      <Form.Item name="webhookSigningSecret" label="کلید امضای وب‌هوک‌ها" extra="با کلید، هر وب‌هوک سرآیند X-Raval-Signature (HMAC-SHA256 بدنه) دارد.">
        <SecretInput placeholder="خالی: بدون امضا" />
      </Form.Item>
    </SettingsForm>
  );
}
