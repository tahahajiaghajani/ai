// A bulk operation as its page follows it: the progress while it runs (it can be cancelled before its next record), then
// the report — each record's result with the Persian reason of a failure; records the person can no longer read are
// not named. Also the list of the person's latest operations on the form.
import { useEffect, useRef, useState } from "react";
import { Link } from "react-router";
import { Alert, Button, Drawer, Modal, Popconfirm, Progress, Segmented, Space, Table, Tag, Tooltip, Typography, message } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { errorMessage } from "@/app/api";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import {
  actionText, bulkItems, cancelBulk, firstFilter, getBulk, isOpen, ITEM_COLOR, ITEM_TEXT, myBulks, outcomeText, percent, STATUS_COLOR, STATUS_TEXT,
  type BulkItem, type BulkItemStatus, type BulkOp,
} from "./bulk";

const PAGE = 20;

export function BulkProgress({ formId, bulkId, onClose }: { formId: string; bulkId: string; onClose: () => void }) {
  const qc = useQueryClient();
  const op = useQuery({
    queryKey: ["bulk", formId, bulkId],
    queryFn: () => getBulk(formId, bulkId),
    refetchInterval: (q) => (q.state.data && isOpen(q.state.data) ? 1000 : false),
  });
  const data = op.data;
  const finished = !!data && !isOpen(data);
  // once it ends, the lists and boards of the form show the records as they are now
  const ended = useRef(false);
  useEffect(() => {
    if (!finished || ended.current) return;
    ended.current = true;
    qc.invalidateQueries({ queryKey: ["records", formId] });
    qc.invalidateQueries({ queryKey: ["bulk-list", formId] });
  }, [finished, formId, qc]);

  const [filter, setFilter] = useState<BulkItemStatus | "all" | null>(null);
  const [page, setPage] = useState(1);
  const shown = filter ?? (data ? firstFilter(data) : "all");
  const items = useQuery({
    queryKey: ["bulk-items", formId, bulkId, shown, page],
    queryFn: () => bulkItems(formId, bulkId, shown, page, PAGE),
    enabled: finished,
    placeholderData: (prev) => prev,
  });

  const [cancelling, setCancelling] = useState(false);
  const cancel = async () => {
    setCancelling(true);
    try {
      qc.setQueryData(["bulk", formId, bulkId], await cancelBulk(formId, bulkId));
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setCancelling(false);
    }
  };

  const counts: { key: BulkItemStatus | "all"; label: string; n?: number }[] = data ? [
    { key: "failed", label: ITEM_TEXT.failed, n: data.failed },
    { key: "skipped", label: ITEM_TEXT.skipped, n: data.skipped },
    { key: "done", label: ITEM_TEXT.done, n: data.succeeded },
    { key: "unchanged", label: ITEM_TEXT.unchanged, n: data.unchanged },
    { key: "all", label: "همه", n: data.total },
  ] : [];

  return (
    <Modal open title="عملیات گروهی" onCancel={onClose} width={780} destroyOnHidden
      footer={
        <Space>
          {data && isOpen(data) && (
            <Popconfirm title="عملیات لغو شود؟ رکوردهایی که تا این لحظه تغییر کرده‌اند همان‌طور می‌مانند." okText="لغو عملیات" cancelText="ادامه"
              onConfirm={cancel} disabled={data.cancelRequested}>
              <Button danger loading={cancelling} disabled={data.cancelRequested}>{data.cancelRequested ? "در حال لغو…" : "لغو عملیات"}</Button>
            </Popconfirm>
          )}
          <Button type={finished ? "primary" : "default"} onClick={onClose}>{finished ? "بستن" : "بستن (ادامه در پس‌زمینه)"}</Button>
        </Space>
      }>
      {op.error && <Alert type="error" showIcon title={errorMessage(op.error)} />}
      {data && (
        <div className="rv-bulk">
          <Space wrap>
            <Typography.Text strong>{actionText(data)}</Typography.Text>
            <Tag color={STATUS_COLOR[data.status]}>{STATUS_TEXT[data.status]}</Tag>
          </Space>
          {data.comment && <Typography.Paragraph type="secondary" ellipsis={{ rows: 2 }} style={{ marginTop: 6 }}>«{data.comment}»</Typography.Paragraph>}
          <Progress percent={percent(data)} status={data.status === "failed" ? "exception" : isOpen(data) ? "active" : undefined}
            format={() => `${faNum(data.processed)} از ${faNum(data.total)}`} />
          {finished && <Typography.Paragraph style={{ marginBottom: 8 }}>{outcomeText(data)}</Typography.Paragraph>}
          {data.error && <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={data.error} />}
          {finished && (
            <>
              <Segmented value={shown} onChange={(v) => { setFilter(v as BulkItemStatus | "all"); setPage(1); }} style={{ marginBottom: 8 }}
                options={counts.map((c) => ({ value: c.key, label: `${c.label} (${faNum(c.n ?? 0)})` }))} />
              <Table<BulkItem>
                size="small"
                rowKey="seq"
                loading={items.isFetching}
                dataSource={items.data?.items ?? []}
                columns={[
                  { key: "seq", title: "ردیف", width: 64, render: (_, r) => faNum(r.seq) },
                  { key: "record", title: "رکورد", render: (_, r) => <RecordCell formId={formId} item={r} /> },
                  { key: "status", title: "نتیجه", width: 110, render: (_, r) => <Tag color={ITEM_COLOR[r.status]}>{ITEM_TEXT[r.status]}</Tag> },
                  { key: "message", title: "توضیح", render: (_, r) => r.message ?? "" },
                ]}
                pagination={{ current: page, pageSize: PAGE, total: items.data?.total ?? 0, onChange: setPage, showSizeChanger: false }}
                locale={{ emptyText: "رکوردی در این دسته نیست." }}
              />
            </>
          )}
        </div>
      )}
    </Modal>
  );
}

