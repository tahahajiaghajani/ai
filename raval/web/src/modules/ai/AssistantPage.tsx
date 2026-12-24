import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Alert, Avatar, Button, Card, Empty, Input, Segmented, Space, Spin, Tooltip, Typography, message, theme } from "antd";
import { CopyOutlined, PlusOutlined, RobotOutlined, SendOutlined, StopOutlined, UserOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import { AiFinalMeta, AiStreamOutput } from "./AiStreamView";
import { AiText } from "./AiText";
import { loadConversation, saveConversation } from "./assistantStore";
import type { AiFinalEvent, AiStatusResponse } from "./types";
import { useAiStream } from "./useAiStream";

interface Turn {
  role: "user" | "assistant";
  content: string;
  final?: AiFinalEvent;
  failed?: boolean;
}

export function useAiStatus() {
  return useQuery({ queryKey: ["ai-status"], queryFn: () => api.get<AiStatusResponse>("/ai/status"), refetchInterval: 30_000 });
}

/** The general assistant: a conversation with the local model, streamed, with queue position while waiting. */
export function AssistantPage() {
  const { token } = theme.useToken();
  const status = useAiStatus();
  const stream = useAiStream();
  const userId = useAuth().me.user.id;
  // this person's conversation only (the tab may have been someone else's before)
  const [turns, setTurns] = useState<Turn[]>(() => loadConversation<Turn>(userId));
  const [input, setInput] = useState("");
  const [mode, setMode] = useState<"chat" | "chatLarge">("chat");
  const bottom = useRef<HTMLDivElement>(null);
  // «گفتگوی تازه» starts a new conversation: an answer of the old one that ends later must not bring it back
  const conversation = useRef(0);

  useEffect(() => saveConversation(userId, turns), [userId, turns]);

  // a block body: scrollIntoView returns a Promise in current browsers, which React would take for a cleanup
  useEffect(() => {
    bottom.current?.scrollIntoView({ block: "end" });
  }, [turns.length, stream.text, stream.status]);

  const large = status.data?.capabilities.find((c) => c.capability === "chatLarge");
  const chat = status.data?.capabilities.find((c) => c.capability === "chat");
  const hasLarge = !!large?.available && !!large.model && large.model !== chat?.model;
  const quota = status.data?.quota;

  const send = async (text: string, history: Turn[]) => {
    const question = text.trim();
    if (!question || stream.busy) return;
    const next: Turn[] = [...history, { role: "user", content: question }];
    setTurns(next);
    setInput("");
    const messages = next.filter((t) => !t.failed && t.content).map((t) => ({ role: t.role, content: t.content }));
    const asked = conversation.current;
    const result = await stream.start("/ai/chat", { messages, capability: hasLarge ? mode : "chat" });
    void status.refetch();
    if (asked !== conversation.current) return;
    if (result.status === "done") setTurns([...next, { role: "assistant", content: result.text, final: result.final }]);
    else if (result.status === "cancelled" && result.text) setTurns([...next, { role: "assistant", content: result.text + " …" }]);
    else if (result.status === "error") setTurns([...next.slice(0, -1), { ...next[next.length - 1], failed: true }]);
  };

  const retry = () => {
    const lastUser = [...turns].reverse().find((t) => t.role === "user");
    if (!lastUser) return;
    const history = turns.slice(0, turns.lastIndexOf(lastUser));
    void send(lastUser.content, history);
  };

  const clear = () => {
    conversation.current++;
    stream.reset();
    setTurns([]);
  };

  const copy = async (text: string) => {
    try {
      await navigator.clipboard.writeText(text);
      message.success("رونوشت شد.");
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const unavailable = status.data && !status.data.assistant.enabled;
  const quotaText = useMemo(() => {
    if (!quota || quota.daily <= 0 || quota.used === null || quota.used === undefined) return null;
    return `مصرف امروز ${faNum(quota.used)} از ${faNum(quota.daily)} توکن`;
  }, [quota]);

  return (
    <div className="page" style={{ maxWidth: 980, margin: "0 auto" }}>
      <PageHeader
        title="دستیار هوشمند"
        subtitle={quotaText}
        actions={<Button icon={<PlusOutlined />} onClick={clear} disabled={turns.length === 0 && stream.status === "idle"}>گفتگوی تازه</Button>}
      />
      {status.isLoading && <Spin />}
      {status.error && <Alert type="error" showIcon title={errorMessage(status.error)} />}
      {unavailable && (
        <Alert
          type="info"
          showIcon
          style={{ marginBottom: 16 }}
          title="دستیار هوشمند اکنون در دسترس نیست."
          description={!status.data!.enabled ? "هوش مصنوعی در سامانه خاموش است." : chat?.message ?? "مدل گفتگو راه‌اندازی نشده است؛ با مدیر سامانه تماس بگیرید."}
        />
      )}
      <Card size="small" styles={{ body: { minHeight: 360, maxHeight: "calc(100vh - 330px)", overflowY: "auto" } }}>
        {turns.length === 0 && stream.status === "idle" ? (
          <Empty image={<RobotOutlined style={{ fontSize: 48, color: token.colorPrimary }} />} description="پرسش خود را بنویسید؛ پاسخ به‌تدریج نمایش داده می‌شود." />
        ) : (
          <Space orientation="vertical" size={16} style={{ width: "100%" }}>
            {turns.map((t, i) => (
              <Bubble key={i} turn={t} onCopy={copy} />
            ))}
            {stream.busy && (
              <Row icon={<RobotOutlined />} assistant>
                <AiStreamOutput stream={stream} showMeta={false} />
              </Row>
            )}
            {stream.status === "error" && stream.error && (
              <Row icon={<RobotOutlined />} assistant>
                <AiStreamOutput stream={stream} onRetry={retry} />
              </Row>
            )}
            <div ref={bottom} />
          </Space>
        )}
      </Card>
      <div style={{ display: "flex", gap: 8, marginTop: 12, alignItems: "flex-end" }}>
        <Input.TextArea
          value={input}
          onChange={(e) => setInput(e.target.value)}
          placeholder="پرسش خود را بنویسید… (Enter برای ارسال، Shift+Enter برای خط تازه)"
          autoSize={{ minRows: 2, maxRows: 8 }}
          maxLength={status.data?.assistant.maxInputChars}
          disabled={!!unavailable}
          onKeyDown={(e) => {
            if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) {
              e.preventDefault();
              void send(input, turns);
            }
          }}
        />
        <Space orientation="vertical">
          {hasLarge && (
            <Segmented
              size="small"
              value={mode}
              onChange={(v) => setMode(v as "chat" | "chatLarge")}
              options={[
                { value: "chat", label: "سریع" },
                { value: "chatLarge", label: "دقیق" },
              ]}
            />
          )}
          {stream.busy ? (
            <Button icon={<StopOutlined />} onClick={stream.cancel}>توقف</Button>
          ) : (
            <Button type="primary" icon={<SendOutlined />} onClick={() => send(input, turns)} disabled={!input.trim() || !!unavailable}>
              ارسال
            </Button>
          )}
        </Space>
      </div>
      <Typography.Paragraph type="secondary" style={{ fontSize: 12, marginTop: 8 }}>
        پاسخ‌های دستیار ممکن است نادرست باشد؛ اعداد و تصمیم‌ها را با داده‌های سامانه بسنجید.
      </Typography.Paragraph>
    </div>
  );
}

function Row({ icon, assistant, children }: { icon: ReactNode; assistant?: boolean; children: ReactNode }) {
  const { token } = theme.useToken();
  return (
    <div style={{ display: "flex", gap: 10, alignItems: "flex-start" }}>
      <Avatar size="small" icon={icon} style={{ background: assistant ? token.colorPrimary : token.colorTextTertiary, flex: "none" }} />
      <div style={{ flex: 1, minWidth: 0, background: assistant ? token.colorFillTertiary : "transparent", borderRadius: 8, padding: assistant ? "8px 12px" : "4px 0" }}>{children}</div>
    </div>
  );
}

function Bubble({ turn, onCopy }: { turn: Turn; onCopy: (t: string) => void }) {
  if (turn.role === "user")
    return (
      <Row icon={<UserOutlined />}>
        <Typography.Paragraph style={{ whiteSpace: "pre-wrap", margin: 0 }} dir="auto" type={turn.failed ? "danger" : undefined}>
          {turn.content}
        </Typography.Paragraph>
      </Row>
    );
  return (
    <Row icon={<RobotOutlined />} assistant>
      <AiText text={turn.content} />
      <div style={{ display: "flex", alignItems: "center", gap: 8, marginTop: 4 }}>
        <AiFinalMeta final={turn.final} />
        <Tooltip title="رونوشت">
          <Button type="text" size="small" icon={<CopyOutlined />} onClick={() => onCopy(turn.content)} />
        </Tooltip>
      </div>
    </Row>
  );
}
