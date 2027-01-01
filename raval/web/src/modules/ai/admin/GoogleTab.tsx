import { useEffect, useState } from "react";
import { Alert, Button, Card, Collapse, Form, Input, Popconfirm, Select, Space, Spin, Table, Tag, Tooltip, Typography, message } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, CloseOutlined, DisconnectOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "react-router";
import { api, ApiError, errorMessage } from "@/app/api";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { guidePath } from "@/modules/admin/guide";
import { CAPABILITY_LABELS } from "../labels";
import type { GoogleConnection, GoogleModel, GoogleTest } from "../types";
import { TestChecks } from "./TestChecks";

const KEYS_PAGE = "https://aistudio.google.com/apikey";

/** What the form holds: the key only while a new one is typed. */
interface Values {
  apiKey?: string;
  models: string[];
  embed?: string;
  large?: string;
}

const STATE: Record<string, { label: string; color: string }> = {
  ready: { label: "آماده", color: "green" },
  resting: { label: "در استراحت", color: "orange" },
  failing: { label: "قطع موقت", color: "red" },
};

/**
 * «Google AI Studio»: the web edition's AI service as one thing (server: GoogleAdmin) — a key, the chat models in the order
 * they are asked, the model of the documents' semantic search. «آزمایش و ذخیره» asks Google first and keeps what it took:
 * a key Google refuses, or whose every question it refuses, never takes the place of one that works.
 */