/** A record of the report: its number and title with a link when the person can read it now, nothing of it otherwise. */
function RecordCell({ formId, item }: { formId: string; item: BulkItem }) {
  if (!item.readable) return <Tooltip title="رکوردی که اکنون به آن دسترسی ندارید یا وجود ندارد"><span className="muted">—</span></Tooltip>;
  const name = <>{item.number && <bdi dir="ltr" className="num">{item.number}</bdi>}{item.number && item.title ? " — " : ""}{item.title ?? (item.number ? "" : "بی‌عنوان")}</>;
  if (item.deleted) return <Space size={4}><span>{name}</span><Tag color="red">حذف‌شده</Tag></Space>;
  return <Link to={`/forms/${formId}/records/${item.recordId}`}>{name}</Link>;
}

/** The person's latest operations on the form; one opens its progress or report. */
export function BulkHistory({ formId, open, onClose, onOpen }: { formId: string; open: boolean; onClose: () => void; onOpen: (id: string) => void }) {
  const list = useQuery({
    queryKey: ["bulk-list", formId],
    queryFn: () => myBulks(formId),
    enabled: open,
    refetchInterval: (q) => (open && q.state.data?.some(isOpen) ? 3000 : false),
  });
  return (
    <Drawer title="عملیات‌های گروهی من" open={open} onClose={onClose} size="large">
      {list.error && <Alert type="error" showIcon title={errorMessage(list.error)} />}
      <Table<BulkOp>
        size="small"
        rowKey="id"
        loading={list.isFetching && !list.data}
        dataSource={list.data ?? []}
        pagination={false}
        onRow={(op) => ({ style: { cursor: "pointer" }, onClick: () => onOpen(op.id) })}
        columns={[
          { key: "at", title: "زمان", width: 130, render: (_, op) => formatJalali(op.createdAt, true) },
          { key: "what", title: "عملیات", render: (_, op) => actionText(op) },
          { key: "status", title: "وضعیت", width: 110, render: (_, op) => <Tag color={STATUS_COLOR[op.status]}>{STATUS_TEXT[op.status]}</Tag> },
          { key: "outcome", title: "نتیجه", render: (_, op) => (isOpen(op) ? `${faNum(op.processed)} از ${faNum(op.total)}` : outcomeText(op)) },
        ]}
        locale={{ emptyText: "عملیات گروهی‌ای روی این فهرست انجام نداده‌اید." }}
      />
    </Drawer>
  );
}
