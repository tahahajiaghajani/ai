import { Fragment, useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { useNavigate } from "react-router";
import { AutoComplete, Typography, theme, type RefSelectProps } from "antd";
import { SearchOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, ApiError } from "./api";
import { normalize } from "@/lib/persian";

/** What GET /api/search answers (docs/spec/WORK.md §E): five groups, each trimmed by the server to what the person may see. */
export interface SearchItem {
  id: string;
  link: string;
  exact?: boolean;
  number?: string | null;
  title?: string | null;
  name?: string;
  key?: string;
  description?: string | null;
  formTitle?: string;
  workspaceName?: string;
  processName?: string;
  libraryName?: string;
  /** Records and documents found by words their title does not show: the piece of text they were found by. */
  excerpt?: SearchExcerpt | null;
}

/**
 * A short piece of the text a result was found by, as the server cut it from what the search reads for the person, and
 * the words it found there: [start, end) in UTF-16 positions of the text (JavaScript's own). The browser only marks them.
 */
export interface SearchExcerpt {
  text: string;
  marks: [number, number][];
}

export interface SearchGroup {
  kind: "records" | "cases" | "documents" | "forms" | "workspaces";
  label: string;
  items: SearchItem[];
  more: boolean;
  timedOut: boolean;
}

export interface SearchAnswer {
  q: string;
  groups: SearchGroup[];
}

/** Where the list of results may go: flipped or moved, sideways too, to stay on the screen. */
const POPUP_ALIGN = { overflow: { adjustX: true, adjustY: true, shiftX: true, shiftY: true } };

/** As the server: shorter texts are not searched. */
export const SEARCH_MIN_LENGTH = 2;
const DEBOUNCE_MS = 250;

/** The lines of an item: what it is called, where it lives, and its number. */
function describe(kind: SearchGroup["kind"], i: SearchItem): { title: string; sub?: string; number?: string } {
  switch (kind) {
    case "records":
      return { title: i.title || i.number || "بدون عنوان", sub: [i.formTitle, i.workspaceName].filter(Boolean).join(" · "), number: i.number ?? undefined };
    case "cases":
      return { title: i.title || i.number || "پرونده", sub: i.processName, number: i.number ?? undefined };
    case "documents":
      return { title: i.title || i.name || "سند", sub: i.libraryName };
    case "forms":
      return { title: i.title || i.key || "", sub: i.workspaceName };
    default:
      return { title: i.name || i.key || "", sub: i.description ?? undefined };
  }
}

/** The pieces of an excerpt in order, plain and marked; a mark out of order, empty or outside the text is left out. */
export function excerptPieces(excerpt: SearchExcerpt): { text: string; marked: boolean }[] {
  const pieces: { text: string; marked: boolean }[] = [];
  let at = 0;
  for (const [start, end] of excerpt.marks) {
    if (!Number.isInteger(start) || !Number.isInteger(end) || start < at || end <= start || end > excerpt.text.length) continue;
    if (start > at) pieces.push({ text: excerpt.text.slice(at, start), marked: false });
    pieces.push({ text: excerpt.text.slice(start, end), marked: true });
    at = end;
  }
  if (at < excerpt.text.length) pieces.push({ text: excerpt.text.slice(at), marked: false });
  return pieces;
}

/** The excerpt under a result, at most two lines, the words the server found marked. */
function ExcerptLine({ excerpt }: { excerpt: SearchExcerpt }) {
  const { token } = theme.useToken();
  return (
    <div
      className="search-excerpt"
      dir="auto"
      style={{
        fontSize: 12, color: token.colorTextSecondary, whiteSpace: "normal",
        display: "-webkit-box", WebkitLineClamp: 2, WebkitBoxOrient: "vertical", overflow: "hidden",
      }}
    >
      {excerptPieces(excerpt).map((p, i) => p.marked
        ? <mark key={i} style={{ background: token.colorWarningBg, color: token.colorText, padding: 0, borderRadius: 2 }}>{p.text}</mark>
        : <Fragment key={i}>{p.text}</Fragment>)}
    </div>
  );
}

function ItemLabel({ kind, item }: { kind: SearchGroup["kind"]; item: SearchItem }) {
  const d = describe(kind, item);
  return (
    <div style={{ lineHeight: 1.5 }}>
      <div style={{ display: "flex", gap: 8, justifyContent: "space-between", alignItems: "baseline" }}>
        <Typography.Text strong={item.exact} ellipsis style={{ minWidth: 0 }}>{d.title}</Typography.Text>
        {d.number && d.number !== d.title && <span className="ltr muted" style={{ flexShrink: 0, fontSize: 12 }}>{d.number}</span>}
      </div>
      {d.sub && <Typography.Text type="secondary" ellipsis style={{ fontSize: 12, display: "block" }}>{d.sub}</Typography.Text>}
      {item.excerpt?.text && <ExcerptLine excerpt={item.excerpt} />}
    </div>
  );
}

function GroupLabel({ group }: { group: SearchGroup }) {
  return (
    <span>
      {group.label}
      {group.more && <span className="muted" style={{ marginInlineStart: 8, fontWeight: "normal" }}>بیشتر هم هست؛ دقیق‌تر بنویسید</span>}
    </span>
  );
}

/** Whether a key press is the search shortcut: Ctrl/⌘+K anywhere, «/» outside a text box (by key position: any layout). */
function isShortcut(e: KeyboardEvent): boolean {
  if ((e.ctrlKey || e.metaKey) && !e.altKey && e.code === "KeyK") return true;
  if (e.ctrlKey || e.metaKey || e.altKey || e.code !== "Slash") return false;
  const t = e.target;
  return !(t instanceof HTMLElement && (t.isContentEditable || /^(input|textarea|select)$/i.test(t.tagName)));
}

/**
 * The header search («جستجو در همه‌جا»): one box for records (an exact number in any form, or words), cases, documents,
 * forms and workspaces — what the person may see, as the server trims it; a record or document found by words its title
 * does not show comes with the piece of text they are in, marked (`excerpt`). Ctrl+K or «/» puts the cursor in it; Enter
 * opens the first result (an exact number first); results come grouped by kind. Only the results of the text in the box
 * are offered: Enter pressed before they come (a scanner, a quick typist) searches the text at once and opens its first
 * result when it comes — unless the person changes the text or leaves the box meanwhile. `compact` (a phone): the box
 * takes the room the header leaves, with a short placeholder.
 */
export function GlobalSearch({ compact = false }: { compact?: boolean }) {
  const nav = useNavigate();
  const ref = useRef<RefSelectProps>(null);
  const [text, setText] = useState("");
  const [q, setQ] = useState("");
  // the text whose first result Enter opens when its results come
  const [pending, setPending] = useState<string | null>(null);

  useEffect(() => {
    const t = setTimeout(() => setQ(text.trim()), DEBOUNCE_MS);
    return () => clearTimeout(t);
  }, [text]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (!isShortcut(e)) return;
      e.preventDefault();
      ref.current?.focus();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);

  const searchable = normalize(q).trim().length >= SEARCH_MIN_LENGTH;
  const answer = useQuery({
    queryKey: ["search", q],
    queryFn: ({ signal }) => api.get<SearchAnswer>("/search", { q }, signal),
    enabled: searchable,
    staleTime: 10_000,
  });

  const { found, links, first } = useMemo(() => {
    const links = new Map<string, string>();
    const found: { label: ReactNode; title: string; options: { value: string; label: ReactNode; disabled?: boolean }[] }[] = [];
    // what Enter opens: the first result of the first group that has any, as the list makes it active (an exact number's
    // group comes first)
    let first: string | undefined;
    if (!searchable || !answer.data) return { found, links, first };
    for (const g of answer.data.groups) {
      if (g.timedOut) {
        found.push({
          label: <GroupLabel group={g} />, title: g.label,
          options: [{ value: `${g.kind}:timeout`, disabled: true, label: <span className="muted">این بخش به‌موقع پاسخ نداد؛ دوباره جستجو کنید.</span> }],
        });
        continue;
      }
      if (g.items.length === 0) continue;
      first ??= g.items[0].link;
      found.push({
        label: <GroupLabel group={g} />, title: g.label,
        options: g.items.map((i) => {
          const value = `${g.kind}:${i.id}`;
          links.set(value, i.link);
          return { value, label: <ItemLabel kind={g.kind} item={i} /> };
        }),
      });
    }
    return { found, links, first };
  }, [searchable, answer.data]);

  // the results are those of the text in the box only: those of the text before it must not open (with Enter, the first
  // one, active) while the box waits to search the next one
  const current = q === text.trim();
  const options = current ? found : [];
  const settled = searchable && !answer.isFetching && current;

  const open = useCallback((link: string) => {
    setPending(null);
    setText("");
    ref.current?.blur();
    nav(link);
  }, [nav]);

  // Enter came before the results of its text: their first opens when they come (none: nothing opens)
  useEffect(() => {
    if (pending === null || pending !== q || answer.isFetching) return;
    setPending(null);
    if (first) open(first);
  }, [pending, q, answer.isFetching, first, open]);

  const notFound = !searchable ? null
    : !current ? <span className="muted">در حال جستجو…</span>
    : answer.error ? <span>{answer.error instanceof ApiError ? answer.error.message : "جستجو انجام نشد."}</span>
    : settled ? <span className="muted">چیزی پیدا نشد.</span>
    : <span className="muted">در حال جستجو…</span>;

  return (
    <div style={{ flex: 1, minWidth: compact ? 0 : 140, maxWidth: 420 }}>
      <AutoComplete
        ref={ref}
        value={text}
        // a chosen result opens (onSelect); its value is no text to search. A changed text drops an Enter given before.
        onChange={(v) => {
          setPending(null);
          if (typeof v !== "string") setText(""); else if (!links.has(v)) setText(v);
        }}
        onSelect={(value: string) => {
          const link = links.get(value);
          if (link) open(link);
        }}
        // Enter when the list holds no results of the text yet (it opened none): the text is searched at once and its
        // first result opens when it comes
        onKeyDown={(e) => {
          const typed = text.trim();
          if (e.key !== "Enter" || e.nativeEvent.isComposing || (current && answer.data)) return;
          if (normalize(typed).trim().length < SEARCH_MIN_LENGTH) return;
          setQ(typed);
          setPending(typed);
        }}
        onBlur={() => setPending(null)}
        options={options}
        filterOption={false}
        defaultActiveFirstOption
        notFoundContent={notFound}
        virtual={false}
        allowClear
        prefix={<SearchOutlined className="muted" />}
        placeholder={compact ? "جستجو" : "جستجو در همه‌جا (Ctrl+K)"}
        aria-label="جستجو در همه‌جا"
        popupMatchSelectWidth={false}
        // the list is wider than the box: on a narrow screen it moves sideways to stay on it (the select's own placements
        // only flip it, which leaves it cut at the screen's edge)
        popupAlign={POPUP_ALIGN}
        styles={{ popup: { root: { width: 400, maxWidth: "calc(100vw - 32px)" } } }}
        style={{ width: "100%" }}
      />
    </div>
  );
}
