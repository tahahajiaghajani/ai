import { useEffect, useRef, useState, type DragEvent, type ReactNode } from "react";
import { Button, Mentions, Segmented, Space, Tag, Tooltip, Typography, Upload, message } from "antd";
import { LoadingOutlined, LockOutlined, PaperClipOutlined, SendOutlined, TeamOutlined } from "@ant-design/icons";
import { ApiError, errorMessage, type UploadedFile } from "@/app/api";
import { faNum } from "@/lib/persian";
import { collabApi, uploadFiles, type GroupSuggestion, type MentionSuggestion } from "./api";
import { sayRefused } from "./AttachmentsPanel";
import { filesPastedInText, fileSize, tooMany } from "./files";
import { parseGroupMentions, type MentionGroup } from "./mentions";

type Option = { key: string; value: string; label: ReactNode; group?: GroupSuggestion };

/** A refusal's message: the one of its field (a mention of someone who may not read the comment), else its title. */
const refusal = (e: unknown) => {
  if (e instanceof ApiError && e.errors) for (const list of Object.values(e.errors)) if (list?.[0]) return list[0];
  return errorMessage(e);
};

/**
 * The comment box of the record page, also for changing a comment (`edit`). «@» suggests people who can read the
 * comment (by name or username) and groups and units (inserted as @«name»: their members who may read it are notified);
 * the server checks every name again and refuses the comment when one cannot be named. People who read the record
 * through its permissions (`internalAllowed`) choose whether a new comment is public or internal — an internal one is
 * never shown to someone who only submitted the record. The text may use a little markdown (bold, italics, code,
 * lists, links), shown by Markdown.tsx. A new comment carries files — chosen with the paperclip, pasted into the box (a
 * screenshot; not the picture Excel or Word copy along with text, whose text is pasted: filesPastedInText) or dropped
 * on it —, uploaded at once and sent with it (a comment of files alone needs no text); its files go with it, and the
 * server checks each again.
 */
