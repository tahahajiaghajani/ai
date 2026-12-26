import { Alert, Button, Card, Col, Empty, Popconfirm, Progress, Row, Space, Spin, Statistic, Table, Tag, Tooltip, Typography, message } from "antd";
import { CloseOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { faNum } from "@/lib/persian";
import { CAPABILITY_LABELS, PRESSURE_LABELS, PRIORITIES, PRIORITY_COLORS, PRIORITY_LABELS, featureLabel, msText, secondsText, stateColor, stateLabel } from "../labels";
import type { QueueItem, QueueResponse, TargetSnapshot } from "../types";

/** A duration as a statistic: the number large, the unit small. */
const seconds = (ms: number) => (ms < 1000 ? { value: faNum(Math.round(ms)), suffix: "میلی‌ثانیه" } : { value: faNum(ms / 1000, 1), suffix: "ثانیه" });

/** The scheduler right now (polled every 2 seconds). */
export function QueueTab() {
  const queue = useQuery({ queryKey: ["ai-queue"], queryFn: () => api.get<QueueResponse>("/ai/admin/queue"), refetchInterval: 2000 });
  if (queue.isLoading) return <Spin />;
  if (queue.error || !queue.data) return <Alert type="error" showIcon title={errorMessage(queue.error)} />;
  const q = queue.data;
  const m = q.metrics;
  const pressure = PRESSURE_LABELS[q.pressure] ?? { label: q.pressure, color: "default" };

  const cancel = async (id: number) => {
    try {
      await api.post(`/ai/admin/queue/${id}/cancel`);
      await queue.refetch();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  return (
    <Space orientation="vertical" size={16} style={{ width: "100%" }}>
      <Row gutter={[12, 12]}>
        {([
          { title: "در صف", value: faNum(q.waiting) },
          { title: "در حال پاسخ", value: faNum(q.running) },
          { title: "انتظار میانه", ...seconds(m.waitP50Ms) },
          { title: "انتظار ۹۵٪", ...seconds(m.waitP95Ms) },
          { title: "توکن در ثانیه (دقیقهٔ اخیر)", value: faNum(m.tokensPerSecond, 1) },
          { title: "سرعت تولید هر پاسخ", value: faNum(m.generationTokensPerSecond, 1), suffix: "توکن/ثانیه" },
          { title: "موفق در ساعت اخیر", value: faNum(m.completedLastHour) },
          { title: "ردشده / خطا در ساعت اخیر", value: `${faNum(m.rejectedLastHour)} / ${faNum(m.errorsLastHour + m.timeoutsLastHour)}` },
        ] as { title: string; value: string; suffix?: string }[]).map((s) => (
          <Col key={s.title} xs={12} md={6} xl={3}>
            <Card size="small">
              <Statistic title={s.title} value={s.value} suffix={s.suffix} styles={{ content: { fontSize: 20, whiteSpace: "nowrap" }, suffix: { fontSize: 12 } }} />
            </Card>
          </Col>
        ))}
      </Row>
      <Space wrap>
        <span>فشار حافظه: <Tag color={pressure.color}>{pressure.label}</Tag></span>
        <span>کارهای انبوه: {q.bulkAllowed ? <Tag color="green">مجاز</Tag> : <Tag>در انتظار ساعات کم‌بار</Tag>}</span>
        {PRIORITIES.map((p, i) => (
          <span key={p}>
            <Tag color={PRIORITY_COLORS[p]}>{PRIORITY_LABELS[p]}</Tag>
            {faNum(q.waitingByClass[i] ?? 0)} در صف · {faNum(q.runningByClass[i] ?? 0)} در حال پاسخ
            {m.classes[i] && m.classes[i].waitP95Ms > 0 && <Typography.Text type="secondary"> (انتظار ۹۵٪: {msText(m.classes[i].waitP95Ms)})</Typography.Text>}
          </span>
        ))}
      </Space>
      <Row gutter={[16, 16]}>
        {q.targets.length === 0 && <Col span={24}><Empty description="هیچ مدلی برای پاسخ‌دادن تعریف نشده است." /></Col>}
        {q.targets.map((t) => (
          <Col key={t.id} xs={24} md={12} xl={8}>
            <TargetCard t={t} />
          </Col>
        ))}
      </Row>
      <Card size="small" title="درخواست‌ها">
        <Table<QueueItem>
          size="small"
          rowKey="id"
          pagination={false}
          scroll={{ x: true }}
          dataSource={q.items}
          locale={{ emptyText: "صف خالی است." }}
          columns={[
            { title: "وضعیت", render: (_, i) => <Tag color={stateColor(i.queueState ?? i.state)}>{stateLabel(i.queueState ?? i.state)}</Tag> },
            { title: "اولویت", render: (_, i) => <Tag color={PRIORITY_COLORS[i.priority]}>{PRIORITY_LABELS[i.priority]}</Tag> },
            { title: "کاربر", render: (_, i) => i.user ?? "سامانه" },
            { title: "قابلیت", render: (_, i) => featureLabel(i.feature) },
            { title: "مدل", render: (_, i) => <span className="ltr">{q.targets.find((t) => t.id === i.target)?.model ?? i.target}</span> },
            { title: "نوبت", render: (_, i) => (i.state === "waiting" ? faNum(i.position) : "—") },
            { title: "انتظار", render: (_, i) => secondsText(i.waitSeconds) },
            { title: "زمان پاسخ", render: (_, i) => (i.runSeconds !== null && i.runSeconds !== undefined ? secondsText(i.runSeconds) : i.eta > 0 ? `حدود ${secondsText(i.eta)} دیگر` : "—") },
            { title: "تلاش", render: (_, i) => faNum(i.attempts) },
            {
              title: "",
              render: (_, i) => (
                <Popconfirm title="این درخواست لغو شود؟" onConfirm={() => cancel(i.id)}>
                  <Tooltip title="لغو"><Button size="small" icon={<CloseOutlined />} /></Tooltip>
                </Popconfirm>
              ),
            },
          ]}
        />
      </Card>
    </Space>
  );
}

function TargetCard({ t }: { t: TargetSnapshot }) {
  const waiting = t.waiting.reduce((a, b) => a + b, 0);
  return (
    <Card
      size="small"
      title={<span>{CAPABILITY_LABELS[t.role]} · <span className="ltr">{t.model}</span></span>}
      extra={<Tag color={stateColor(t.state)}>{stateLabel(t.state)}</Tag>}
    >
      <Typography.Text type="secondary">{t.provider}</Typography.Text>
      <div style={{ marginTop: 8 }}>
        <Tooltip title={`در حال پاسخ ${faNum(t.running)} از ${faNum(t.limit)} (حد تطبیقی؛ ظرفیت ${faNum(t.capacity)}، رزرو تعاملی ${faNum(t.reserved)})`}>
          <Progress percent={Math.round((100 * t.running) / Math.max(1, t.capacity))} success={{ percent: Math.round((100 * t.limit) / Math.max(1, t.capacity)) }} showInfo={false} />
        </Tooltip>
        <Space wrap size={4} style={{ fontSize: 12 }}>
          <span>هم‌زمان {faNum(t.running)}/{faNum(t.limit)}{t.limit < t.capacity && <Typography.Text type="warning"> (کاهش‌یافته از {faNum(t.capacity)})</Typography.Text>}</span>
          <span>· در صف {faNum(waiting)}</span>
          <span>· میانگین پاسخ {secondsText(t.avgServiceSeconds)}</span>
          <span>· انجام‌شده {faNum(t.completed)}</span>
          {t.failed > 0 && <Typography.Text type="danger">· ناموفق {faNum(t.failed)}</Typography.Text>}
        </Space>
      </div>
      {t.message && t.state !== "ready" && <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginTop: 6, marginBottom: 0 }}>{t.message}</Typography.Paragraph>}
    </Card>
  );
}
