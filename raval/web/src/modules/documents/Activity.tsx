// A document's activity («فعالیت»): who read it, took its file, changed it or its permissions, or had the AI answer from it,
// newest first — for holders of «مشاهدهٔ ممیزی مورد» on the document and the audit log's readers (GET /documents/{id}/activity).
import { useState } from "react";
import { Alert, Table, Typography } from "antd";
import { useQuery } from "@tanstack/react-query";
import { api, errorMessage, type Paged } from "@/app/api";
import { formatJalali } from "@/lib/jalali";
import { label } from "./LibraryPage";
import type { ActivityRow } from "./types";

const ACTIONS: Record<string, string> = {
  "documents.uploaded": "بارگذاری",
  "documents.version_added": "نسخهٔ تازه",
  "documents.version_restored": "بازگرداندن نسخه",
  "documents.version_deleted": "حذف نسخه",
  "documents.checked_out": "قفل برای ویرایش",
  "documents.checked_in": "ثبت و باز کردن قفل",
  "documents.checkout_discarded": "لغو قفل",
  "documents.submitted": "ارسال برای تأیید",
  "documents.published": "انتشار",
  "documents.approved": "تأیید",
  "documents.rejected": "رد",
  "documents.updated": "ویرایش مشخصات",
  "documents.moved": "جابه‌جایی",
  "documents.deleted": "انتقال به سطل بازیافت",
  "documents.restored": "بازگرداندن از سطل بازیافت",
  "documents.emptied": "انتقال به سطل بازیافت فضای کاری",
  "documents.unemptied": "بازگرداندن به سطل بازیافت کتابخانه",
  "documents.securable": "دسترسی اختصاصی",
  "documents.reindexed": "نمایه‌سازی دوباره",
  "documents.previewed": "نمایش فایل",
  "documents.downloaded": "دریافت فایل",
  "documents.viewed": "خواندن متن",
  "documents.ai_used": "پاسخ هوش مصنوعی از این سند",
  "documents.summary_requested": "درخواست خلاصه",
  "permissions.granted": "دادن دسترسی",
  "permissions.revoked": "گرفتن دسترسی",
  "permissions.inheritance_broken": "قطع وراثت دسترسی",
  "permissions.inheritance_restored": "بازگرداندن وراثت دسترسی",
};

/** The Persian name of an activity (the code itself for one this page does not know). */
export const activityName = (action: string) => ACTIONS[action] ?? action;

const PAGE = 50;

export function ActivityTab({ documentId }: { documentId: string }) {
  const [page, setPage] = useState(1);
  const list = useQuery({
    queryKey: ["doc-activity", documentId, page],
    queryFn: () => api.get<Paged<ActivityRow>>(`/documents/${documentId}/activity`, { page, pageSize: PAGE }),
  });
  if (list.error) return <Alert type="error" title={errorMessage(list.error)} />;
  return (
    <Table<ActivityRow> size="small" rowKey="id" loading={list.isLoading} dataSource={list.data?.items ?? []}
      locale={{ emptyText: "فعالیتی ثبت نشده است" }}
      pagination={{ current: page, pageSize: PAGE, total: list.data?.total ?? 0, onChange: setPage, showSizeChanger: false, hideOnSinglePage: true }}
      columns={[
        { title: "زمان", dataIndex: "at", width: 170, render: (v: string) => formatJalali(v, true) },
        { title: "کاربر", dataIndex: "actorName", render: (v?: string | null) => v ?? "سامانه" },
        { title: "رویداد", dataIndex: "action", render: (v: string) => activityName(v) },
        { title: "نسخه", dataIndex: "version", width: 80, render: (v?: string | null) => (v ? label(v) : "—") },
        {
          title: "توضیح", key: "note",
          render: (_: unknown, r) => r.changed?.length ? `${r.changed.join("، ")}` : r.comment ? <Typography.Text type="secondary">{r.comment}</Typography.Text> : null,
        },
      ]} />
  );
}