export function GoogleTab() {
  const qc = useQueryClient();
  const google = useQuery({ queryKey: ["ai-google"], queryFn: () => api.get<GoogleConnection>("/ai/admin/google"), refetchInterval: 30_000 });
  const [form] = Form.useForm<Values>();
  const [busy, setBusy] = useState<"test" | "save" | null>(null);
  const [test, setTest] = useState<{ result: GoogleTest; saved: boolean } | null>(null);
  const d = google.data;
  const connected = !!d?.provider;

  // the stored values, once read and after each save; what is being typed is left alone by the rereads between
  const stamp = d ? d.provider?.updatedAt ?? "none" : null;
  useEffect(() => {
    if (!d) return;
    form.setFieldsValue(d.provider
      ? { apiKey: undefined, models: d.provider.models, embed: d.provider.embed ?? undefined, large: d.provider.large ?? undefined }
      : { apiKey: undefined, models: d.defaults.models, embed: d.defaults.embed, large: undefined });
  }, [stamp]);

  if (google.isLoading) return <Spin />;
  if (google.error || !d) return <Alert type="error" showIcon title={errorMessage(google.error)} />;

  const refused = (e: unknown) => {
    // an error of a field is shown at it
    if (e instanceof ApiError && e.errors) form.setFields(Object.entries(e.errors).map(([name, errors]) => ({ name: name as keyof Values, errors })));
    message.error(errorMessage(e));
  };
  const body = (v: Values, enabled = true) => ({ apiKey: v.apiKey || undefined, models: v.models, embed: v.embed, large: v.large, enabled });
  const keep = async (v: Values, enabled = true) => {
    await api.put("/ai/admin/google", body(v, enabled));
    await qc.invalidateQueries({ predicate: (q) => String(q.queryKey[0]).startsWith("ai-") });
  };
  const submit = async (save: boolean) => {
    const v = await form.validateFields().catch(() => null);
    if (!v) return;
    setBusy(save ? "save" : "test");
    try {
      const result = await api.post<GoogleTest>("/ai/admin/google/test", body(v));
      // a model that did not answer is told, and the rest work without it
      if (save && result.taken) await keep(v);
      setTest({ result, saved: save && result.taken });
    } catch (e) {
      refused(e);
    } finally {
      setBusy(null);
    }
  };
  const saveAnyway = async (enabled: boolean) => {
    const v = await form.validateFields().catch(() => null);
    if (!v) return;
    setBusy("save");
    try {
      await keep(v, enabled);
      setTest(null);
      message.success(enabled ? "اتصال ذخیره شد." : "اتصال خاموش شد.");
    } catch (e) {
      refused(e);
    } finally {
      setBusy(null);
    }
  };

  const chat = d.known.filter((m) => m.use === "chat");
  const embeds = d.known.filter((m) => m.use === "embed");
  const others = (test?.result.available ?? []).filter((id) => !d.known.some((m) => m.id === id));
  const on = connected && d.provider!.enabled && d.aiEnabled && d.allowed;
  return (
    <Space orientation="vertical" size={16} style={{ width: "100%" }}>
      <Card size="small" title={<Space><span className="ltr">Google AI Studio</span>{connected ? <Tag color={on ? "green" : "default"}>{on ? "وصل" : "خاموش"}</Tag> : <Tag>وصل نشده</Tag>}</Space>}
        extra={<Link to={guidePath("google")}>راهنمای گام‌به‌گام</Link>}>
        <Form form={form} layout="vertical" style={{ maxWidth: 760 }} disabled={busy !== null} onFinish={() => submit(true)}>
          <Form.Item name="apiKey" label="کلید API" rules={[{ required: !connected, message: "کلید API را بگذارید." }]}
            extra={<>کلید را در <a href={KEYS_PAGE} target="_blank" rel="noopener noreferrer" className="ltr">aistudio.google.com/apikey</a> بسازید. رمزشده نگه داشته می‌شود و دوباره نشان داده نمی‌شود.</>}>
            <Input.Password className="ltr" autoComplete="new-password" placeholder={connected ? "•••••••• (برای عوض کردن، کلید تازه را بگذارید)" : "AQ.…"} />
          </Form.Item>
          <Form.Item name="models" label="مدل‌های گفتگو، به ترتیب" rules={[{ required: true, message: "دست‌کم یک مدل انتخاب کنید." }]}
            extra="سهمیهٔ رایگان هر مدل جداست: هر مدلی که سهمیهٔ امروزش تمام شود کنار می‌رود و مدل بعدی پاسخ می‌دهد.">
            <ModelChain known={chat} others={others} max={d.maxModels} />
          </Form.Item>
          <Form.Item name="embed" label="مدل جست‌وجوی معنایی اسناد" extra="بدون آن، اسناد فقط با خود واژه‌ها پیدا می‌شوند. با عوض کردنش همهٔ اسناد دوباره نمایه می‌شوند.">
            <Select allowClear placeholder="بدون جست‌وجوی معنایی" options={embeds.map(option)} />
          </Form.Item>
          <Collapse ghost size="small" style={{ marginInlineStart: -12 }} items={[{
            key: "more", label: "مدل قوی‌تر برای حالت «دقیق» دستیار (اختیاری)", forceRender: true,
            children: (
              <Form.Item name="large" extra="وقتی کسی در «دستیار هوشمند» حالت «دقیق» را انتخاب کند، این مدل پاسخ می‌دهد. خالی یعنی همان مدل‌های گفتگو." style={{ marginBottom: 0 }}>
                <Select allowClear showSearch placeholder="همان مدل‌های گفتگو" options={[...chat.map(option), ...others.map((id) => ({ value: id, label: <span className="ltr">{id}</span> }))]} />
              </Form.Item>
            ),
          }]} />
          <Alert type="warning" showIcon style={{ marginBlock: 12 }}
            title="متن‌هایی که هوش مصنوعی با آن‌ها کار می‌کند به Google فرستاده می‌شود."
            description={<>در پلن رایگان، Google این متن‌ها را برای بهتر کردن محصولاتش به کار می‌برد و ممکن است کسی آن‌ها را بخواند؛ با دادهٔ محرمانه از پلن پرداختی استفاده کنید. {d.masked ? "کد ملی، کارت، شبا، موبایل و ایمیل پیش از ارسال پوشانده می‌شود." : "پوشاندن دادهٔ شخصی در «تنظیمات» خاموش است."}</>} />
          <Space wrap>
            <Button type="primary" htmlType="submit" loading={busy === "save"}>آزمایش و ذخیره</Button>
            <Button onClick={() => submit(false)} loading={busy === "test"}>فقط آزمایش</Button>
            {on && (
              <Popconfirm title="هوش مصنوعی Google خاموش شود؟" description="کلید می‌ماند و با «آزمایش و ذخیره» دوباره روشن می‌شود." onConfirm={() => saveAnyway(false)}>
                <Button type="text" danger icon={<DisconnectOutlined />}>خاموش کردن</Button>
              </Popconfirm>
            )}
          </Space>
        </Form>
      </Card>

      {test && (
        <Card size="small" title="نتیجهٔ آزمایش">
          <Alert showIcon style={{ marginBottom: 12 }} type={test.result.ok ? "success" : test.result.taken ? "warning" : "error"}
            title={test.result.ok ? (test.saved ? "همه‌چیز کار می‌کند و ذخیره شد." : "همه‌چیز کار می‌کند.")
              : test.result.taken ? `کلید پذیرفته شد، ولی همهٔ مدل‌ها پاسخ ندادند.${test.saved ? " ذخیره شد." : ""}`
              : test.result.checks[0]?.ok ? "Google کلید را شناخت، ولی هیچ مدل گفتگویی با آن پاسخ نداد. چیزی ذخیره نشد." : "اتصال برقرار نشد و چیزی ذخیره نشد."}
            action={!test.result.taken && !test.saved ? <Button size="small" onClick={() => saveAnyway(true)} disabled={busy !== null}>با این حال ذخیره شود</Button> : undefined} />
          <TestChecks checks={test.result.checks} />
        </Card>
      )}

      {connected && d.targets.length > 0 && (
        <Card size="small" title="وضعیت مدل‌ها" extra={<Typography.Text type="secondary">سهمیهٔ روزانه {formatJalali(d.resetAt, true)} از نو شروع می‌شود</Typography.Text>}>
          <Table size="small" rowKey={(t) => `${t.role}:${t.model}`} pagination={false} scroll={{ x: true }} dataSource={d.targets}
            columns={[
              { title: "کار", render: (_, t) => CAPABILITY_LABELS[t.role] },
              { title: "مدل", render: (_, t) => <span className="ltr" style={{ whiteSpace: "nowrap" }}>{t.model}</span> },
              {
                title: "وضعیت",
                render: (_, t) => (
                  <Space size={4} style={{ whiteSpace: "nowrap" }}>
                    <Tag color={STATE[t.state]?.color}>{STATE[t.state]?.label ?? t.state}</Tag>
                    {t.until && <Typography.Text type="secondary">تا {formatJalali(t.until, true)}</Typography.Text>}
                  </Space>
                ),
              },
              { title: "آخرین خطا", render: (_, t) => t.lastError && <div className="muted" style={{ minWidth: 200 }}>{t.lastError}</div> },
            ]} />
        </Card>
      )}
    </Space>
  );
}