export function CommentComposer({ formId, recordId, onSent, internalAllowed = false, edit, onCancel }: {
  formId: string;
  recordId: string;
  onSent: (commentId: string) => void;
  internalAllowed?: boolean;
  /** changing this comment: its text, whether it is internal, the groups it names and how many files it carries (with
   * files its text may be emptied) */
  edit?: { commentId: string; body: string; internal: boolean; groups?: MentionGroup[]; files?: number };
  onCancel?: () => void;
}) {
  const [body, setBody] = useState(edit?.body ?? "");
  const [internal, setInternal] = useState(edit?.internal ?? false);
  const [options, setOptions] = useState<Option[]>([]);
  // the groups and units picked from the suggestions, by the name inserted (two units may share a name)
  const [picks, setPicks] = useState<Record<string, MentionGroup>>(() => Object.fromEntries((edit?.groups ?? []).map((g) => [g.name, g])));
  const [searching, setSearching] = useState(false);
  const [searchError, setSearchError] = useState<string>();
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string>();
  // a new comment's files: uploaded, and still uploading
  const [files, setFiles] = useState<UploadedFile[]>([]);
  const [uploading, setUploading] = useState(0);
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const latest = useRef(0);
  useEffect(() => () => clearTimeout(timer.current), []);

  const addFiles = async (list: File[]) => {
    if (edit || !list.length) return;
    const many = tooMany(files.length + uploading, list.length);
    if (many) {
      message.error(many);
      return;
    }
    setUploading((n) => n + list.length);
    try {
      const { uploaded, refused } = await uploadFiles(list);
      sayRefused(refused);
      setFiles((cur) => [...cur, ...uploaded]);
    } finally {
      setUploading((n) => n - list.length);
    }
  };

  const search = (text: string) => {
    clearTimeout(timer.current);
    const n = ++latest.current;
    setSearching(true);
    timer.current = setTimeout(async () => {
      // people and groups side by side; groups only for people who may browse colleagues (the server says so)
      const [people, groups] = await Promise.allSettled([
        collabApi.mentions(formId, recordId, text, internal),
        collabApi.mentionGroups(formId, recordId, text),
      ]);
      if (n !== latest.current) return;
      const list: Option[] = [];
      if (people.status === "fulfilled") list.push(...people.value.map(personOption));
      if (groups.status === "fulfilled") list.push(...groups.value.map(groupOption));
      setOptions(list);
      // e.g. no permission to search colleagues: a full username can still be typed
      setSearchError(people.status === "rejected" ? errorMessage(people.reason) : undefined);
      setSearching(false);
    }, 250);
  };

  // text, or files: the comment's own (a new one) or those it already carries (an edit)
  const withFiles = edit ? (edit.files ?? 0) > 0 : files.length > 0;
  const ready = (!!body.trim() || withFiles) && uploading === 0;

  const send = async () => {
    const text = body.trim();
    if (!ready || sending) return;
    setSending(true);
    setError(undefined);
    const named = new Set(parseGroupMentions(text).map((t) => t.name));
    const mentions = Object.values(picks).filter((g) => named.has(g.name)).map((g) => ({ type: g.type, id: g.id }));
    try {
      if (edit) {
        await collabApi.editComment(formId, recordId, edit.commentId, { body: text, mentions });
        onSent(edit.commentId);
      } else {
        const r = await collabApi.addComment(formId, recordId, { body: text, internal, mentions, attachments: files.map((f) => f.id) });
        setBody("");
        setPicks({});
        setFiles([]);
        onSent(r.id);
      }
    } catch (e) {
      const msg = refusal(e);
      setError(msg);
      message.error(msg);
    } finally {
      setSending(false);
    }
  };

  const placeholder = edit
    ? "متن تازهٔ نظر"
    : internal
      ? "نظر داخلی: فقط کسانی که این رکورد را با دسترسی خود می‌بینند آن را می‌خوانند"
      : "نظر خود را بنویسید؛ با @ همکار، گروه یا واحدی را که به این رکورد دسترسی دارد نام ببرید";

  // files dropped on the box (a new comment)
  const drop = edit ? {} : {
    onDragOver: (e: DragEvent) => { if (e.dataTransfer.types.includes("Files")) e.preventDefault(); },
    onDrop: (e: DragEvent) => {
      const list = Array.from(e.dataTransfer.files);
      if (!list.length) return;
      e.preventDefault();
      void addFiles(list);
    },
  };

  return (
    <div {...drop}>
      {internalAllowed && !edit && (
        <Segmented
          size="small"
          style={{ marginBottom: 6 }}
          value={internal ? "internal" : "public"}
          onChange={(v) => { setInternal(v === "internal"); setOptions([]); }}
          options={[
            { value: "public", label: "عمومی" },
            { value: "internal", label: <span><LockOutlined /> داخلی</span> },
          ]}
        />
      )}
      <Mentions
        value={body}
        onChange={(v) => { setBody(v); setError(undefined); }}
        onSearch={search}
        onSelect={(option) => {
          const g = (option as Option).group;
          if (g) setPicks((p) => ({ ...p, [g.name]: { type: g.type, id: g.id, name: g.name } }));
        }}
        filterOption={false}
        loading={searching}
        options={options}
        notFoundContent={searching ? "در حال جستجو…" : searchError ?? "همکار یا گروهی با دسترسی به این رکورد پیدا نشد"}
        placeholder={placeholder}
        autoSize={{ minRows: 2, maxRows: 8 }}
        maxLength={4000}
        status={error ? "error" : undefined}
        onKeyDown={(e) => {
          if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) { e.preventDefault(); void send(); }
          if (e.key === "Escape" && edit) onCancel?.();
        }}
        onPaste={edit ? undefined : (e) => {
          // a screenshot or copied files: attached, not pasted as text; text copied with a picture of it (cells from
          // Excel, a paragraph from Word) is pasted as text, without the picture
          const list = filesPastedInText(e.clipboardData);
          if (!list.length) return;
          e.preventDefault();
          void addFiles(list);
        }}
      />
      {error && <Typography.Text type="danger" style={{ fontSize: 12 }}>{error}</Typography.Text>}
      {(files.length > 0 || uploading > 0) && (
        <Space size={[4, 4]} wrap style={{ display: "flex", marginTop: 6 }}>
          {files.map((f) => (
            <Tag key={f.id} icon={<PaperClipOutlined />} closable
              onClose={() => setFiles((cur) => cur.filter((x) => x.id !== f.id))} style={{ marginInlineEnd: 0 }}>
              <bdi>{f.name}</bdi> <span className="muted">({fileSize(f.size)})</span>
            </Tag>
          ))}
          {uploading > 0 && <Tag icon={<LoadingOutlined />} style={{ marginInlineEnd: 0 }}>در حال بارگذاری {faNum(uploading)} فایل…</Tag>}
        </Space>
      )}
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", marginTop: 8, gap: 8, flexWrap: "wrap" }}>
        <Typography.Text type="secondary" style={{ fontSize: 12 }}>
          نام‌بردگان اعلان می‌گیرند؛ <span dir="ltr">**پررنگ** *کج* `کد`</span> و «- » برای فهرست؛ Ctrl+Enter می‌فرستد.
        </Typography.Text>
        <Space>
          {!edit && (
            <Upload multiple showUploadList={false}
              beforeUpload={(file, batch) => {
                // the batch at once (the first file of it brings all), nothing in the Upload's own list
                if (file === batch[0]) void addFiles([...batch]);
                return Upload.LIST_IGNORE;
              }}>
              <Tooltip title="پیوست فایل (تصویر را می‌توانید در متن بچسبانید یا فایل را روی آن رها کنید)">
                <Button icon={<PaperClipOutlined />} aria-label="پیوست فایل" />
              </Tooltip>
            </Upload>
          )}
          {edit && <Button onClick={onCancel}>انصراف</Button>}
          <Button type="primary" icon={<SendOutlined />} disabled={!ready} loading={sending} onClick={send}>
            {edit ? "ذخیرهٔ ویرایش" : internal ? "ارسال نظر داخلی" : "ارسال نظر"}
          </Button>
        </Space>
      </div>
    </div>
  );
}

const personOption = (o: MentionSuggestion): Option => ({
  key: `user:${o.id}`,
  value: o.username,
  label: <Space size={6}><span>{o.name}</span><span className="ltr muted" style={{ fontSize: 12 }}>@{o.username}</span></Space>,
});

const groupOption = (g: GroupSuggestion): Option => ({
  key: `${g.type}:${g.id}`,
  value: `«${g.name}»`,
  group: g,
  label: (
    <Space size={6}>
      <TeamOutlined />
      <span>{g.name}</span>
      {g.detail && <span className="muted" style={{ fontSize: 12 }}>{g.detail}</span>}
      <Tag style={{ marginInlineEnd: 0 }}>{g.type === "group" ? "گروه" : "واحد"}</Tag>
    </Space>
  ),
});
