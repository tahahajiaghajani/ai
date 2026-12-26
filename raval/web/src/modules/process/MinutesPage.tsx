// A committee's minutes («صورتجلسه») as a printable page: the case, the rule the committee voted by, every member's vote
// and comment (with a column to sign), and the decision. Kept with the case (server: EngineRun.Committee).
import { useNavigate, useParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { Alert, Button, Space, Spin, Tag, theme } from "antd";
import { PrinterOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import type { CommitteeMinutes } from "./api";
import { CaseNumber } from "./shared";

export function MinutesPage() {
  const { token } = theme.useToken();
  const cell: React.CSSProperties = { border: `1px solid ${token.colorBorder}`, padding: "6px 10px", verticalAlign: "top", textAlign: "start" };
  const head: React.CSSProperties = { ...cell, background: token.colorFillQuaternary, fontWeight: 600 };
  const { id, mid } = useParams();
  const nav = useNavigate();
  const q = useQuery({ queryKey: ["minutes", id, mid], queryFn: () => api.get<CommitteeMinutes>(`/instances/${id}/minutes/${mid}`) });
  if (q.isLoading) return <div className="page"><Spin /></div>;
  if (q.error || !q.data) return <div className="page"><Alert type="error" title={errorMessage(q.error)} /></div>;
  const m = q.data;
  const r = m.rules;
  const rules: [string, React.ReactNode][] = [
    ["شمار اعضا", faNum(r.members)],
    ["رأی موافق لازم", faNum(r.needed)],
    ["رئیس کمیته", r.chairName ?? "—"],
    ["موافقت رئیس", r.chairMustApprove ? "لازم است" : "لازم نیست"],
    ["حق وتوی رئیس", r.vetoLabel ? `با «${r.vetoLabel}»` : "ندارد"],
    ...(m.startedAt ? [["آغاز رأی‌گیری", formatJalali(m.startedAt, true)] as [string, React.ReactNode]] : []),
    ["تاریخ تصمیم", formatJalali(m.decidedAt, true)],
  ];
  return (
    <div className="page print-page" style={{ maxWidth: 900, margin: "0 auto", background: token.colorBgContainer }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "flex-start", borderBottom: `2px solid ${token.colorPrimary}`, paddingBottom: 8, marginBottom: 16 }}>
        <div>
          <div style={{ fontWeight: 700, fontSize: 18 }}>صورتجلسهٔ {m.title}</div>
          <div style={{ fontSize: 14 }}>{m.instance.processName}{m.instance.title ? ` — ${m.instance.title}` : ""}</div>
        </div>
        <div style={{ textAlign: "left", fontSize: 13 }}>
          <div>پرونده: <CaseNumber value={m.instance.number} /></div>
          <div>تاریخ: {formatJalali(m.decidedAt)}</div>
        </div>
      </div>
      <table style={{ width: "100%", borderCollapse: "collapse", marginBottom: 16 }}>
        <tbody>
          {rules.map(([label, value]) => (
            <tr key={label}><th style={{ ...head, width: "30%" }}>{label}</th><td style={cell}>{value}</td></tr>
          ))}
        </tbody>
      </table>
      <h4>رأی اعضا</h4>
      <table style={{ width: "100%", borderCollapse: "collapse", marginBottom: 16 }}>
        <thead>
          <tr>
            <th style={{ ...head, width: 40 }}>ردیف</th><th style={head}>عضو</th><th style={head}>رأی</th><th style={head}>توضیح</th>
            <th style={head}>زمان</th><th style={{ ...head, width: 110 }}>امضا</th>
          </tr>
        </thead>
        <tbody>
          {m.votes.map((v) => (
            <tr key={v.index}>
              <td style={cell}>{faNum(v.index + 1)}</td>
              <td style={cell}>
                {v.memberName} {v.chair && <Tag color="gold">رئیس</Tag>}
                {v.byName && <div className="muted" style={{ fontSize: 12 }}>ثبت رأی: {v.byName}{v.onBehalfOfName ? ` به جانشینی از ${v.onBehalfOfName}` : ""}</div>}
              </td>
              <td style={cell}>
                {v.outcome ? v.outcomeLabel ?? v.outcome : <span className="muted">رأی نداد</span>}
                {v.counted === false && <div className="muted" style={{ fontSize: 12 }}>شمرده نشد: رأی دوم همان شخص</div>}
              </td>
              <td style={{ ...cell, whiteSpace: "pre-wrap" }}>{v.comment ?? ""}</td>
              <td style={cell}>{v.at ? formatJalali(v.at, true) : ""}</td>
              <td style={cell} />
            </tr>
          ))}
        </tbody>
      </table>
      <div style={{ border: `1px solid ${token.colorBorder}`, padding: "10px 12px", marginBottom: 16 }}>
        <b>تصمیم کمیته: </b>
        <Tag color={m.approved ? "green" : "red"}>{m.approved ? r.approveLabel ?? "تصویب" : r.rejectLabel ?? "رد"}</Tag>
        <span>{m.reason}</span>
      </div>
      <Space className="no-print">
        <Button type="primary" icon={<PrinterOutlined />} onClick={() => window.print()}>چاپ</Button>
        <Button onClick={() => nav(`/instances/${id}`)}>بازگشت به پرونده</Button>
      </Space>
    </div>
  );
}
