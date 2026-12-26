// The process designer: bpmn-js modeler, the RTL properties panel, lint before publish, AI draft generation.
import { useEffect, useRef, useState } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Alert, Badge, Button, Dropdown, Input, List, Modal, Space, Spin, Tag, Typography, Upload, message } from "antd";
import { CheckCircleOutlined, CloudUploadOutlined, DownloadOutlined, ExperimentOutlined, MoreOutlined, RedoOutlined, SaveOutlined, UndoOutlined, UploadOutlined } from "@ant-design/icons";
import { api, ApiError, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import { faNum } from "@/lib/persian";
import { BpmnModelerView, type ModelerHandle } from "../bpmn/bpmn";
import { processApi, type LintIssue } from "../api";
import { INSTANCE_ROW_FIELDS } from "../ProcessesPage";
import { useUnsavedChanges } from "../shared";
import { PropertiesPanel } from "./PropertiesPanel";
import { FieldStateMatrix } from "./FieldStateMatrix";
import { flushPendingEdits } from "./editors";

export function IssueList({ issues, onSelect }: { issues: LintIssue[]; onSelect?: (id: string) => void }) {
  if (issues.length === 0) return <Alert type="success" showIcon title="ایرادی پیدا نشد." />;
  return (
    <List
      size="small"
      dataSource={issues}
      renderItem={(i) => (
        <List.Item style={{ cursor: i.elementId ? "pointer" : undefined }} onClick={() => i.elementId && onSelect?.(i.elementId)}>
          <Space>
            <Tag color={i.severity === "error" ? "red" : "gold"}>{i.severity === "error" ? "خطا" : "هشدار"}</Tag>
            <span>{i.message}</span>
          </Space>
        </List.Item>
      )}
    />
  );
}

/** Canvas markers of the lint result: one per element, the worst severity (an error with warnings stays red). */
export function lintMarkers(issues: LintIssue[]): Record<"raval-lint-error" | "raval-lint-warning", string[]> {
  const errors = new Set(issues.filter((i) => i.severity === "error" && i.elementId).map((i) => i.elementId!));
  const warnings = new Set(issues.filter((i) => i.severity === "warning" && i.elementId && !errors.has(i.elementId)).map((i) => i.elementId!));
  return { "raval-lint-error": [...errors], "raval-lint-warning": [...warnings] };
}

export function DesignerPage() {
  const { id } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  // always the server's draft on opening: a page seen moments ago (or the simple designer) may have cached an older one
  const proc = useQuery({ queryKey: ["process", id], queryFn: () => processApi.get(id!), refetchOnMount: "always" });
  const canvas = useRef<ModelerHandle>(null);
  const [xml, setXml] = useState<string>("");
  const [selected, setSelected] = useState<any>(null);
  const [dirty, setDirty] = useState(false);
  const [issues, setIssues] = useState<LintIssue[] | null>(null);
  const [drafted, setDrafted] = useState<ProcessDraft | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [matrix, setMatrix] = useState<{ open: boolean; key?: string }>({ open: false });
  const [publishOpen, setPublishOpen] = useState(false);
  const [note, setNote] = useState("");
  const [search] = useSearchParams();
  const [aiOpen, setAiOpen] = useState(search.get("ai") === "1");
  const [perm, setPerm] = useState(false);
  const [modeler, setModeler] = useState<any>(null);
  useUnsavedChanges(dirty);

  // the canvas loads the draft once, after that fetch: importing the cached copy first would show (and publish) a stale diagram
  useEffect(() => {
    if (proc.data?.draftXml && !xml && !proc.isFetching) setXml(proc.data.draftXml);
  }, [proc.data, proc.isFetching, xml]);
  useEffect(() => {
    const t = setTimeout(() => setModeler(canvas.current?.modeler() ?? null), 0);
    return () => clearTimeout(t);
  }, [xml]);
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      // e.code: the same key on the Persian layout (where e.key is «س»)
      if ((e.ctrlKey || e.metaKey) && (e.code === "KeyS" || e.key.toLowerCase() === "s")) { e.preventDefault(); save(); }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  });

  // edits made on the canvas so far: «ذخیره نشده» clears only if nothing changed while a save was on its way
  const edits = useRef(0);
  /** The diagram as it stands, with the text still being typed in a field committed first (Ctrl+S keeps the focus there). */
  const snapshot = async () => {
    flushPendingEdits();
    return { xml: await canvas.current!.saveXml(), edits: edits.current };
  };

  const mark = (list: LintIssue[]) => canvas.current?.mark(lintMarkers(list));

  const save = async () => {
    if (!canvas.current || !xml) return;
    setBusy("save");
    try {
      const s = await snapshot();
      const r = await api.put<{ issues: LintIssue[]; canPublish: boolean }>(`/processes/${id}/draft`, { xml: s.xml });
      setIssues(r.issues);
      mark(r.issues);
      if (edits.current === s.edits) setDirty(false);
      message.success("پیش‌نویس ذخیره شد.");
      qc.invalidateQueries({ queryKey: ["process", id] });
    } catch (e) {
      // a credential typed into a task: the draft is not stored, the tasks that hold one are marked
      if (e instanceof ApiError && e.code === "inline_secret" && e.extra?.issues) {
        setIssues(e.extra.issues);
        mark(e.extra.issues);
      }
      message.error(errorMessage(e));
    } finally {
      setBusy(null);
    }
  };

  const lint = async () => {
    if (!canvas.current || !xml) return;
    setBusy("lint");
    try {
      const r = await api.post<{ issues: LintIssue[] }>(`/processes/${id}/lint`, { xml: (await snapshot()).xml });
      setIssues(r.issues);
      mark(r.issues);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(null);
    }
  };

  const publish = async () => {
    if (!canvas.current || !xml) return;
    setBusy("publish");
    try {
      const s = await snapshot();
      const r = await api.post<{ version: number; warnings: LintIssue[] }>(`/processes/${id}/publish`, { xml: s.xml, note: note || undefined });
      setIssues(r.warnings);
      mark(r.warnings);
      if (edits.current === s.edits) setDirty(false);
      setPublishOpen(false);
      setNote("");
      message.success(`نسخهٔ ${faNum(r.version)} منتشر شد.`);
      qc.invalidateQueries({ queryKey: ["process", id] });
      qc.invalidateQueries({ queryKey: ["processes"] });
    } catch (e) {
      if (e instanceof ApiError && (e.code === "lint" || e.code === "inline_secret") && e.extra?.issues) {
        setIssues(e.extra.issues);
        mark(e.extra.issues);
        setPublishOpen(false);
      }
      message.error(errorMessage(e));
    } finally {
      setBusy(null);
    }
  };

  const download = async () => {
    if (!canvas.current || !xml) return;
    const blob = new Blob([(await snapshot()).xml], { type: "application/xml" });
    const a = document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = `${proc.data?.key ?? "process"}.bpmn`;
    a.click();
    URL.revokeObjectURL(a.href);
  };

  if (proc.isLoading) return <div className="page"><Spin /></div>;
  if (proc.error || !proc.data) return <div className="page"><Alert type="error" title={errorMessage(proc.error)} /></div>;
  const p = proc.data;
  if (!p.permissions.includes("design_process")) return <div className="page"><Alert type="warning" title="طراحی این فرایند در اختیار شما نیست." /></div>;
  const errors = issues?.filter((i) => i.severity === "error").length ?? 0;

  return (
    <div className="page">
      <PageHeader
        title={<>طراحی «{p.name}» {dirty && <Tag color="orange">ذخیره نشده</Tag>}</>}
        subtitle={<>نسخهٔ منتشرشده: {p.currentVersion ? faNum(p.currentVersion) : "—"} · <span className="ltr">{p.key}</span></>}
        actions={
          <>
            <Button icon={<UndoOutlined />} onClick={() => modeler?.get("commandStack").undo()} title="واگرد" />
            <Button icon={<RedoOutlined />} onClick={() => modeler?.get("commandStack").redo()} title="ازنو" />
            <Button icon={<SaveOutlined />} loading={busy === "save"} onClick={save}>ذخیره</Button>
            <Badge count={errors} size="small">
              <Button icon={<CheckCircleOutlined />} loading={busy === "lint"} onClick={lint}>بررسی</Button>
            </Badge>
            <Button type="primary" icon={<CloudUploadOutlined />} onClick={() => setPublishOpen(true)}>انتشار</Button>
            {p.permissions.includes("manage_permissions") && <PermissionsButton item="process" onClick={() => setPerm(true)} />}
            <Dropdown
              menu={{
                items: [
                  { key: "ai", icon: <ExperimentOutlined />, label: "ساخت پیش‌نویس از شرح فارسی", onClick: () => setAiOpen(true) },
                  { key: "simple", label: "طراح ساده (زنجیرهٔ تأیید)", onClick: () => nav(`/processes/${id}/simple`) },
                  { key: "download", icon: <DownloadOutlined />, label: "دریافت فایل BPMN", onClick: download },
                  {
                    key: "upload", icon: <UploadOutlined />, label: (
                      <Upload accept=".bpmn,.xml" showUploadList={false} beforeUpload={(f) => { f.text().then((t) => { setXml(t); setDirty(true); }); return false; }}>
                        بارگذاری فایل BPMN
                      </Upload>
                    ),
                  },
                  { key: "page", label: "صفحهٔ فرایند", onClick: () => nav(`/processes/${id}`) },
                ],
              }}
            >
              <Button icon={<MoreOutlined />} />
            </Dropdown>
          </>
        }
      />
      <div className="raval-designer">
        <BpmnModelerView ref={canvas} xml={xml} onSelect={setSelected} onChange={() => { edits.current++; setDirty(true); }} onError={(m) => message.error(m)} />
        <div className="raval-props">
          {modeler && <PropertiesPanel modeler={modeler} element={selected} workspaceId={p?.workspaceId} onOpenMatrix={(key) => setMatrix({ open: true, key })} />}
          {drafted && (drafted.notes.length > 0 || drafted.similar.length > 0) && <DraftNotes draft={drafted} self={p.id} onClose={() => setDrafted(null)} />}
          {issues && (
            <>
              <Typography.Title level={5} style={{ marginTop: 16 }}>نتیجهٔ بررسی</Typography.Title>
              <IssueList issues={issues} onSelect={(eid) => canvas.current?.select(eid)} />
            </>
          )}
        </div>
      </div>
      <FieldStateMatrix modeler={modeler} open={matrix.open} initialKey={matrix.key} onClose={() => setMatrix({ open: false })} />
      <Modal title="انتشار نسخهٔ تازه" open={publishOpen} onCancel={() => setPublishOpen(false)} onOk={publish} confirmLoading={busy === "publish"} okText="انتشار" cancelText="انصراف">
        <Typography.Paragraph>
          نمودار پیش از انتشار بررسی می‌شود؛ با وجود خطا منتشر نمی‌شود. پرونده‌های در جریان روی نسخهٔ خودشان می‌مانند.
        </Typography.Paragraph>
        <Input.TextArea rows={3} placeholder="شرح تغییرات این نسخه" value={note} onChange={(e) => setNote(e.target.value)} />
      </Modal>
      <AiDraftModal open={aiOpen} workspaceId={p.workspaceId} processId={p.id} onClose={() => setAiOpen(false)}
        onDraft={(d) => { setXml(d.xml); setDirty(true); setIssues(d.issues); setDrafted(d); setAiOpen(false); }} />
      {perm && <PermissionsPanel securableId={p.securableId} open onClose={() => setPerm(false)} title={`دسترسی‌های «${p.name}»`} rowFields={INSTANCE_ROW_FIELDS} />}
    </div>
  );
}

