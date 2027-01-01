import { useState } from "react";
import { Alert, Button, Card, Col, Descriptions, Drawer, Empty, Popconfirm, Row, Space, Spin, Table, Tag, Tooltip, Typography, message, theme } from "antd";
import { CaretRightOutlined, FileTextOutlined, PauseOutlined, RedoOutlined, SyncOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { isWeb } from "@/app/edition";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { HARDWARE_TIERS } from "@/modules/admin/shared";
import { BACKEND_LABELS, CAPABILITY_LABELS, PRESSURE_LABELS, TIER_LABELS, secondsText, sizeText, stateColor, stateLabel } from "../labels";
import type { AiOverview, RuntimeRole } from "../types";

export function useOverview(poll = 5000) {
  return useQuery({ queryKey: ["ai-overview"], queryFn: () => api.get<AiOverview>("/ai/admin/overview"), refetchInterval: poll });
}

const ROLE_TITLES: Record<string, string> = {
  chat: "گفتگو",
  chatLarge: "گفتگوی بزرگ",
  embed: "بردار معنایی",
  rerank: "رتبه‌بندی دوباره",
};

export function StatusTab() {
  const qc = useQueryClient();
  const overview = useOverview();
  const [log, setLog] = useState<string | null>(null);
  if (overview.isLoading) return <Spin />;
  if (overview.error || !overview.data) return <Alert type="error" showIcon title={errorMessage(overview.error)} />;
  const o = overview.data;
  const hw = o.hardware;

  const act = async (action: string, role?: string) => {
    try {
      await api.post(`/ai/admin/runtime/${action}`, undefined, { role });
      await qc.invalidateQueries({ queryKey: ["ai-overview"] });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const pressure = PRESSURE_LABELS[o.pressure] ?? { label: o.pressure, color: "default" };
  return (
    <Space orientation="vertical" size={16} style={{ width: "100%" }}>
      {!o.status.enabled && <Alert type="warning" showIcon title="هوش مصنوعی در تنظیمات خاموش است؛ همهٔ قابلیت‌ها مسیر بدون هوش مصنوعی را دنبال می‌کنند." />}
      {!o.runtime.enabled && !isWeb() && <Alert type="info" showIcon title="موتور محلی در raval.json خاموش است (ai.runtime = off)؛ فقط سرویس‌های مدل بیرونی به کار می‌روند." />}
      <Row gutter={[16, 16]}>
        <Col xs={24} lg={isWeb() ? 24 : 14}>
          <Card title="قابلیت‌ها" size="small">
            <Table
              size="small"
              rowKey="capability"
              pagination={false}
              scroll={{ x: true }}
              dataSource={o.status.capabilities}
              columns={[
                { title: "قابلیت", render: (_, c) => CAPABILITY_LABELS[c.capability] },
                { title: "وضعیت", render: (_, c) => <Tag color={c.available ? stateColor(c.state) : "red"}>{c.available ? stateLabel(c.state) : "در دسترس نیست"}</Tag> },
                { title: "مدل", render: (_, c) => (c.model ? <span className="ltr">{c.model}</span> : "—") },
                { title: "سرویس", dataIndex: "provider", render: (v) => v ?? "—" },
                { title: "توضیح", dataIndex: "message", render: (v) => v && <div className="muted" style={{ minWidth: 200 }}>{v}</div> },
              ]}
            />
            <Typography.Paragraph type="secondary" style={{ marginTop: 8, marginBottom: 0, fontSize: 12 }}>
              مدل بردار معنایی: <span className="ltr">{o.embeddingModel ?? "—"}</span>
              {o.embeddingDimensions > 0 && <> ({faNum(o.embeddingDimensions)} بُعد)</>} · فشار حافظه: <Tag color={pressure.color}>{pressure.label}</Tag>
              صف: {faNum(o.queue.waiting)} در انتظار، {faNum(o.queue.running)} در حال پاسخ
            </Typography.Paragraph>
          </Card>
        </Col>
        {/* the web edition runs no model: neither the machine nor the local runtime is the administrator's */}
        {!isWeb() && <Col xs={24} lg={10}>
          <Card title="سخت‌افزار و نمایهٔ منابع" size="small">
            <Descriptions
              size="small"
              column={1}
              items={[
                { key: "tier", label: "نمایه", children: <>{HARDWARE_TIERS[o.profile.tier] ?? o.profile.tier} · مدل پیشنهادی: {TIER_LABELS[o.profile.modelTier] ?? o.profile.modelTier}</> },
                { key: "cpu", label: "پردازنده", children: <>{faNum(hw.physicalCores)} هستهٔ فیزیکی ({faNum(hw.logicalCores)} منطقی){hw.avx512 ? " · AVX-512" : hw.avx2 ? " · AVX2" : ""}</> },
                { key: "ram", label: "حافظه", children: <>{sizeText(hw.totalRamMb)} · آزاد {sizeText(o.availableRamMb)}</> },
                {
                  key: "gpu",
                  label: "پردازندهٔ گرافیکی",
                  children: hw.gpus.length === 0 ? "یافت نشد (nvidia-smi)" : hw.gpus.map((g) => <div key={g.name} className="ltr">{g.name} — {faNum(g.freeMb)}/{faNum(g.totalMb)} MiB</div>),
                },
                { key: "slots", label: "slotهای هم‌زمان", children: <>{faNum(o.settings.slots > 0 ? o.settings.slots : o.profile.aiSlots)}{o.settings.slots > 0 ? " (تنظیم دستی)" : ""}</> },
                { key: "ctx", label: "طول متن هر slot", children: faNum(o.profile.aiContext) },
                { key: "threads", label: "رشته‌های پردازشی", children: faNum(o.profile.aiThreads) },
              ]}
            />
          </Card>
        </Col>}
      </Row>

      {!isWeb() && <Card
        title="موتور محلی (llama.cpp)"
        size="small"
        extra={
          o.runtime.enabled && (
            <Space>
              <Button size="small" icon={<CaretRightOutlined />} onClick={() => act("start")}>راه‌اندازی همه</Button>
              <Button size="small" icon={<SyncOutlined />} onClick={() => act("devices")}>شناسایی دوبارهٔ GPU</Button>
            </Space>
          )
        }
      >
        <Table
          size="small"
          rowKey="role"
          pagination={false}
          scroll={{ x: true }}
          dataSource={o.runtime.roles}
          expandable={{
            rowExpandable: (r) => !!r.commandLine || r.warnings.length > 0 || r.recentOutput.length > 0,
            expandedRowRender: (r) => <RoleDetails role={r} />,
          }}
          columns={[
            { title: "نقش", render: (_, r) => ROLE_TITLES[r.role] ?? r.role },
            {
              title: "وضعیت",
              render: (_, r) => (
                <Space orientation="vertical" size={0}>
                  <Tag color={stateColor(r.state)}>{stateLabel(r.state)}</Tag>
                  {r.message && r.state !== "ready" && <Typography.Text type="secondary" style={{ fontSize: 12 }}>{r.message}</Typography.Text>}
                </Space>
              ),
            },
            { title: "مدل", render: (_, r) => (r.model ? <Tooltip title={r.modelTitle}><span className="ltr">{r.model}</span></Tooltip> : "—") },
            { title: "اجرا", render: (_, r) => (r.backend ? <>{BACKEND_LABELS[r.backend] ?? r.backend}{r.backend !== "cpu" && <> · {r.fullOffload ? "همهٔ لایه‌ها" : `${faNum(r.gpuLayers ?? 0)} لایه`} روی GPU</>}</> : "—") },
            { title: "slot × متن", render: (_, r) => (r.parallel ? <>{faNum(r.parallel)} × {r.contextPerSlot ? faNum(r.contextPerSlot) : "—"}</> : "—") },
            { title: "در حال پاسخ", render: (_, r) => faNum(r.inFlight) },
            { title: "آخرین استفاده", render: (_, r) => (r.lastUsedAt ? relativeTime(r.lastUsedAt) : "—") },
            { title: "بارگذاری", render: (_, r) => (r.loadSeconds ? secondsText(r.loadSeconds) : "—") },
            { title: "راه‌اندازی دوباره", render: (_, r) => faNum(r.restarts) },
            {
              title: "",
              render: (_, r) =>
                r.state === "off" ? null : (
                  <Space size={4}>
                    {r.state === "ready" || r.state === "loading" ? (
                      <Popconfirm title="مدل متوقف شود؟ تا راه‌اندازی دوباره به درخواست‌ها پاسخ داده نمی‌شود." onConfirm={() => act("stop", r.role)}>
                        <Button size="small" icon={<PauseOutlined />}>توقف</Button>
                      </Popconfirm>
                    ) : (
                      <Button size="small" icon={<CaretRightOutlined />} onClick={() => act("start", r.role)}>راه‌اندازی</Button>
                    )}
                    <Button size="small" icon={<RedoOutlined />} onClick={() => act("restart", r.role)}>دوباره</Button>
                    <Button size="small" icon={<FileTextOutlined />} onClick={() => setLog(r.role)}>گزارش</Button>
                  </Space>
                ),
            },
          ]}
        />
        <Typography.Paragraph type="secondary" style={{ marginTop: 8, marginBottom: 0, fontSize: 12 }}>
          پوشهٔ موتور: <span className="ltr">{o.runtime.llamaDir}</span> ·{" "}
          {o.runtime.builds.length === 0
            ? "هیچ نسخه‌ای نصب نیست (زیرپوشه‌های cpu، vulkan یا cuda)"
            : o.runtime.builds.map((b) => (
                <Tag key={b.backend} color={b.probeError ? "orange" : "blue"}>
                  {BACKEND_LABELS[b.backend] ?? b.backend}
                  {b.devices.length > 0 && <> · {b.devices.map((d) => `${d.name} (${faNum(d.freeMb)} MiB آزاد)`).join("، ")}</>}
                </Tag>
              ))}
        </Typography.Paragraph>
      </Card>}
      <LogDrawer role={log} onClose={() => setLog(null)} />
    </Space>
  );
}

function RoleDetails({ role }: { role: RuntimeRole }) {
  const { token } = theme.useToken();
  return (
    <Space orientation="vertical" style={{ width: "100%" }}>
      {role.warnings.map((w) => (
        <Alert key={w} type="warning" showIcon title={w} />
      ))}
      <Descriptions
        size="small"
        column={{ xs: 1, md: 2 }}
        items={[
          { key: "ram", label: "حافظهٔ برآوردی", children: sizeText(role.estimatedRamMb) },
          { key: "vram", label: "حافظهٔ گرافیکی برآوردی", children: sizeText(role.estimatedVramMb) },
          { key: "threads", label: "رشته‌ها", children: role.threads ? faNum(role.threads) : "—" },
          { key: "port", label: "درگاه", children: role.port ? <span className="ltr">127.0.0.1:{role.port}</span> : "—" },
          { key: "started", label: "آغاز", children: role.startedAt ? formatJalali(role.startedAt, true) : "—" },
          { key: "pid", label: "شناسهٔ پردازه", children: role.pid ? <span className="ltr">{role.pid}</span> : "—" },
        ]}
      />
      {role.commandLine && <Typography.Paragraph className="ltr" copyable code style={{ fontSize: 12, whiteSpace: "pre-wrap" }}>{role.commandLine}</Typography.Paragraph>}
      {role.recentOutput.length > 0 && (
        <pre className="ltr" style={{ maxHeight: 200, overflow: "auto", fontSize: 11, background: token.colorFillQuaternary, padding: 8, margin: 0 }}>{role.recentOutput.join("\n")}</pre>
      )}
    </Space>
  );
}

function LogDrawer({ role, onClose }: { role: string | null; onClose: () => void }) {
  const log = useQuery({
    queryKey: ["ai-log", role],
    queryFn: () => api.get<{ lines: string[] }>(`/ai/admin/runtime/${role}/log`, { lines: 400 }),
    enabled: !!role,
    refetchInterval: 5000,
  });
  return (
    <Drawer open={!!role} onClose={onClose} title={`گزارش llama-server — ${ROLE_TITLES[role ?? ""] ?? role}`} size="large" placement="left">
      {log.isLoading ? <Spin /> : (log.data?.lines.length ?? 0) === 0 ? <Empty description="گزارشی نیست" /> : (
        <pre className="ltr" style={{ fontSize: 11, whiteSpace: "pre-wrap", margin: 0 }}>{log.data!.lines.join("\n")}</pre>
      )}
    </Drawer>
  );
}
