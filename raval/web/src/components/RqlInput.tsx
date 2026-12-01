import { useEffect, useMemo, useRef, useState, type CSSProperties, type KeyboardEvent } from "react";
import { Alert, Button, Input, Modal, Space, Tooltip, Typography, message, theme } from "antd";
import { QuestionCircleOutlined, RobotOutlined, SearchOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, ApiError, errorMessage } from "@/app/api";
import { family, parse, scan, suggest, type RqlError, type RqlField, type RqlResult, type RqlSuggestion, type RqlTokenKind } from "@/lib/rql";

/** Where the text searches: a form's records or a report dataset (server parse, fields and AI translation). */
export interface RqlSource { formId?: string; datasetKey?: string }

interface Principal { type: string; id: string | null; name: string; detail?: string }

interface TranslateAnswer { rql: string; errors: RqlError[]; text: string }

const RTL = /[\p{Script=Arabic}\p{Script=Hebrew}]/u;
const LTR = /[A-Za-z]/;

/** The direction of the first strong character (the backdrop and the textarea must lay out the same). */
function direction(text: string): "rtl" | "ltr" {
  for (const ch of text) {
    if (RTL.test(ch)) return "rtl";
    if (LTR.test(ch)) return "ltr";
  }
  return "rtl";
}

const EXAMPLES = [
  "مبلغ > 500,000,000 و وضعیت در («ثبت‌شده», «در حال بررسی»)",
  "«تاریخ ثبت» >= startOfMonth() و ثبت‌کننده = currentUser()",
  "سررسید < today() مرتب بر اساس سررسید",
  "amount BETWEEN 1000 AND 5000 ORDER BY $createdAt DESC",
];

/**
 * RQL input («جستجوی پیشرفته»): coloured tokens, autocomplete of fields, operators, option values, functions and people,
 * Persian errors under the text (and underlined in it), and «جستجو با زبان طبیعی» — a question translated by the AI
 * into RQL that is shown for confirmation before it is used. Works without AI (the button reports it and the text
 * stays manual). Enter runs the search; the server checks the text again (names of people, hidden fields).
 */