/** The process agent's draft (`POST /api/processes/ai/generate`, docs/spec/COMPOSER.md §9). */
export interface ProcessDraft {
  xml: string;
  issues: LintIssue[];
  /** A model's answer is in it (else the rules read the whole description). */
  ai: boolean;
  /** What was decided or left open: whom the directory does not settle, the information no form holds yet … */
  notes: string[];
  name: string;
  variables: { key: string; label: string; type: string }[];
  similar: { id: string; key: string; name: string }[];
}

/** What the draft leaves to the person, beside the diagram until they close it. */
function DraftNotes({ draft, self, onClose }: { draft: ProcessDraft; self: string; onClose: () => void }) {
  const similar = draft.similar.filter((x) => x.id !== self);
  return (
    <Alert type="info" showIcon closable={{ onClose }} style={{ marginTop: 16 }} title="پیش‌نویس از شرح شما"
      description={
        <>
          <ul style={{ margin: 0, paddingInlineStart: 18 }}>{draft.notes.map((n) => <li key={n}>{n}</li>)}</ul>
          {similar.length > 0 && (
            <div style={{ marginTop: 6 }}>
              فرایندهای مشابه: {similar.map((x, i) => <span key={x.id}>{i > 0 && "، "}<a href={`/processes/${x.id}`} target="_blank" rel="noreferrer">{x.name}</a></span>)}
            </div>
          )}
        </>
      } />
  );
}

