// The thin «نسخهٔ نمایشی» banner above the signed-in pages while demo mode is on (docs/spec/DEMO.md §3), with the demo
// settings' notice. Off, nothing shows.
import { theme } from "antd";
import { useDemo } from "./demo";

export function DemoBanner() {
  const demo = useDemo();
  const { token } = theme.useToken();
  if (!demo.data) return null;
  return (
    <div role="status" className="demo-banner no-print"
      style={{
        background: token.colorWarningBg, borderBottom: `1px solid ${token.colorWarningBorder}`, color: token.colorWarningText,
        fontSize: 12, lineHeight: "24px", paddingInline: 16, textAlign: "center", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap",
      }}>
      <strong>نسخهٔ نمایشی</strong>
      {demo.data.notice && <span> — {demo.data.notice}</span>}
    </div>
  );
}
