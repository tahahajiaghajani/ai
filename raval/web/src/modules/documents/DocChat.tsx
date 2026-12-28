// Questions over documents with streamed answers (SSE: queue → delta → final | error) and clickable citations.
// Used by the «پرسش از اسناد» page and the «پرسش از این سند» tab of a document.
import { Fragment, useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { Alert, Button, Empty, Input, Space, Spin, Tag, Tooltip, Typography, message, theme } from "antd";
import { DislikeFilled, DislikeOutlined, FileTextOutlined, LikeFilled, LikeOutlined, SendOutlined, StopOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useNavigate } from "react-router";
import { api, errorMessage, streamSse } from "@/app/api";
import { faNum } from "@/lib/persian";
import type { ChatMessage, Citation, Conversation, RagStatus } from "./types";

export interface ChatScope {
  workspaceId?: string;
  libraryIds?: string[];
  folderId?: string;
  documentId?: string;
}

const MARKER = /\[(\d{1,3})\]/g;

export function useRagStatus() {
  return useQuery({ queryKey: ["rag-status"], queryFn: () => api.get<RagStatus>("/rag/status"), staleTime: 60_000 });
}

/** Opens the cited document at its page. */
export function useOpenCitation() {
  const nav = useNavigate();
  return useCallback((c: Citation) => nav(`/documents/${c.documentId}${c.page ? `?page=${c.page}` : ""}`), [nav]);
}

/** Answer text with its «[n]» markers as links to the citations. */
export function AnswerText({ text, citations, onOpen }: { text: string; citations?: Citation[] | null; onOpen: (c: Citation) => void }) {
  const parts: ReactNode[] = [];
  let last = 0;
  for (const m of text.matchAll(MARKER)) {
    const n = Number(m[1]);
    const c = citations?.find((x) => x.n === n);
    parts.push(text.slice(last, m.index));
    parts.push(
      c ? (
        <Tooltip key={`${m.index}`} title={`${c.title}${c.page ? ` — صفحهٔ ${faNum(c.page)}` : ""}`}>
          <a onClick={() => onOpen(c)} style={{ fontSize: "0.8em", verticalAlign: "super", marginInline: 1 }}>[{faNum(n)}]</a>
        </Tooltip>
      ) : (
        <span key={`${m.index}`} className="muted" style={{ fontSize: "0.8em", verticalAlign: "super" }}>[{faNum(n)}]</span>
      ),
    );
    last = (m.index ?? 0) + m[0].length;
  }
  parts.push(text.slice(last));
  return <div style={{ whiteSpace: "pre-wrap", lineHeight: 1.9 }}>{parts.map((p, i) => <Fragment key={i}>{p}</Fragment>)}</div>;
}

export function CitationList({ citations, onOpen }: { citations: Citation[]; onOpen: (c: Citation) => void }) {
  const { token } = theme.useToken();
  if (citations.length === 0) return null;
  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 6, marginTop: 8 }}>
      {citations.map((c) => (
        <div key={`${c.n}-${c.documentId}`} onClick={() => onOpen(c)}
          style={{ cursor: "pointer", border: `1px solid ${token.colorBorderSecondary}`, borderRadius: 6, padding: "6px 10px", background: token.colorFillQuaternary }}>
          <Space size={6} wrap>
            <Tag color="blue">{faNum(c.n)}</Tag>
            <FileTextOutlined />
            <Typography.Text strong>{c.title}</Typography.Text>
            {c.page ? <span className="muted">صفحهٔ {faNum(c.page)}{c.pageEnd && c.pageEnd !== c.page ? `–${faNum(c.pageEnd)}` : ""}</span> : null}
            {c.heading ? <span className="muted">— {c.heading}</span> : null}
            {c.matched ? <Tooltip title="مدل شمارهٔ منبع را ننوشت؛ این منبع با مقایسهٔ متن پاسخ پیدا شد."><Tag>منبع مرتبط</Tag></Tooltip> : null}
          </Space>
          <div className="muted" style={{ fontSize: 12, marginTop: 4 }}>{c.snippet}</div>
        </div>
      ))}
    </div>
  );
}

