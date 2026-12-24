import type { CSSProperties, ReactNode } from "react";
import { useDraggable, useDroppable } from "@dnd-kit/core";
import { SortableContext, useSortable, verticalListSortingStrategy } from "@dnd-kit/sortable";
import { Button, Col, Row, Space, Tag, Tooltip, Typography, theme } from "antd";
import {
  AppstoreOutlined, BorderOuterOutlined, CalculatorOutlined, CalendarOutlined, CheckSquareOutlined, CopyOutlined, DeleteOutlined,
  EyeInvisibleOutlined, FieldNumberOutlined, FileOutlined, FontSizeOutlined, HolderOutlined, IdcardOutlined, LinkOutlined, LockOutlined,
  MinusOutlined, NumberOutlined, PicCenterOutlined, ProfileOutlined, TableOutlined, TeamOutlined, UnorderedListOutlined,
} from "@ant-design/icons";
import {
  CONTAINER_LABELS, FIELD_TYPE_LABELS, isContainer, type Component, type ContainerType, type FieldComponent, type FieldType,
} from "@/components/forms/schema";
import { innerLists, type ListId } from "./tree";

export const PALETTE: { title: string; types: (FieldType | ContainerType)[] }[] = [
  { title: "چیدمان", types: ["section", "columns", "tabs"] },
  { title: "متن و عدد", types: ["text", "textarea", "richtext", "number", "currency", "percent"] },
  { title: "شناسه‌ها و تماس", types: ["nationalCode", "legalId", "sheba", "card", "mobile", "phone", "postalCode", "email"] },
  { title: "تاریخ و زمان", types: ["date", "datetime", "time"] },
  { title: "انتخاب", types: ["select", "multiselect", "radio", "checkbox", "checkboxes", "switch", "rating", "slider"] },
  { title: "سازمان", types: ["user", "users", "group", "orgUnit"] },
  { title: "فایل و امضا", types: ["file", "files", "image", "signature"] },
  { title: "پیشرفته", types: ["lookup", "grid", "calc", "autonumber", "hidden"] },
  { title: "نمایشی", types: ["html", "divider"] },
];

const ICONS: Partial<Record<FieldType | ContainerType, ReactNode>> = {
  section: <BorderOuterOutlined />, columns: <AppstoreOutlined />, tabs: <ProfileOutlined />,
  text: <FontSizeOutlined />, textarea: <FontSizeOutlined />, richtext: <FontSizeOutlined />, number: <NumberOutlined />, currency: <FieldNumberOutlined />, percent: <NumberOutlined />,
  nationalCode: <IdcardOutlined />, legalId: <IdcardOutlined />, sheba: <IdcardOutlined />, card: <IdcardOutlined />,
  date: <CalendarOutlined />, datetime: <CalendarOutlined />, time: <CalendarOutlined />,
  select: <UnorderedListOutlined />, multiselect: <UnorderedListOutlined />, radio: <CheckSquareOutlined />, checkbox: <CheckSquareOutlined />, checkboxes: <CheckSquareOutlined />,
  user: <TeamOutlined />, users: <TeamOutlined />, group: <TeamOutlined />, orgUnit: <TeamOutlined />,
  file: <FileOutlined />, files: <FileOutlined />, image: <FileOutlined />, signature: <FileOutlined />,
  lookup: <LinkOutlined />, grid: <TableOutlined />, calc: <CalculatorOutlined />, autonumber: <NumberOutlined />, hidden: <EyeInvisibleOutlined />,
  html: <PicCenterOutlined />, divider: <MinusOutlined />,
};

export const typeLabel = (t: FieldType | ContainerType) => (t in CONTAINER_LABELS ? CONTAINER_LABELS[t as ContainerType] : FIELD_TYPE_LABELS[t as FieldType]);

const paletteItem = (token: ReturnType<typeof theme.useToken>["token"]): CSSProperties => ({
  display: "flex", alignItems: "center", gap: 6, padding: "5px 8px", border: `1px solid ${token.colorBorderSecondary}`, borderRadius: 6,
  background: token.colorBgContainer, cursor: "grab", fontSize: 13, userSelect: "none",
});

export function Palette({ onAdd }: { onAdd: (type: FieldType | ContainerType) => void }) {
  return (
    <div>
      {PALETTE.map((g) => (
        <div key={g.title} style={{ marginBottom: 12 }}>
          <Typography.Text type="secondary" style={{ fontSize: 12 }}>{g.title}</Typography.Text>
          <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 6, marginTop: 4 }}>
            {g.types.map((t) => <PaletteItem key={t} type={t} onAdd={onAdd} />)}
          </div>
        </div>
      ))}
    </div>
  );
}

function PaletteItem({ type, onAdd }: { type: FieldType | ContainerType; onAdd: (t: FieldType | ContainerType) => void }) {
  const { attributes, listeners, setNodeRef, isDragging } = useDraggable({ id: `new:${type}`, data: { kind: "new", type } });
  const { token } = theme.useToken();
  return (
    <div ref={setNodeRef} {...listeners} {...attributes} style={{ ...paletteItem(token), opacity: isDragging ? 0.5 : 1 }} onClick={() => onAdd(type)}
      title="بکشید و روی بوم رها کنید یا کلیک کنید">
      {ICONS[type]}<span>{typeLabel(type)}</span>
    </div>
  );
}

export interface CanvasProps {
  selected: string | null;
  onSelect: (key: string) => void;
  onRemove: (key: string) => void;
  onDuplicate: (key: string) => void;
  issuesByKey: Map<string, "error" | "warning">;
}

