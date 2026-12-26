// The thin «نسخهٔ نمایشی» banner above the signed-in pages while demo mode is on (docs/spec/DEMO.md §3), with the demo
// settings' notice — without the title again when the notice starts with it (the seeder's «نسخهٔ نمایشی — …»). Dark text
// on the warning colour's background: AntD's warning text colour is the warning colour itself, too light to read there.
// Off, nothing shows.
import { theme } from "antd";
import { DEMO_TITLE, noticeAfterTitle, useDemo } from "./demo";

export function DemoBanner() {
  const demo = useDemo();
  const { token } = theme.useToken();
  if (!demo.data) return null;
  const notice = noticeAfterTitle(demo.data.notice);
  return (
    <div role="status" className="demo-banner no-print"
      style={{
        background: token.colorWarningBg, borderBottom: `1px solid ${token.colorWarningBorder}`, color: token.colorText,
        fontSize: 12, lineHeight: "24px", paddingInline: 16, textAlign: "center", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap",
      }}>
      <strong>{DEMO_TITLE}</strong>
      {notice && <span> — {notice}</span>}
    </div>
  );
}