export function RqlInput({ value, onChange, onSubmit, fields: given, source, placeholder, style }: {
  value: string;
  onChange: (text: string) => void;
  /** Enter / the search button, with the server's parse when a source is given */
  onSubmit?: (text: string, result: RqlResult) => void;
  /** the fields to name; fetched from /query/rql/fields for the source when omitted */
  fields?: RqlField[];
  source?: RqlSource;
  placeholder?: string;
  style?: CSSProperties;
}) {
  const { token } = theme.useToken();
  const area = useRef<HTMLTextAreaElement>(null);
  const backdrop = useRef<HTMLDivElement>(null);
  const [cursor, setCursor] = useState(0);
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);
  // the person moved through the suggestions with the arrow keys (Enter then takes the highlighted one)
  const [picked, setPicked] = useState(false);
  const [serverErrors, setServerErrors] = useState<RqlError[] | null>(null);
  const [checking, setChecking] = useState(false);
  const [asking, setAsking] = useState(false);

  const fetched = useQuery({
    queryKey: ["rql-fields", source?.formId, source?.datasetKey],
    queryFn: () => api.get<RqlField[]>("/query/rql/fields", { formId: source?.formId, datasetKey: source?.datasetKey }),
    enabled: !given && !!(source?.formId || source?.datasetKey),
    staleTime: 60_000,
  });
  const fields = useMemo(() => given ?? fetched.data ?? [], [given, fetched.data]);

  const local = useMemo(() => parse(value, fields), [value, fields]);
  const state = useMemo(() => scan(value, fields), [value, fields]);
  const errors = serverErrors ?? local.errors;
  const hint = useMemo(() => suggest(value, cursor, fields), [value, cursor, fields]);

  // people, groups and units for a value of such a field come from the directory
  const people = family(hint.state.field?.type);
  const directoryType = hint.state.expect === "value" ? (people === "user" || people === "users" ? "user" : people === "group" ? "group" : people === "unit" ? "org_unit" : null) : null;
  const directory = useQuery({
    queryKey: ["rql-directory", directoryType, hint.typed],
    queryFn: () => api.get<Principal[]>("/directory/search", { q: hint.typed, types: directoryType!, limit: 8 }),
    enabled: open && !!directoryType,
    staleTime: 30_000,
  });
  const items: RqlSuggestion[] = useMemo(() => {
    const list = [...hint.items];
    for (const p of directory.data ?? []) {
      const username = p.type === "user" ? p.detail?.split(" · ")[0] : p.type === "org_unit" ? p.detail : undefined;
      const name = username && !/\s/.test(username) ? username : p.name;
      list.push({ label: p.name, insert: `«${name}»`, kind: "value", detail: p.detail });
    }
    return list.slice(0, 30);
  }, [hint.items, directory.data]);

  useEffect(() => { setActive(0); setPicked(false); }, [items.length, hint.from]);
  useEffect(() => setServerErrors(null), [value]);

  // grow with the text
  useEffect(() => {
    const el = area.current;
    if (!el) return;
    el.style.height = "auto";
    el.style.height = `${el.scrollHeight}px`;
  }, [value]);

  const dir = direction(value);
  const colours: Record<RqlTokenKind, string> = {
    field: token.colorPrimary, keyword: token.purple ?? "#722ed1", operator: token.colorTextSecondary, string: token.green ?? "#389e0d",
    number: token.orange ?? "#d46b08", date: token.orange ?? "#d46b08", function: token.cyan ?? "#08979c", ref: token.cyan ?? "#08979c",
    value: token.colorText, paren: token.colorTextSecondary, comma: token.colorTextSecondary, error: token.colorError,
  };

  // the coloured copy behind the (transparent) textarea; error spans get a wavy underline
  const segments = useMemo(() => {
    const out: { text: string; color?: string; error?: boolean }[] = [];
    const bad = (s: number, e: number) => errors.some((x) => (x.start < e && x.end > s) || (x.start === x.end && x.start >= s && x.start <= e && e === value.length));
    let at = 0;
    for (const t of state.tokens) {
      if (t.start > at) out.push({ text: value.slice(at, t.start) });
      out.push({ text: value.slice(t.start, t.end), color: colours[t.kind], error: t.kind === "error" || bad(t.start, t.end) });
      at = t.end;
    }
    if (at < value.length) out.push({ text: value.slice(at), color: token.colorText, error: bad(at, value.length) });
    return out;
  }, [state.tokens, value, errors]); // eslint-disable-line react-hooks/exhaustive-deps

  const insert = (s: RqlSuggestion) => {
    const before = value.slice(0, hint.from);
    const after = value.slice(hint.to);
    const glue = before.length > 0 && !/\s$/.test(before) && !/^[«"]/.test(value.slice(hint.from)) ? " " : "";
    const text = before + glue + s.insert + " " + after.replace(/^\s+/, "");
    const caret = (before + glue + s.insert + " ").length;
    onChange(text);
    setCursor(caret);
    requestAnimationFrame(() => {
      area.current?.focus();
      area.current?.setSelectionRange(caret, caret);
    });
  };

  const submit = async () => {
    setOpen(false);
    if (local.errors.length > 0) return;
    if (!source || (!source.formId && !source.datasetKey) || !value.trim()) { onSubmit?.(value, local); return; }
    setChecking(true);
    try {
      const r = await api.post<RqlResult>("/query/rql/parse", { text: value, ...source });
      if (r.errors.length > 0) setServerErrors(r.errors);
      else onSubmit?.(value, { ...local, ...r, ok: true });
    } catch {
      onSubmit?.(value, local); // the list endpoint checks the text again
    } finally {
      setChecking(false);
    }
  };

  const onKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    if (open && items.length > 0) {
      if (e.key === "ArrowDown") { e.preventDefault(); setPicked(true); setActive((a) => (a + 1) % items.length); return; }
      if (e.key === "ArrowUp") { e.preventDefault(); setPicked(true); setActive((a) => (a - 1 + items.length) % items.length); return; }
      // Tab takes the highlighted suggestion. Enter takes it only when it was picked with the arrows, or when it completes
      // a word of a text that cannot run as it is; a text that parses runs as typed («… IS EMPTY», «… >= -7d», «… DESC»).
      if (e.key === "Tab" || (e.key === "Enter" && !e.shiftKey && (picked || (hint.typed.length > 0 && !local.ok)))) {
        e.preventDefault();
        insert(items[active]);
        return;
      }
      if (e.key === "Escape") { e.preventDefault(); setOpen(false); return; }
    }
    if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); void submit(); }
  };

  const shared: CSSProperties = {
    font: "inherit", fontSize: token.fontSize, lineHeight: 1.7, padding: "4px 11px", margin: 0, border: `1px solid transparent`,
    borderRadius: token.borderRadius, boxSizing: "border-box", whiteSpace: "pre-wrap", overflowWrap: "anywhere", letterSpacing: "normal",
    textAlign: "start",
  };

  return (
    <div style={{ display: "inline-flex", flexDirection: "column", gap: 4, verticalAlign: "top", ...style }}>
      <Space.Compact style={{ width: "100%" }}>
        <div style={{ position: "relative", flex: 1, minWidth: 0 }}>
          <div ref={backdrop} aria-hidden dir={dir}
            style={{ ...shared, position: "absolute", inset: 0, overflow: "hidden", pointerEvents: "none", color: token.colorText, background: token.colorBgContainer }}>
            {segments.map((s, i) => (
              <span key={i} style={{ color: s.color, textDecoration: s.error ? `underline wavy ${token.colorError}` : undefined }}>{s.text}</span>
            ))}
            {"\n"}
          </div>
          <textarea
            ref={area}
            dir={dir}
            rows={1}
            spellCheck={false}
            value={value}
            placeholder={placeholder ?? "مثلاً: مبلغ > 500,000,000 و وضعیت در («ثبت‌شده») مرتب بر اساس مبلغ نزولی"}
            aria-label="عبارت جستجوی پیشرفته (RQL)"
            aria-invalid={errors.length > 0}
            onChange={(e) => { onChange(e.target.value); setCursor(e.target.selectionStart ?? e.target.value.length); setOpen(true); }}
            onKeyDown={onKeyDown}
            onKeyUp={(e) => { if (!["ArrowUp", "ArrowDown", "Enter", "Escape", "Tab"].includes(e.key)) setCursor(e.currentTarget.selectionStart ?? 0); }}
            onClick={(e) => { setCursor(e.currentTarget.selectionStart ?? 0); setOpen(true); }}
            onFocus={() => setOpen(true)}
            onBlur={() => setTimeout(() => setOpen(false), 150)}
            onScroll={(e) => { if (backdrop.current) backdrop.current.scrollTop = e.currentTarget.scrollTop; }}
            style={{
              ...shared, position: "relative", display: "block", width: "100%", minHeight: 32, resize: "none", overflow: "hidden",
              background: "transparent", color: "transparent", caretColor: token.colorText, outline: "none",
              border: `1px solid ${errors.length > 0 ? token.colorError : token.colorBorder}`,
            }}
          />
          {open && items.length > 0 && (
            <div role="listbox" style={{
              position: "absolute", insetInlineStart: 0, top: "100%", marginTop: 4, zIndex: 1050, minWidth: 240, maxWidth: 420, maxHeight: 280,
              overflowY: "auto", background: token.colorBgElevated, boxShadow: token.boxShadowSecondary, borderRadius: token.borderRadiusLG, padding: 4,
            }}>
              {items.map((s, i) => (
                <div key={`${s.kind}:${s.insert}:${i}`} role="option" aria-selected={i === active}
                  onMouseDown={(e) => { e.preventDefault(); insert(s); }}
                  onMouseEnter={() => setActive(i)}
                  style={{ display: "flex", gap: 8, justifyContent: "space-between", padding: "4px 8px", borderRadius: token.borderRadiusSM, cursor: "pointer",
                    background: i === active ? token.controlItemBgActive : undefined }}>
                  <span style={{ color: s.kind === "field" ? token.colorPrimary : s.kind === "operator" || s.kind === "keyword" ? (token.purple ?? "#722ed1") : undefined }}>{s.label}</span>
                  {s.detail && <span className="ltr" style={{ color: token.colorTextTertiary, fontSize: 12 }}>{s.detail}</span>}
                </div>
              ))}
            </div>
          )}
        </div>
        <Button icon={<SearchOutlined />} loading={checking} onClick={() => void submit()} aria-label="جستجو" />
        {source && (source.formId || source.datasetKey) && (
          <Tooltip title="جستجو با زبان طبیعی">
            <Button icon={<RobotOutlined />} onClick={() => setAsking(true)} aria-label="جستجو با زبان طبیعی" />
          </Tooltip>
        )}
        <Tooltip title={<div>{EXAMPLES.map((x) => <div key={x}>{x}</div>)}</div>}>
          <Button icon={<QuestionCircleOutlined />} aria-label="نمونه‌ها" />
        </Tooltip>
      </Space.Compact>
      {errors.length > 0 && (
        <div style={{ color: token.colorError, fontSize: 12 }}>
          {errors.map((e, i) => <div key={i}>{e.message}</div>)}
        </div>
      )}
      {asking && source && (
        <Translate source={source} onClose={() => setAsking(false)}
          onUse={(text) => { setAsking(false); onChange(text); setCursor(text.length); requestAnimationFrame(() => area.current?.focus()); }} />
      )}
    </div>
  );
}

