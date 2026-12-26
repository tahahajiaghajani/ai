import { useCallback, useEffect, useState, type ReactNode } from "react";
import { Alert, Button, Card, Empty, Image, List, Popconfirm, Space, Spin, Tag, Tooltip, Upload, message } from "antd";
import { CommentOutlined, DeleteOutlined, InboxOutlined, LoadingOutlined, LockOutlined, PaperClipOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { recordFiles, type RecordView } from "../api";
import { collabApi, collabKeys, uploadFiles, type AttachmentItem, type CommentFile } from "./api";
import { fileSize, isPicture, pastedFiles, tooMany } from "./files";

// first-strong isolates: a Latin file name keeps its order inside Persian text
const FSI = String.fromCharCode(0x2068);
const PDI = String.fromCharCode(0x2069);

/** Says which files the server refused and why (the others went on): «name»: reason. */
export function sayRefused(refused: { name: string; reason: string }[]) {
  for (const r of refused) message.error(`«${FSI}${r.name}${PDI}»: ${r.reason}`);
}

/** A paste's target that takes text (a paste there is the box's own, not a file for the record). */
const textBox = (target: EventTarget | null) =>
  target instanceof Element && !!target.closest("input, textarea, [contenteditable]:not([contenteditable='false'])");

interface FileRow {
  key: string;
  blobId: string;
  name: string;
  detail: ReactNode;
  attachment?: AttachmentItem;
}

/**
 * The record's «پیوست‌ها» tab: the files of its file fields, the files attached to it and those of the comments the
 * person reads (a comment's file opens its comment; an internal comment's is marked). Someone who may attach
 * (permissions.attach: what a comment needs, or editing the record) drops or chooses files, or pastes a screenshot while
 * the tab is open (`active`) — not into a text box. A file of the record is removed by its attacher or by someone who
 * may edit the record (canRemove); a comment's goes only with its comment. The server checks every file again and
 * writes attaching and removing into the record's history and the audit (RecordStore.Attachments.cs).
 */
export function AttachmentsPanel({ formId, recordId, view, active, onComment }: {
  formId: string;
  recordId: string;
  view: RecordView;
  active: boolean;
  /** shows a comment in the activity tab */
  onComment: (commentId: string) => void;
}) {
  const qc = useQueryClient();
  const list = useQuery({ queryKey: collabKeys.attachments(recordId), queryFn: () => collabApi.attachments(formId, recordId) });
  const [busy, setBusy] = useState(0);
  const canAttach = !!view.permissions.attach && !view.record.deletedAt;

  const add = useCallback(async (files: File[]) => {
    if (!files.length) return;
    const many = tooMany(0, files.length);
    if (many) {
      message.error(many);
      return;
    }
    setBusy((n) => n + files.length);
    try {
      const { uploaded, refused } = await uploadFiles(files);
      sayRefused(refused);
      if (uploaded.length) {
        const r = await collabApi.attach(formId, recordId, uploaded.map((u) => u.id));
        message.success(r.attached ? `${faNum(r.attached)} فایل پیوست شد.` : "این فایل‌ها پیش‌تر پیوست شده‌اند.");
        qc.invalidateQueries({ queryKey: collabKeys.attachments(recordId) });
        qc.invalidateQueries({ queryKey: collabKeys.history(recordId) });
      }
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy((n) => n - files.length);
    }
  }, [formId, recordId, qc]);

  // a screenshot pasted while the tab is open
  useEffect(() => {
    if (!active || !canAttach) return;
    const onPaste = (e: ClipboardEvent) => {
      if (textBox(e.target)) return;
      const files = pastedFiles(e.clipboardData?.files);
      if (!files.length) return;
      e.preventDefault();
      void add(files);
    };
    document.addEventListener("paste", onPaste);
    return () => document.removeEventListener("paste", onPaste);
  }, [active, canAttach, add]);

  const remove = async (a: AttachmentItem) => {
    try {
      await collabApi.detach(formId, recordId, a.id);
      message.success("پیوست برداشته شد.");
    } catch (e) {
      message.error(errorMessage(e));
    }
    qc.invalidateQueries({ queryKey: collabKeys.attachments(recordId) });
    qc.invalidateQueries({ queryKey: collabKeys.history(recordId) });
  };

  const rows: FileRow[] = [
    ...(list.data ?? []).map((a): FileRow => ({
      key: `a:${a.id}`,
      blobId: a.blobId,
      name: a.name,
      attachment: a,
      detail: (
        <Space size={6} wrap className="muted">
          {a.commentId
            ? <a onClick={() => onComment(a.commentId!)}><CommentOutlined /> در نظر {a.addedByName ?? "—"}</a>
            : <span>{a.addedByName ?? "—"}</span>}
          {a.internal && <Tag icon={<LockOutlined />} color="gold" style={{ marginInlineEnd: 0 }}>داخلی</Tag>}
          <Tooltip title={formatJalali(a.addedAt, true)}><span>{relativeTime(a.addedAt)}</span></Tooltip>
          <span>{fileSize(a.size)}</span>
        </Space>
      ),
    })),
    ...recordFiles(view.schema, view.record.data).map((f, i): FileRow => ({
      key: `f:${i}:${f.id}`,
      blobId: f.id,
      name: f.name,
      detail: <span className="muted">{f.field}{f.size ? ` · ${fileSize(f.size)}` : ""}</span>,
    })),
  ];

  return (
    <Card>
      {canAttach && (
        <div style={{ marginBottom: 16 }}>
          <Upload.Dragger multiple showUploadList={false}
            beforeUpload={(file, batch) => {
              // one request for the whole batch (the first file of it brings all), nothing in the Upload's own list
              if (file === batch[0]) void add([...batch]);
              return Upload.LIST_IGNORE;
            }}>
            <p className="ant-upload-drag-icon">{busy ? <LoadingOutlined /> : <InboxOutlined />}</p>
            <p className="ant-upload-text">{busy ? `در حال پیوست ${faNum(busy)} فایل…` : "فایل‌ها را اینجا رها کنید یا برای انتخاب کلیک کنید"}</p>
            <p className="ant-upload-hint">تصویر کپی‌شده را هم می‌توانید در همین زبانه بچسبانید (Ctrl+V).</p>
          </Upload.Dragger>
        </div>
      )}
      {list.error && <Alert type="error" showIcon style={{ marginBottom: 12 }} title={errorMessage(list.error)} />}
      {list.isLoading ? <Spin /> : rows.length === 0 ? (
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="پیوستی ندارد" />
      ) : (
        <List
          dataSource={rows}
          rowKey="key"
          renderItem={(r) => (
            <List.Item actions={[
              <a key="d" href={api.fileUrl(r.blobId, true)}>دریافت</a>,
              ...(r.attachment?.canRemove ? [
                <Popconfirm key="r" title="پیوست برداشته شود؟" okText="برداشتن" cancelText="انصراف" onConfirm={() => remove(r.attachment!)}>
                  <Button size="small" type="text" danger icon={<DeleteOutlined />} aria-label="برداشتن پیوست" />
                </Popconfirm>,
              ] : []),
            ]}>
              <List.Item.Meta avatar={<PaperClipOutlined />} description={r.detail}
                title={<a href={api.fileUrl(r.blobId)} target="_blank" rel="noreferrer"><bdi>{r.name}</bdi></a>} />
            </List.Item>
          )}
        />
      )}
    </Card>
  );
}

/** The files a comment carries: pictures as thumbnails (opened large on click), the others as links with their size. */
export function CommentFiles({ files }: { files: CommentFile[] }) {
  if (!files.length) return null;
  const pictures = files.filter((f) => isPicture(f.contentType));
  const others = files.filter((f) => !isPicture(f.contentType));
  return (
    <div style={{ marginTop: 6 }}>
      {pictures.length > 0 && (
        <Image.PreviewGroup>
          <Space size={6} wrap>
            {pictures.map((f) => (
              <Image key={f.id} src={api.fileUrl(f.blobId)} alt={f.name} title={f.name} width={96} height={72} style={{ objectFit: "cover" }} />
            ))}
          </Space>
        </Image.PreviewGroup>
      )}
      {others.length > 0 && (
        <Space size={[12, 2]} wrap style={{ display: "flex", marginTop: pictures.length ? 4 : 0 }}>
          {others.map((f) => (
            <a key={f.id} href={api.fileUrl(f.blobId)} target="_blank" rel="noreferrer">
              <PaperClipOutlined /> <bdi>{f.name}</bdi> <span className="muted" style={{ fontSize: 12 }}>({fileSize(f.size)})</span>
            </a>
          ))}
        </Space>
      )}
    </div>
  );
}