export function CanvasList({ id, components, label, ...p }: { id: ListId; components: Component[]; label?: string } & CanvasProps) {
  const { setNodeRef, isOver } = useDroppable({ id: `list:${id}`, data: { kind: "list", listId: id } });
  const { token } = theme.useToken();
  return (
    <SortableContext id={id} items={components.map((c) => c.key)} strategy={verticalListSortingStrategy}>
      <div ref={setNodeRef} style={{
        minHeight: components.length ? 24 : 56, padding: 6, borderRadius: 6, transition: "background .15s",
        background: isOver ? token.colorPrimaryBg : id === "root" ? "transparent" : token.colorFillQuaternary, border: id === "root" ? undefined : `1px dashed ${token.colorBorder}`,
      }}>
        {label && <Typography.Text type="secondary" style={{ fontSize: 11 }}>{label}</Typography.Text>}
        {components.map((c) => <CanvasItem key={c.key} comp={c} listId={id} {...p} />)}
        {components.length === 0 && <div className="muted" style={{ textAlign: "center", fontSize: 12, padding: 8 }}>اجزا را اینجا رها کنید</div>}
      </div>
    </SortableContext>
  );
}

function CanvasItem({ comp, listId, ...p }: { comp: Component; listId: ListId } & CanvasProps) {
  const { attributes, listeners, setNodeRef, transform, transition, isDragging } = useSortable({ id: comp.key, data: { kind: "item", key: comp.key, listId } });
  const { token } = theme.useToken();
  const selected = p.selected === comp.key;
  const issue = p.issuesByKey.get(comp.key);
  const style: CSSProperties = {
    transform: transform ? `translate3d(${transform.x}px, ${transform.y}px, 0)` : undefined,
    transition,
    opacity: isDragging ? 0.4 : 1,
    marginBottom: 6,
    padding: "6px 8px",
    borderRadius: 6,
    background: token.colorBgContainer,
    border: `1px solid ${selected ? token.colorPrimary : issue === "error" ? token.colorError : issue === "warning" ? token.colorWarning : token.colorBorderSecondary}`,
    boxShadow: selected ? `0 0 0 2px ${token.colorPrimaryBg}` : undefined,
    cursor: "pointer",
  };
  const f = comp as FieldComponent;
  return (
    <div ref={setNodeRef} style={style} onClick={(e) => { e.stopPropagation(); p.onSelect(comp.key); }}>
      <div style={{ display: "flex", alignItems: "center", gap: 6 }}>
        <span {...attributes} {...listeners} style={{ cursor: "grab", color: token.colorTextTertiary }} onClick={(e) => e.stopPropagation()}><HolderOutlined /></span>
        <span style={{ color: token.colorPrimary }}>{ICONS[comp.type]}</span>
        <span style={{ flex: 1, minWidth: 0, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>
          {isContainer(comp) ? <b>{comp.type === "section" ? comp.label || CONTAINER_LABELS.section : CONTAINER_LABELS[comp.type]}</b>
            : f.type === "divider" ? <span className="muted">— {f.label || "جداکننده"} —</span>
            : f.type === "html" ? <span className="muted">{(f.content ?? "").replace(/<[^>]+>/g, " ").slice(0, 60)}</span>
            : <>{f.label}{f.required && <span style={{ color: token.colorError }}> *</span>}</>}
        </span>
        <Space size={2}>
          {!isContainer(comp) && <Tag style={{ marginInlineEnd: 0, fontSize: 11 }}>{FIELD_TYPE_LABELS[f.type]}</Tag>}
          {f.sensitive && <Tooltip title="حساس"><LockOutlined style={{ color: token.colorWarningTextActive }} /></Tooltip>}
          {(f.visibleIf || f.requiredIf || f.readOnlyIf || (comp as any).visibleIf) && <Tooltip title="شرط دارد"><Tag color="purple" style={{ marginInlineEnd: 0, fontSize: 11 }}>شرط</Tag></Tooltip>}
          {f.calc && f.type !== "calc" && <Tag color="cyan" style={{ marginInlineEnd: 0, fontSize: 11 }}>فرمول</Tag>}
          {f.unique && <Tag color="gold" style={{ marginInlineEnd: 0, fontSize: 11 }}>یکتا</Tag>}
          <span className="ltr muted" style={{ fontSize: 11 }}>{comp.key}</span>
          <Tooltip title="رونوشت"><Button size="small" type="text" icon={<CopyOutlined />} onClick={(e) => { e.stopPropagation(); p.onDuplicate(comp.key); }} /></Tooltip>
          <Tooltip title="حذف"><Button size="small" type="text" danger icon={<DeleteOutlined />} onClick={(e) => { e.stopPropagation(); p.onRemove(comp.key); }} /></Tooltip>
        </Space>
      </div>
      {f.type === "grid" && (
        <div style={{ marginTop: 4, display: "flex", gap: 4, flexWrap: "wrap" }}>
          {(f.components ?? []).map((c) => <Tag key={c.key} style={{ fontSize: 11 }}>{c.label}</Tag>)}
        </div>
      )}
      {isContainer(comp) && (
        comp.type === "columns" ? (
          <Row gutter={6} style={{ marginTop: 6 }}>
            {innerLists(comp).map((l, i) => (
              <Col key={l.id} span={Math.max(1, Math.min(24, comp.columns[i]?.width || Math.floor(24 / comp.columns.length)))}>
                <CanvasList id={l.id} components={l.components} label={l.label} {...p} />
              </Col>
            ))}
          </Row>
        ) : (
          <div style={{ marginTop: 6, display: "flex", flexDirection: "column", gap: 6 }}>
            {innerLists(comp).map((l) => <CanvasList key={l.id} id={l.id} components={l.components} label={comp.type === "tabs" ? l.label : undefined} {...p} />)}
          </div>
        )
      )}
    </div>
  );
}
