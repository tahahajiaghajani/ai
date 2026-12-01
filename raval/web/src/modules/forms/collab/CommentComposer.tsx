import { useEffect, useRef, useState } from "react";
import { Button, Mentions, Space, Typography, message } from "antd";
import { SendOutlined } from "@ant-design/icons";
import { ApiError, errorMessage } from "@/app/api";
import { collabApi, type MentionSuggestion } from "./api";

/**
 * The comment box of the record page. «@» suggests people who can read the record (by name or username); the server
 * checks every name of the comment again and refuses it when someone named may not read the record.
 */
export function CommentComposer({ formId, recordId, onSent }: { formId: string; recordId: string; onSent: (commentId: string) => void }) {
  const [body, setBody] = useState("");
  const [options, setOptions] = useState<MentionSuggestion[]>([]);
  const [searching, setSearching] = useState(false);
  const [searchError, setSearchError] = useState<string>();
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string>();
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const latest = useRef(0);
  useEffect(() => () => clearTimeout(timer.current), []);

  const search = (text: string) => {
    clearTimeout(timer.current);
    const n = ++latest.current;
    setSearching(true);
    timer.current = setTimeout(async () => {
      try {
        const list = await collabApi.mentions(formId, recordId, text);
        if (n === latest.current) { setOptions(list); setSearchError(undefined); }
      } catch (e) {
        // e.g. no permission to search colleagues: the server says so; a full username can still be typed
        if (n === latest.current) { setOptions([]); setSearchError(errorMessage(e)); }
      } finally {
        if (n === latest.current) setSearching(false);
      }
    }, 250);
  };

  const send = async () => {
    const text = body.trim();
    if (!text || sending) return;
    setSending(true);
    setError(undefined);
    try {
      const r = await collabApi.addComment(formId, recordId, text);
      setBody("");
      onSent(r.id);
    } catch (e) {
      const msg = e instanceof ApiError && e.errors?.body?.[0] ? e.errors.body[0] : errorMessage(e);
      setError(msg);
      message.error(msg);
    } finally {
      setSending(false);
    }
  };

  return (
    <div>
      <Mentions
        value={body}
        onChange={(v) => { setBody(v); setError(undefined); }}
        onSearch={search}
        filterOption={false}
        loading={searching}
        options={options.map((o) => ({
          key: o.id,
          value: o.username,
          label: <Space size={6}><span>{o.name}</span><span className="ltr muted" style={{ fontSize: 12 }}>@{o.username}</span></Space>,
        }))}
        notFoundContent={searching ? "در حال جستجو…" : searchError ?? "همکاری با دسترسی به این رکورد پیدا نشد"}
        placeholder="نظر خود را بنویسید؛ با @ همکاری را که به این رکورد دسترسی دارد نام ببرید"
        autoSize={{ minRows: 2, maxRows: 8 }}
        maxLength={4000}
        status={error ? "error" : undefined}
        onKeyDown={(e) => { if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) { e.preventDefault(); void send(); } }}
      />
      {error && <Typography.Text type="danger" style={{ fontSize: 12 }}>{error}</Typography.Text>}
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", marginTop: 8, gap: 8 }}>
        <Typography.Text type="secondary" style={{ fontSize: 12 }}>نام‌بردگان اعلان می‌گیرند؛ Ctrl+Enter می‌فرستد.</Typography.Text>
        <Button type="primary" icon={<SendOutlined />} disabled={!body.trim()} loading={sending} onClick={send}>ارسال نظر</Button>
      </div>
    </div>
  );
}