/** «ساخت پیش‌نویس از شرح فارسی»: the result opens in the designer and is never published automatically. The draft is of the process being
 * designed (`processId`: the server asks for the right to design it, and does not name it as one like itself), else of one made in the workspace.
 * «انصراف» while it is made cancels the request (so the window has no confirmLoading, which would ignore it): the server stops and waits no
 * more for a model, and no draft replaces the diagram later. */
export function AiDraftModal({ open, workspaceId, processId, onClose, onDraft }: { open: boolean; workspaceId?: string; processId?: string; onClose: () => void; onDraft: (draft: ProcessDraft) => void }) {
  const [text, setText] = useState("");
  const [busy, setBusy] = useState(false);
  const asking = useRef<AbortController | null>(null);
  useEffect(() => () => asking.current?.abort(), []);
  const stop = () => {
    asking.current?.abort();
    asking.current = null;
  };
  const generate = async () => {
    stop();
    const ask = new AbortController();
    asking.current = ask;
    setBusy(true);
    try {
      const draft = await api.post<ProcessDraft>("/processes/ai/generate", { description: text, workspaceId, processId }, undefined, ask.signal);
      if (ask.signal.aborted) return;
      onDraft(draft);
      setText("");
    } catch (e) {
      if (!ask.signal.aborted) message.error(errorMessage(e));
    } finally {
      if (asking.current === ask) asking.current = null;
      setBusy(false);
    }
  };
  return (
    <Modal title="ساخت پیش‌نویس فرایند از شرح فارسی" open={open} onCancel={() => { stop(); onClose(); }} onOk={generate} okText="ساخت پیش‌نویس" cancelText="انصراف"
      okButtonProps={{ disabled: text.trim().length < 10, loading: busy }} destroyOnHidden width={640}>
      <Alert type="info" showIcon style={{ marginBottom: 12 }}
        title="پیش‌نویس جای نمودار فعلی را در طراح می‌گیرد؛ تا «ذخیره» نزنید چیزی ذخیره نمی‌شود و هرگز خودکار منتشر نمی‌شود." />
      <Input.TextArea rows={8} value={text} onChange={(e) => setText(e.target.value)}
        placeholder="مثال: مشتری درخواست تسهیلات ثبت می‌کند. کارشناس اعتبارات مدارک را بررسی می‌کند. اگر مبلغ بیش از ۵ میلیارد ریال باشد رئیس شعبه تأیید می‌کند، سپس کمیتهٔ اعتباری تصمیم می‌گیرد." />
    </Modal>
  );
}
