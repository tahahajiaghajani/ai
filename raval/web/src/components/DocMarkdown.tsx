import { Fragment, type ReactNode } from "react";
import { Alert, Button, Divider, Tooltip, Typography, message, theme } from "antd";
import { CopyOutlined } from "@ant-design/icons";
import type { MdInline } from "@/modules/forms/collab/markdownSyntax";
import type { DocBlock } from "@/lib/markdownDoc";

/** A guide of the app's own (lib/markdownDoc.ts) as AntD's elements. Code blocks have a copy button: they are there to be
 *  pasted into another site's page. */
export function DocMarkdown({ blocks }: { blocks: DocBlock[] }) {
  return <>{blocks.map((b, i) => <Block key={i} block={b} />)}</>;
}

function Block({ block: b }: { block: DocBlock }) {
  const { token } = theme.useToken();
  switch (b.type) {
    case "heading": {
      const level = Math.min(5, b.level + 2) as 3 | 4 | 5;
      return <Typography.Title level={level} id={b.id} style={{ scrollMarginTop: 72, marginTop: b.level <= 2 ? 32 : 20 }}><Inline nodes={b.text} /></Typography.Title>;
    }
    case "paragraph":
      return <Typography.Paragraph><Inline nodes={b.text} /></Typography.Paragraph>;
    case "code":
      return <Code text={b.text} />;
    case "quote":
      return <Alert type="info" style={{ marginBottom: 16 }} title={<div className="doc-quote"><DocMarkdown blocks={b.blocks} /></div>} />;
    case "list": {
      const items = b.items.map((item, i) => (
        <li key={i} style={{ marginBottom: 6 }}>
          {item.map((child, k) => (child.type === "paragraph" && k === 0 ? <div key={k}><Inline nodes={child.text} /></div> : <Block key={k} block={child} />))}
        </li>
      ));
      const style = { paddingInlineStart: 26, marginBlock: "0 16px" };
      return b.ordered ? <ol start={b.start} style={{ ...style, listStyleType: "persian" }}>{items}</ol> : <ul style={style}>{items}</ul>;
    }
    case "table": {
      const cell = { border: `1px solid ${token.colorBorderSecondary}`, padding: "6px 10px", verticalAlign: "top", textAlign: "start" } as const;
      return (
        <div style={{ overflowX: "auto", marginBottom: 16 }}>
          <table style={{ borderCollapse: "collapse", width: "100%" }}>
            <thead><tr>{b.head.map((c, i) => <th key={i} style={{ ...cell, background: token.colorFillQuaternary, whiteSpace: "nowrap" }}><Inline nodes={c} /></th>)}</tr></thead>
            <tbody>{b.rows.map((r, i) => <tr key={i}>{r.map((c, k) => <td key={k} style={cell}><Inline nodes={c} /></td>)}</tr>)}</tbody>
          </table>
        </div>
      );
    }
    case "rule":
      return <Divider />;
  }
}

function Inline({ nodes }: { nodes: MdInline[] }): ReactNode {
  return nodes.map((n, i) => {
    switch (n.type) {
      case "text": return <Fragment key={i}>{n.text}</Fragment>;
      case "strong": return <strong key={i}><Inline nodes={n.children} /></strong>;
      case "em": return <em key={i}><Inline nodes={n.children} /></em>;
      case "code": return <Typography.Text key={i} code dir="ltr">{n.text}</Typography.Text>;
      case "link": {
        // an address shown as it is reads from the left
        const shown = n.children.length === 1 && n.children[0].type === "text" && n.children[0].text === n.href;
        return n.href.startsWith("#")
          ? <a key={i} href={n.href}><Inline nodes={n.children} /></a>
          : <a key={i} href={n.href} target="_blank" rel="noopener noreferrer" dir={shown ? "ltr" : undefined}><Inline nodes={n.children} /></a>;
      }
    }
  });
}

function Code({ text }: { text: string }) {
  const { token } = theme.useToken();
  return (
    <div style={{ position: "relative", marginBottom: 16 }}>
      <pre dir="ltr" style={{ background: token.colorFillTertiary, borderRadius: token.borderRadius, padding: "10px 44px 10px 12px", margin: 0, overflowX: "auto", fontSize: 13 }}>
        <code>{text}</code>
      </pre>
      <Tooltip title="رونوشت">
        <Button size="small" type="text" icon={<CopyOutlined />} aria-label="رونوشت" style={{ position: "absolute", top: 6, right: 6 }}
          onClick={() => navigator.clipboard?.writeText(text).then(() => message.success("رونوشت شد."), () => message.error("مرورگر اجازهٔ رونوشت نداد؛ متن را دستی انتخاب کنید."))} />
      </Tooltip>
    </div>
  );
}