const option = (m: GoogleModel) => ({ value: m.id, label: <><span className="ltr">{m.id}</span>{!m.free && " (پرداختی)"} <Typography.Text type="secondary">{m.note}</Typography.Text></> });

/** The chat models as an ordered list: the first is asked first. */
function ModelChain({ value = [], onChange, known, others, max }: { value?: string[]; onChange?: (v: string[]) => void; known: GoogleModel[]; others: string[]; max: number }) {
  const move = (from: number, to: number) => {
    const next = [...value];
    next.splice(to, 0, ...next.splice(from, 1));
    onChange?.(next);
  };
  const left = [...known.filter((m) => !value.includes(m.id)).map(option), ...others.filter((id) => !value.includes(id)).map((id) => ({ value: id, label: <span className="ltr">{id}</span> }))];
  return (
    <Space orientation="vertical" size={6} style={{ width: "100%" }}>
      {value.map((id, i) => {
        const m = known.find((k) => k.id === id);
        return (
          <div key={id} style={{ display: "flex", alignItems: "center", gap: 8 }}>
            <span className="muted" style={{ minWidth: 20 }}>{faNum(i + 1)}.</span>
            <span className="ltr" style={{ fontWeight: 600 }}>{id}</span>
            {m && !m.free && <Tag color="gold">پرداختی</Tag>}
            <Typography.Text type="secondary" ellipsis style={{ flex: 1, minWidth: 0 }}>{m?.note}</Typography.Text>
            <Tooltip title="زودتر"><Button size="small" type="text" icon={<ArrowUpOutlined />} aria-label={`${id}: زودتر`} disabled={i === 0} onClick={() => move(i, i - 1)} /></Tooltip>
            <Tooltip title="دیرتر"><Button size="small" type="text" icon={<ArrowDownOutlined />} aria-label={`${id}: دیرتر`} disabled={i === value.length - 1} onClick={() => move(i, i + 1)} /></Tooltip>
            <Tooltip title="برداشتن"><Button size="small" type="text" danger icon={<CloseOutlined />} aria-label={`${id}: برداشتن`} onClick={() => onChange?.(value.filter((x) => x !== id))} /></Tooltip>
          </div>
        );
      })}
      {value.length < max && left.length > 0 && (
        <Select value={null} showSearch placeholder="افزودن مدل" style={{ width: "100%" }} options={left} onChange={(id: string | null) => id && onChange?.([...value, id])} />
      )}
    </Space>
  );
}
