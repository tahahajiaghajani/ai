// The workflow's state diagram (layout: model.ts layoutDiagram): statuses as boxes in a column per category, transitions
// as arrows; a transition's name opens it.
import { useId, type KeyboardEvent } from "react";
import { theme } from "antd";
import { layoutDiagram, type StatusInfo } from "./model";
import type { WorkflowDef } from "@/components/forms/schema";

export function WorkflowDiagram({ statuses, workflow, initial, selected, onPick }: {
  statuses: StatusInfo[];
  workflow: WorkflowDef;
  initial: string | null;
  /** the transition being edited (drawn in the primary colour) */
  selected?: string | null;
  onPick?: (transitionId: string) => void;
}) {
  const { token } = theme.useToken();
  // an id usable inside url(#…) whatever React's format
  const uid = `wf${useId().replace(/[^A-Za-z0-9_-]/g, "")}`;
  const d = layoutDiagram(statuses, workflow, initial);
  const line = token.colorTextTertiary;
  const key = (id: string) => (e: KeyboardEvent) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); onPick?.(id); } };

  return (
    <div style={{ overflowX: "auto" }}>
      <svg role="img" aria-label="نمودار وضعیت‌ها و گذارها" viewBox={`0 0 ${d.width} ${d.height}`} width={d.width} height={d.height}
        style={{ display: "block", maxWidth: "100%", height: "auto", margin: "0 auto", fontFamily: "inherit" }}>
        <defs>
          <marker id={`${uid}-a`} viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
            <path d="M0,0 L10,5 L0,10 z" fill={line} />
          </marker>
          <marker id={`${uid}-s`} viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
            <path d="M0,0 L10,5 L0,10 z" fill={token.colorPrimary} />
          </marker>
        </defs>
        {d.columns.map((c) => (
          <text key={c.category} x={c.x} y={22} textAnchor="middle" fontSize={12} fill={token.colorTextSecondary}>{c.label}</text>
        ))}
        {d.edges.map((e) => {
          const on = selected === e.transition;
          return (
            <path key={e.key} d={`M ${e.x1} ${e.y1} Q ${e.cx} ${e.cy} ${e.x2} ${e.y2}`} fill="none" stroke={on ? token.colorPrimary : line}
              strokeWidth={on ? 2 : 1.3} strokeDasharray={e.any ? "4 3" : undefined} markerEnd={`url(#${uid}-${on ? "s" : "a"})`} />
          );
        })}
        {d.nodes.map((n) => (
          <g key={n.value}>
            {n.initial && (
              <>
                {/* the initial status: a dot with an arrow into it, as state diagrams draw it */}
                <circle cx={n.x + n.w + 22} cy={n.y + n.h / 2} r={6} fill={token.colorText} />
                <line x1={n.x + n.w + 16} y1={n.y + n.h / 2} x2={n.x + n.w + 1} y2={n.y + n.h / 2} stroke={token.colorText} strokeWidth={1.3} markerEnd={`url(#${uid}-a)`} />
              </>
            )}
            <rect x={n.x} y={n.y} width={n.w} height={n.h} rx={8} fill={token.colorBgContainer} stroke={n.color} strokeWidth={2} />
            <text x={n.x + n.w / 2} y={n.y + n.h / 2} textAnchor="middle" dominantBaseline="central" fontSize={13} fill={token.colorText}>
              <title>{n.label}</title>
              {n.label.length > 18 ? `${n.label.slice(0, 17)}…` : n.label}
            </text>
          </g>
        ))}
        {d.edges.map((e) => {
          const on = selected === e.transition;
          return (
            <text key={`${e.key}:label`} x={e.lx} y={e.ly} textAnchor="middle" dominantBaseline="central" fontSize={12}
              fill={on ? token.colorPrimary : token.colorText} fontWeight={on ? 600 : undefined}
              stroke={token.colorBgContainer} strokeWidth={4} paintOrder="stroke" strokeLinejoin="round"
              style={{ cursor: onPick ? "pointer" : undefined }} role={onPick ? "button" : undefined} tabIndex={onPick ? 0 : undefined}
              onClick={() => onPick?.(e.transition)} onKeyDown={onPick ? key(e.transition) : undefined}>
              {e.label || "—"}
            </text>
          );
        })}
      </svg>
    </div>
  );
}
