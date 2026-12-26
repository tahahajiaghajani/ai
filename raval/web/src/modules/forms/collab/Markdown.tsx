import { Fragment, useMemo, type ReactNode } from "react";
import { theme } from "antd";
import { parseMarkdown, type MdInline } from "./markdownSyntax";

/**
 * A comment's text with its markdown (markdown.ts): React elements only — the text is never inserted as HTML, links
 * open http and https addresses only, in a new tab without access to this page. `renderText` shows the plain pieces
 * (the comment's @mentions are marked there).
 */
export function Markdown({ text, renderText }: { text: string; renderText?: (text: string) => ReactNode }) {
  const { token } = theme.useToken();
  const blocks = useMemo(() => parseMarkdown(text), [text]);
  const code = { background: token.colorFillTertiary, borderRadius: token.borderRadiusSM, fontSize: "0.9em" };

  const inline = (nodes: MdInline[]): ReactNode =>
    nodes.map((n, i) => {
      switch (n.type) {
        case "text": return <Fragment key={i}>{renderText ? renderText(n.text) : n.text}</Fragment>;
        case "strong": return <strong key={i}>{inline(n.children)}</strong>;
        case "em": return <em key={i}>{inline(n.children)}</em>;
        case "code": return <code key={i} dir="ltr" style={{ ...code, padding: "0 4px" }}>{n.text}</code>;
        case "link": return <a key={i} href={n.href} target="_blank" rel="noopener noreferrer">{inline(n.children)}</a>;
      }
    });

  return (
    <div className="comment-markdown">
      {blocks.map((b, i) => {
        if (b.type === "code")
          return (
            <pre key={i} dir="ltr" style={{ ...code, padding: "6px 10px", margin: "4px 0", overflowX: "auto", whiteSpace: "pre" }}>
              <code>{b.text}</code>
            </pre>
          );
        if (b.type === "list") {
          const items = b.items.map((item, k) => <li key={k} style={{ whiteSpace: "pre-wrap" }}>{inline(item)}</li>);
          return b.ordered
            ? <ol key={i} start={b.start} style={{ margin: "4px 0", paddingInlineStart: 22, listStyleType: "persian" }}>{items}</ol>
            : <ul key={i} style={{ margin: "4px 0", paddingInlineStart: 22 }}>{items}</ul>;
        }
        return (
          <p key={i} style={{ margin: "4px 0", whiteSpace: "pre-wrap" }}>
            {b.lines.map((line, k) => <Fragment key={k}>{k > 0 && <br />}{inline(line)}</Fragment>)}
          </p>
        );
      })}
    </div>
  );
}