/** «جستجو با زبان طبیعی»: the question goes to the AI, the RQL comes back for confirmation (nothing runs before «استفاده»). */
function Translate({ source, onUse, onClose }: { source: RqlSource; onUse: (text: string) => void; onClose: () => void }) {
  const [question, setQuestion] = useState("");
  const [answer, setAnswer] = useState<TranslateAnswer | null>(null);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);

  const ask = async () => {
    if (!question.trim()) return;
    setBusy(true);
    setFailure(null);
    setAnswer(null);
    try {
      setAnswer(await api.post<TranslateAnswer>("/query/rql/translate", { question, ...source }));
    } catch (e) {
      if (e instanceof ApiError && e.status === 503) setFailure("هوش مصنوعی در دسترس نیست؛ عبارت جستجو را دستی بنویسید.");
      else if (e instanceof ApiError && e.status === 429) setFailure("صف هوش مصنوعی پر است؛ کمی بعد دوباره تلاش کنید یا عبارت را دستی بنویسید.");
      else setFailure(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const usable = !!answer && answer.rql.length > 0;
  return (
    <Modal open title="جستجو با زبان طبیعی" onCancel={onClose} destroyOnHidden
      footer={<Space>
        <Button onClick={onClose}>انصراف</Button>
        <Button type="primary" disabled={!usable} onClick={() => { if (answer) { onUse(answer.errors.length ? answer.rql : answer.text || answer.rql); message.success("عبارت جستجو آماده است؛ برای اجرا Enter بزنید."); } }}>
          استفاده
        </Button>
      </Space>}>
      <Space orientation="vertical" style={{ width: "100%" }}>
        <Input.Search value={question} onChange={(e) => setQuestion(e.target.value)} onSearch={() => void ask()} loading={busy} enterButton="تبدیل"
          placeholder="مثلاً: وام‌های بالای ۵۰۰ میلیون شعبهٔ تهران که این ماه ثبت شده‌اند" maxLength={500} />
        {failure && <Alert type="warning" showIcon title={failure} />}
        {answer && (
          <>
            <Typography.Text type="secondary">عبارت پیشنهادی (پیش از اجرا بررسی کنید):</Typography.Text>
            <Typography.Paragraph code copyable style={{ marginBottom: 0 }}>{answer.text || answer.rql || "—"}</Typography.Paragraph>
            {answer.errors.map((e, i) => <Alert key={i} type="error" showIcon title={e.message} />)}
          </>
        )}
      </Space>
    </Modal>
  );
}