function Feedback({ m }: { m: ChatMessage }) {
  const [value, setValue] = useState<number>(m.feedback ?? 0);
  if (m.id.startsWith("local-") || m.mode === "error") return null;
  const send = async (v: number) => {
    const next = value === v ? 0 : v;
    try {
      await api.post(`/rag/messages/${m.id}/feedback`, { value: next });
      setValue(next);
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <Space size={2}>
      <Tooltip title="پاسخ مفید بود"><Button type="text" size="small" icon={value === 1 ? <LikeFilled /> : <LikeOutlined />} onClick={() => send(1)} /></Tooltip>
      <Tooltip title="پاسخ نادرست یا ناقص بود"><Button type="text" size="small" icon={value === -1 ? <DislikeFilled /> : <DislikeOutlined />} onClick={() => send(-1)} /></Tooltip>
    </Space>
  );
}

function Bubble({ m, onOpen }: { m: ChatMessage; onOpen: (c: Citation) => void }) {
  const { token } = theme.useToken();
  if (m.role === "user")
    return (
      <div style={{ alignSelf: "flex-start", maxWidth: "85%", background: token.colorPrimaryBg, borderRadius: 10, padding: "8px 12px", whiteSpace: "pre-wrap" }}>{m.content}</div>
    );
  return (
    <div style={{ alignSelf: "stretch", background: token.colorBgContainer, border: `1px solid ${token.colorBorderSecondary}`, borderRadius: 10, padding: "10px 14px" }}>
      {m.mode === "search" && <Tag color="orange" style={{ marginBottom: 6 }}>حالت جست‌وجو (بدون مدل)</Tag>}
      {m.mode === "error" && !m.contentHidden ? <Typography.Text type="danger">{m.content}</Typography.Text>
        : m.mode === "not_found" || m.contentHidden ? <Typography.Text type="secondary">{m.content}</Typography.Text>
          : m.mode === "search" ? <Typography.Text type="secondary">{m.content.split("\n")[0]}</Typography.Text>
            : <AnswerText text={m.content} citations={m.citations} onOpen={onOpen} />}
      <CitationList citations={m.citations ?? []} onOpen={onOpen} />
      {m.hiddenCitations ? <div className="muted" style={{ fontSize: 12, marginTop: 6 }}>{faNum(m.hiddenCitations)} ارجاع به سندی که اکنون به آن دسترسی ندارید پنهان شد.</div> : null}
      <div style={{ textAlign: "end" }}><Feedback m={m} /></div>
    </div>
  );
}

interface Streaming {
  text: string;
  queue?: { position: number; eta: number };
}

/**
 * The chat: messages of a conversation (loaded from the server when it has an id), a question box and the answer
 * being streamed. A new conversation reports its id through onConversation.
 */
export function DocChat({ scope, conversationId, onConversation, placeholder, minHeight = 360 }: {
  scope: ChatScope;
  conversationId?: string | null;
  onConversation?: (id: string) => void;
  placeholder?: string;
  minHeight?: number;
}) {
  const { token } = theme.useToken();
  const status = useRagStatus();
  const openCitation = useOpenCitation();
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  const [loading, setLoading] = useState(false);
  const [streaming, setStreaming] = useState<Streaming | null>(null);
  const [input, setInput] = useState("");
  const abort = useRef<AbortController | null>(null);
  const bottom = useRef<HTMLDivElement | null>(null);
  const ownConversation = useRef<string | null>(null);

  useEffect(() => {
    if (!conversationId) {
      setMessages([]);
      return;
    }
    // the conversation this chat just created already shows its messages
    if (ownConversation.current === conversationId) return;
    let cancelled = false;
    setLoading(true);
    api.get<Conversation>(`/rag/conversations/${conversationId}`)
      .then((c) => { if (!cancelled) setMessages(c.messages ?? []); })
      .catch((e) => { if (!cancelled) message.error(errorMessage(e)); })
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
  }, [conversationId]);

  useEffect(() => { bottom.current?.scrollIntoView({ block: "nearest" }); }, [messages, streaming?.text]);
  useEffect(() => () => abort.current?.abort(), []);

  const send = async () => {
    const question = input.trim();
    if (!question || streaming) return;
    setInput("");
    setMessages((m) => [...m, { id: `local-${Date.now()}`, role: "user", content: question }]);
    setStreaming({ text: "" });
    const ctrl = new AbortController();
    abort.current = ctrl;
    let final: any = null;
    let failure: string | null = null;
    let streamed = "";
    try {
      await streamSse("/rag/ask", { question, conversationId: conversationId ?? undefined, ...scope }, (e) => {
        if (e.type === "queue") setStreaming({ text: streamed, queue: { position: e.position, eta: e.eta } });
        else if (e.type === "delta") {
          streamed += e.text;
          setStreaming({ text: streamed });
        } else if (e.type === "final") final = e;
        else if (e.type === "error") failure = e.title;
      }, ctrl.signal);
    } catch (e: any) {
      if (e?.name !== "AbortError") failure = errorMessage(e);
    } finally {
      const partial = streamed;
      setStreaming(null);
      abort.current = null;
      if (final) {
        setMessages((m) => [...m, { id: final.messageId, role: "assistant", content: final.answer, citations: final.citations, mode: final.mode }]);
        if (!conversationId && final.conversationId) {
          ownConversation.current = final.conversationId;
          onConversation?.(final.conversationId);
        }
      } else if (failure) {
        setMessages((m) => [...m, { id: `local-err-${Date.now()}`, role: "assistant", content: failure!, mode: "error" }]);
      } else if (ctrl.signal.aborted) {
        setMessages((m) => [...m, { id: `local-stop-${Date.now()}`, role: "assistant", content: (partial ? partial + "\n" : "") + "(متوقف شد)", mode: "cancelled" }]);
      }
    }
  };

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 10 }}>
      {status.data && !status.data.chat && (
        <Alert type="info" showIcon title="مدل پاسخ‌گو در دسترس نیست؛ به‌جای پاسخ، مرتبط‌ترین بخش‌های اسناد نمایش داده می‌شود." />
      )}
      <div style={{ minHeight, maxHeight: "62vh", overflowY: "auto", display: "flex", flexDirection: "column", gap: 10, padding: 4 }}>
        {loading ? <Spin /> : messages.length === 0 && !streaming ? (
          <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="پرسش خود را دربارهٔ اسناد بنویسید؛ پاسخ با ارجاع به منبع داده می‌شود." />
        ) : messages.map((m) => <Bubble key={m.id} m={m} onOpen={openCitation} />)}
        {streaming && (
          <div style={{ alignSelf: "stretch", background: token.colorBgContainer, border: `1px dashed ${token.colorBorder}`, borderRadius: 10, padding: "10px 14px" }}>
            {streaming.text ? <AnswerText text={streaming.text} onOpen={openCitation} /> : (
              <Space>
                <Spin size="small" />
                {streaming.queue && streaming.queue.position > 0
                  ? <span className="muted">در صف: نفر {faNum(streaming.queue.position)}{streaming.queue.eta ? `، حدود ${faNum(streaming.queue.eta)} ثانیه` : ""}</span>
                  : <span className="muted">در حال جست‌وجو در اسناد…</span>}
              </Space>
            )}
          </div>
        )}
        <div ref={bottom} />
      </div>
      <Space.Compact style={{ width: "100%" }}>
        <Input.TextArea
          value={input}
          onChange={(e) => setInput(e.target.value)}
          autoSize={{ minRows: 1, maxRows: 5 }}
          maxLength={2000}
          placeholder={placeholder ?? "مثلاً: سقف تسهیلات قرض‌الحسنهٔ ازدواج چقدر است؟"}
          onPressEnter={(e) => {
            if (!e.shiftKey) {
              e.preventDefault();
              void send();
            }
          }}
        />
        {streaming ? (
          <Button danger icon={<StopOutlined />} onClick={() => abort.current?.abort()}>توقف</Button>
        ) : (
          <Button type="primary" icon={<SendOutlined />} onClick={() => void send()} disabled={!input.trim()}>بپرس</Button>
        )}
      </Space.Compact>
    </div>
  );
}
