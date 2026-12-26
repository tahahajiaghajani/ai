import { Fragment, type ReactNode } from "react";

// the blinking cursor of a streaming answer (inline styles are allowed by the server's CSP)
if (typeof document !== "undefined" && !document.getElementById("raval-ai-css")) {
  const style = document.createElement("style");
  style.id = "raval-ai-css";
  style.textContent = "@keyframes ai-blink { to { opacity: 0; } } .ai-text p:last-child { margin-bottom: 0; }";
  document.head.appendChild(style);
}

/**
 * Renders a model's answer: paragraphs, line breaks, headings (#), bullet and numbered lists, **bold**, `code`
 * and fenced code blocks — built as React elements (never HTML from the model), right-to-left with each block's
 * direction taken from its own text.
 */
export function AiText({ text, streaming = false }: { text: string; streaming?: boolean }) {
  const blocks = parse(text);
  return (
    <div className="ai-text" style={{ lineHeight: 1.9, wordBreak: "break-word" }}>
      {blocks.map((b, i) => (
        <Fragment key={i}>{render(b, i === blocks.length - 1 && streaming)}</Fragment>
      ))}
      {streaming && blocks.length === 0 && <Cursor />}
    </div>
  );
}

function Cursor() {
  return <span className="ai-cursor" aria-hidden style={{ display: "inline-block", width: 7, height: "1em", marginInlineStart: 2, verticalAlign: "text-bottom", background: "currentColor", opacity: 0.5, animation: "ai-blink 1s steps(2) infinite" }} />;
}

type Block =
  | { kind: "p"; lines: string[] }
  | { kind: "h"; level: number; text: string }
  | { kind: "ul" | "ol"; items: string[] }
  | { kind: "code"; text: string };

function parse(text: string): Block[] {
  const lines = text.replace(/\r\n/g, "\n").split("\n");
  const blocks: Block[] = [];
  let para: string[] = [];
  let list: { kind: "ul" | "ol"; items: string[] } | null = null;
  let code: string[] | null = null;
  const endPara = () => {
    if (para.length) blocks.push({ kind: "p", lines: para });
    para = [];
  };
  const endList = () => {
    if (list) blocks.push(list);
    list = null;
  };
  for (const raw of lines) {
    if (code) {
      if (raw.trim().startsWith("```")) {
        blocks.push({ kind: "code", text: code.join("\n") });
        code = null;
      } else code.push(raw);
      continue;
    }
    const line = raw.trimEnd();
    if (line.trim().startsWith("```")) {
      endPara();
      endList();
      code = [];
      continue;
    }
    const h = /^(#{1,4})\s+(.*)$/.exec(line.trim());
    const ul = /^\s*[-*•]\s+(.*)$/.exec(line);
    const ol = /^\s*([0-9۰-۹]+)[.)\-]\s+(.*)$/.exec(line);
    if (h) {
      endPara();
      endList();
      blocks.push({ kind: "h", level: h[1].length, text: h[2] });
    } else if (ul || ol) {
      endPara();
      const kind = ul ? "ul" : "ol";
      if (!list || list.kind !== kind) {
        endList();
        list = { kind, items: [] };
      }
      list.items.push(ul ? ul[1] : ol![2]);
    } else if (line.trim() === "") {
      endPara();
      endList();
    } else {
      endList();
      para.push(line);
    }
  }
  if (code) blocks.push({ kind: "code", text: (code as string[]).join("\n") });
  endPara();
  endList();
  return blocks;
}

/** **bold** and `code` inside a line */
function inline(text: string): ReactNode[] {
  const parts: ReactNode[] = [];
  const re = /(\*\*[^*]+\*\*|`[^`]+`)/g;
  let last = 0;
  let m: RegExpExecArray | null;
  let k = 0;
  while ((m = re.exec(text))) {
    if (m.index > last) parts.push(text.slice(last, m.index));
    const t = m[0];
    parts.push(t.startsWith("**") ? <strong key={k++}>{t.slice(2, -2)}</strong> : <code key={k++} className="ltr" style={{ background: "var(--ant-color-fill-secondary, rgba(0,0,0,0.06))", padding: "0 4px", borderRadius: 4 }}>{t.slice(1, -1)}</code>);
    last = m.index + t.length;
  }
  if (last < text.length) parts.push(text.slice(last));
  return parts;
}

function render(b: Block, cursor: boolean): ReactNode {
  const tail = cursor ? <Cursor /> : null;
  switch (b.kind) {
    case "h":
      return (
        <div dir="auto" style={{ fontWeight: 700, fontSize: b.level <= 2 ? 16 : 15, margin: "8px 0 4px" }}>
          {inline(b.text)}
          {tail}
        </div>
      );
    case "ul":
    case "ol": {
      const Tag = b.kind;
      return (
        <Tag style={{ margin: "4px 0", paddingInlineStart: 24 }}>
          {b.items.map((it, i) => (
            <li key={i} dir="auto">
              {inline(it)}
              {i === b.items.length - 1 && tail}
            </li>
          ))}
        </Tag>
      );
    }
    case "code":
      return (
        <pre className="ltr" style={{ background: "var(--ant-color-fill-tertiary, rgba(0,0,0,0.04))", padding: 8, borderRadius: 6, overflowX: "auto", margin: "6px 0", fontSize: 13 }}>
          {b.text}
          {tail}
        </pre>
      );
    default:
      return (
        <p dir="auto" style={{ margin: "0 0 8px" }}>
          {b.lines.map((l, i) => (
            <Fragment key={i}>
              {i > 0 && <br />}
              {inline(l)}
            </Fragment>
          ))}
          {tail}
        </p>
      );
  }
}
