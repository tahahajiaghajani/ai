import { useEffect, useRef, type ReactNode } from "react";
import { Alert, Button, Space, Spin, Typography } from "antd";
import { ClockCircleOutlined, LoadingOutlined, PauseCircleOutlined, StopOutlined } from "@ant-design/icons";
import { faNum } from "@/lib/persian";
import { AiText } from "./AiText";
import { secondsText } from "./labels";
import type { AiFinalEvent, AiQueueEvent, AiStreamError } from "./types";
import { useAiStream, type AiStream } from "./useAiStream";

export { useAiStream, type AiStream } from "./useAiStream";
export { AiText } from "./AiText";
export type { AiFinalEvent, AiQueueEvent, AiStreamError, AiStreamEvent } from "./types";

/** «نفر سوم صف، حدود ۱۲ ثانیه» while a call waits; nothing once it runs. */
export function AiQueueIndicator({ queue, compact = false }: { queue?: AiQueueEvent; compact?: boolean }) {
  if (!queue || queue.state === "running") {
    return (
      <Space size={6}>
        <Spin indicator={<LoadingOutlined spin />} size="small" />
        <Typography.Text type="secondary">در حال آماده‌سازی پاسخ…</Typography.Text>
      </Space>
    );
  }
  const eta = queue.eta > 0 ? `حدود ${secondsText(queue.eta)}` : "به‌زودی";
  const text =
    queue.state === "loading"
      ? `در حال بارگذاری مدل؛ ${eta}`
      : queue.state === "paused"
        ? "سامانه پربار است؛ درخواست پس از آزاد شدن منابع پاسخ داده می‌شود"
        : `نوبت ${faNum(queue.position)} در صف؛ ${eta}`;
  return (
    <Space size={6}>
      {queue.state === "paused" ? <PauseCircleOutlined /> : queue.state === "loading" ? <Spin indicator={<LoadingOutlined spin />} size="small" /> : <ClockCircleOutlined />}
      <Typography.Text type="secondary" style={compact ? { fontSize: 12 } : undefined}>
        {text}
      </Typography.Text>
    </Space>
  );
}

/** Model, tokens and time of a finished answer. */
export function AiFinalMeta({ final }: { final?: AiFinalEvent }) {
  if (!final) return null;
  return (
    <Typography.Text type="secondary" style={{ fontSize: 12 }}>
      <span className="ltr">{final.model}</span> · {faNum(final.tokensIn + final.tokensOut)} توکن · {faNum(final.durationMs / 1000, 1)} ثانیه
      {final.queueMs >= 1000 && <> · {faNum(final.queueMs / 1000, 1)} ثانیه در صف</>}
    </Typography.Text>
  );
}

/** The error of a stream, with the non-AI hint and when to try again. */
export function AiStreamErrorView({ error, onRetry }: { error: AiStreamError; onRetry?: () => void }) {
  const busy = error.status === 429 || error.code === "ai_busy";
  return (
    <Alert
      type={busy ? "warning" : "error"}
      showIcon
      title={error.title}
      description={error.retryAfter ? `دوباره تلاش: حدود ${secondsText(error.retryAfter)} دیگر` : undefined}
      action={onRetry && <Button size="small" onClick={onRetry}>تلاش دوباره</Button>}
    />
  );
}

/** Text, queue status, error and footer of a stream (for pages that run the stream themselves with useAiStream). */
export function AiStreamOutput({
  stream,
  footer,
  showMeta = true,
  onRetry,
  renderText,
}: {
  stream: AiStream;
  footer?: ReactNode | ((final?: AiFinalEvent) => ReactNode);
  showMeta?: boolean;
  onRetry?: () => void;
  renderText?: (text: string, streaming: boolean) => ReactNode;
}) {
  const streaming = stream.status === "streaming";
  return (
    <div>
      {stream.status === "waiting" && !stream.text && <AiQueueIndicator queue={stream.queue} />}
      {stream.text && (renderText ? renderText(stream.text, streaming) : <AiText text={stream.text} streaming={streaming} />)}
      {stream.status === "cancelled" && <Typography.Text type="secondary">پاسخ متوقف شد.</Typography.Text>}
      {stream.status === "error" && stream.error && <div style={{ marginTop: 8 }}><AiStreamErrorView error={stream.error} onRetry={onRetry} /></div>}
      {stream.status === "done" && showMeta && <div style={{ marginTop: 6 }}><AiFinalMeta final={stream.final} /></div>}
      {footer && <div style={{ marginTop: 8 }}>{typeof footer === "function" ? footer(stream.final) : footer}</div>}
    </div>
  );
}

export interface AiStreamViewProps {
  /** SSE endpoint under /api, e.g. "/ai/chat" or "/rag/ask" */
  path: string;
  body: unknown;
  /** starts (and restarts) the stream whenever it changes; null/undefined = not started */
  runKey?: string | number | null;
  onFinal?: (final: AiFinalEvent, text: string) => void;
  onError?: (error: AiStreamError) => void;
  /** every raw event, for module-specific events next to queue/delta/final/error */
  onEvent?: (e: any) => void;
  /** under the answer: citations, actions… (receives the final event when done) */
  footer?: ReactNode | ((final?: AiFinalEvent) => ReactNode);
  renderText?: (text: string, streaming: boolean) => ReactNode;
  showMeta?: boolean;
  showStop?: boolean;
  /** shown before the first start */
  placeholder?: ReactNode;
}

/**
 * A streamed AI answer: queue position and ETA while waiting («نوبت ۳ در صف؛ حدود ۲۰ ثانیه», «در حال بارگذاری
 * مدل»), the text as it arrives, the final meta (model, tokens, time), errors (busy → when to retry) and a footer
 * slot for citations. Other modules use it for their own SSE endpoints with the same event shape:
 *
 *   <AiStreamView path="/rag/ask" body={{ question }} runKey={askedAt} footer={(f) => <Citations items={f?.extra?.citations} />} />
 */
export function AiStreamView({ path, body, runKey, onFinal, onError, onEvent, footer, renderText, showMeta = true, showStop = true, placeholder }: AiStreamViewProps) {
  const stream = useAiStream();
  const latest = useRef({ path, body, onFinal, onError, onEvent });
  latest.current = { path, body, onFinal, onError, onEvent };
  const run = () => {
    const l = latest.current;
    void stream.start(l.path, l.body, { onFinal: l.onFinal, onError: l.onError, onEvent: l.onEvent });
  };
  useEffect(() => {
    if (runKey === null || runKey === undefined) return;
    run();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [runKey]);
  if (stream.status === "idle") return <>{placeholder ?? null}</>;
  return (
    <div>
      <AiStreamOutput stream={stream} footer={footer} showMeta={showMeta} renderText={renderText} onRetry={run} />
      {showStop && stream.busy && (
        <Button size="small" icon={<StopOutlined />} onClick={stream.cancel} style={{ marginTop: 8 }}>
          توقف
        </Button>
      )}
    </div>
  );
}

export default AiStreamView;
