// «کارهای من» (docs/spec/WORK.md §E): the person's records across every form — GET /api/me/work — and «به من بسپار»,
// POST /api/me/work/assign, shared by the page and the home widget.
import { useState } from "react";
import { Button, Space, Tag, Tooltip, message } from "antd";
import { UserAddOutlined } from "@ant-design/icons";
import { useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";

export type WorkTab = "all" | "owned" | "assigned" | "watching" | "mentioned";
export type WorkReason = Exclude<WorkTab, "all">;

/** The tabs in the order shown: everything, then what is the person's to do first. */
export const WORK_TABS: { key: WorkTab; label: string }[] = [
  { key: "all", label: "همه" },
  { key: "assigned", label: "به من سپرده" },
  { key: "owned", label: "مالک هستم" },
  { key: "watching", label: "دنبال می‌کنم" },
  { key: "mentioned", label: "از من نام برده‌اند" },
];

export const REASON_LABELS: Record<WorkReason, string> = {
  owned: "مالک",
  assigned: "مسئول",
  watching: "دنبال می‌کنم",
  mentioned: "نام برده شده",
};

const REASON_COLORS: Record<WorkReason, string> = { owned: "gold", assigned: "blue", watching: "default", mentioned: "purple" };

export const EMPTY_TEXT: Record<WorkTab, string> = {
  all: "رکوردی از آنِ شما نیست",
  assigned: "رکوردی به شما سپرده نشده است",
  owned: "مالک رکوردی نیستید",
  watching: "رکوردی را دنبال نمی‌کنید",
  mentioned: "در نظرها از شما نام برده نشده است",
};

export interface WorkItem {
  id: string;
  formId: string;
  formTitle: string;
  workspaceName?: string | null;
  number?: string | null;
  title?: string | null;
  status: string;
  statusLabel: string;
  updatedAt: string;
  version: number;
  reasons: WorkReason[];
  link: string;
  /** «به من بسپار»: the «مسئول» field (or $owner) it fills; null when there is nothing for the person to take. */
  assign: { field: string; label: string } | null;
}

export interface WorkAnswer {
  tab: WorkTab;
  page: number;
  pageSize: number;
  total: number;
  counts: Record<WorkTab, number>;
  items: WorkItem[];
}

export interface AssignAnswer {
  id: string;
  readable: boolean;
  version?: number;
  field: string;
  label: string;
  changed: boolean;
}

export const isWorkTab = (v: string | null | undefined): v is WorkTab => WORK_TABS.some((t) => t.key === v);

export const myWorkKeys = {
  all: ["my-work"] as const,
  list: (tab: WorkTab, page: number, pageSize: number) => ["my-work", tab, page, pageSize] as const,
};

export const myWorkApi = {
  list: (tab: WorkTab, page: number, pageSize: number) => api.get<WorkAnswer>("/me/work", { tab, page, pageSize }),
  assign: (item: WorkItem) =>
    api.post<AssignAnswer>("/me/work/assign", { formId: item.formId, recordId: item.id, expectedVersion: item.version }),
};

/** Why the record is the person's, as tags. */
export function Reasons({ reasons }: { reasons: WorkReason[] }) {
  return (
    <Space size={4} wrap>
      {reasons.map((r) => <Tag key={r} color={REASON_COLORS[r]} style={{ marginInlineEnd: 0 }}>{REASON_LABELS[r]}</Tag>)}
    </Space>
  );
}

/** How the record is named: its title, else its number (left to right), else the form's name. */
export function RecordName({ item }: { item: WorkItem }) {
  if (item.title) return <>{item.title}</>;
  if (item.number) return <span className="ltr">{item.number}</span>;
  return <>{item.formTitle}</>;
}

/**
 * «به من بسپار»: puts the person into the record's first «مسئول» field they may change (or makes them its owner) with the
 * version they saw; the server decides again — a record changed meanwhile answers with its Persian message, or puts them
 * where its rules allow now, which is what the person is told (the answer's field, not the list's) — and the lists are
 * read again either way.
 */
export function AssignToMe({ item, size = "small" }: { item: WorkItem; size?: "small" | "middle" }) {
  const qc = useQueryClient();
  const [busy, setBusy] = useState(false);
  if (!item.assign) return null;
  const target = item.assign;
  const run = async () => {
    setBusy(true);
    try {
      const r = await myWorkApi.assign(item);
      if (!r.changed) message.info("این رکورد پیش از این به شما سپرده شده بود.");
      else message.success(r.field === "$owner" ? "مالک این رکورد شدید." : `در «${r.label}» گذاشته شدید.`);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
      await qc.invalidateQueries({ queryKey: myWorkKeys.all });
    }
  };
  return (
    <Tooltip title={target.field === "$owner" ? "مالک این رکورد می‌شوید" : `در «${target.label}» گذاشته می‌شوید`}>
      <Button size={size} icon={<UserAddOutlined />} loading={busy} onClick={(e) => { e.stopPropagation(); void run(); }}>
        به من بسپار
      </Button>
    </Tooltip>
  );
}
