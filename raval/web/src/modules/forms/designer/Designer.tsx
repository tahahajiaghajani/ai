import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useBlocker, useNavigate, useParams } from "react-router";
import {
  DndContext, DragOverlay, PointerSensor, closestCenter, pointerWithin, useSensor, useSensors,
  type CollisionDetection, type DragEndEvent, type DragStartEvent,
} from "@dnd-kit/core";
import {
  Alert, Badge, Button, Card, Checkbox, Col, Drawer, Dropdown, Empty, Input, InputNumber, List, Modal, Radio, Row, Space, Spin, Table, Tabs, Tag, Typography, message, theme,
} from "antd";
import {
  BranchesOutlined, CloudUploadOutlined, EyeOutlined, HistoryOutlined, LockOutlined, MoreOutlined, RobotOutlined, SaveOutlined, SettingOutlined, TableOutlined,
  WarningOutlined,
} from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, ApiError, errorMessage } from "@/app/api";
import { useSaveShortcut } from "@/app/shortcuts";
import { PageHeader } from "@/components/PageHeader";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import { FormRenderer, validateForm, type FormErrors } from "@/components/forms/FormRenderer";
import { useFormContext } from "@/components/forms/context";
import { flattenFields, type Component, type ContainerType, type FieldType, type FormSchema, type FormSettings } from "@/components/forms/schema";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { can, conditionFields, useFormDetail, useFormFields, type LintIssue } from "../api";
import { GeneratedNotes, SOURCE_LABEL, type GeneratedForm } from "../generated";
import { PrintTemplates } from "../print/PrintTemplates";
import { checkWorkflow, renameField, syncWorkflow } from "../workflow/model";
import { WorkflowEditor } from "../workflow/WorkflowEditor";
import { CanvasList, Palette, typeLabel } from "./Canvas";
import { quickLint } from "./lint";
import { Properties } from "./Properties";
import { ChecksEditor, InquiriesEditor } from "./RulesEditors";
import { allKeys, appendAll, duplicate, findComponent, getList, innerLists, insert, isInside, locate, move, newComponent, remove, update } from "./tree";

/** The form designer: palette → canvas (drag & drop) → properties, live preview, JSON, settings, versions, publish. */
export function DesignerPage() {
  const { id } = useParams();
  const { token } = theme.useToken();
  const nav = useNavigate();
  const qc = useQueryClient();
  const detail = useFormDetail(id);
  const [schema, setSchema] = useState<FormSchema | null>(null);
  // the draft's revision as the page last got it (loaded, or answered to a save): a save sends it as it is then, not as a
  // render had it — one right after another (Ctrl+S twice) sends the revision that one got
  const rev = useRef<number | undefined>(undefined);
  // a save on its way: «ذخیره» and the publish dialog's «انتشار» are off meanwhile, and nothing saves beside it
  const busy = useRef(false);
  // changes made to the design so far: a save clears «ذخیره‌نشده» only if none was made while it was on its way
  const edits = useRef(0);
  const [dirty, setDirty] = useState(false);
  const [selected, setSelected] = useState<string | null>(null);
  const [tab, setTab] = useState("design");
  const [saving, setSaving] = useState(false);
  const [serverIssues, setServerIssues] = useState<LintIssue[] | null>(null);
  const [drawer, setDrawer] = useState<null | "settings" | "versions" | "ai" | "issues" | "permissions">(null);
  const [publishing, setPublishing] = useState(false);
  const [dragging, setDragging] = useState<string | null>(null);

  useEffect(() => {
    if (detail.data && schema === null) {
      setSchema(detail.data.draftSchema ?? { components: [] });
      rev.current = detail.data.draftRev ?? undefined;
    }
  }, [detail.data, schema]);

  // unsaved changes: browser close and in-app navigation
  useEffect(() => {
    const h = (e: BeforeUnloadEvent) => { if (dirty) { e.preventDefault(); e.returnValue = ""; } };
    window.addEventListener("beforeunload", h);
    return () => window.removeEventListener("beforeunload", h);
  }, [dirty]);
  const blocker = useBlocker(({ currentLocation, nextLocation }) => dirty && currentLocation.pathname !== nextLocation.pathname);
  useEffect(() => {
    if (blocker.state === "blocked")
      Modal.confirm({ title: "تغییرهای ذخیره‌نشده", content: "طرح ذخیره نشده است. بدون ذخیره خارج می‌شوید؟", okText: "خروج", cancelText: "ماندن", onOk: () => blocker.proceed(), onCancel: () => blocker.reset() });
  }, [blocker]);

  const change = useCallback((next: FormSchema) => { edits.current++; setSchema(next); setDirty(true); }, []);

  // One save at a time, whoever asks (the button, Ctrl+S, publishing): one beside a save on its way would carry the same
  // revision, and the one answered second be refused as someone else's («ذخیرهٔ هم‌زمان») — what is changed meanwhile
  // stays unsaved, for the next
  const save = useCallback(async (quiet = false): Promise<boolean> => {
    if (!schema || busy.current) return false;
    busy.current = true;
    setSaving(true);
    try {
      // statuses of options the status field no longer has are not kept
      const saved = syncWorkflow(schema);
      if (saved !== schema) setSchema(saved);
      const at = edits.current;
      const r = await api.put<{ rev: number }>(`/forms/${id}`, { schema: saved, rev: rev.current });
      rev.current = r.rev;
      if (edits.current === at) setDirty(false);
      const lint = await api.post<{ issues: LintIssue[] }>("/forms/lint", { schema: saved, formId: id });
      setServerIssues(lint.issues);
      if (!quiet) message.success("پیش‌نویس ذخیره شد.");
      qc.invalidateQueries({ queryKey: ["form", id] });
      return true;
    } catch (e) {
      if (e instanceof ApiError && e.status === 409)
        Modal.confirm({
          title: "ذخیرهٔ هم‌زمان",
          content: "شخص دیگری در این فاصله طرح را ذخیره کرده است. طرح او بارگذاری شود؟ (تغییرهای شما از بین می‌رود)",
          okText: "بارگذاری طرح تازه",
          onOk: async () => { await qc.invalidateQueries({ queryKey: ["form", id] }); setSchema(null); setDirty(false); },
        });
      else message.error(errorMessage(e));
      return false;
    } finally {
      busy.current = false;
      setSaving(false);
    }
  }, [schema, id, qc]);

  // Ctrl+S, as «ذخیره»: the field being edited settles first (a default date's text the field refuses gives back the date
  // it had) and the schema saved is the one after that. Nothing while the button's or publishing's save is on its way, as
  // the button is off then; pressed during its own, it saves once more after it.
  useSaveShortcut(save);

  // the workflow's checks join the designer's (key "workflow": picked, they open its tab)
  const issues = useMemo<LintIssue[]>(
    () => (schema ? [...quickLint(schema), ...checkWorkflow(schema).map((i) => ({ severity: i.severity, key: "workflow", message: i.message }))] : []),
    [schema],
  );
  const issuesByKey = useMemo(() => {
    const m = new Map<string, "error" | "warning">();
    for (const i of [...issues, ...(serverIssues ?? [])]) if (i.key && m.get(i.key) !== "error") m.set(i.key, i.severity);
    return m;
  }, [issues, serverIssues]);

  // ---- drag & drop
  const sensors = useSensors(useSensor(PointerSensor, { activationConstraint: { distance: 5 } }));
  const collision: CollisionDetection = useCallback((args) => {
    const activeKey = String(args.active.id);
    const within = pointerWithin(args).filter((c) => {
      if (c.id === args.active.id) return false;
      const data = args.droppableContainers.find((d) => d.id === c.id)?.data.current as any;
      // a container is never dropped into itself
      return !(schema && data?.listId && (isInside(schema, data.listId, activeKey) || data.key === activeKey));
    });
    if (within.length === 0) return closestCenter(args).filter((c) => c.id !== args.active.id);
    const area = (cid: string | number) => { const r = args.droppableRects.get(cid); return r ? r.width * r.height : Number.MAX_VALUE; };
    return [...within].sort((a, b) => area(a.id) - area(b.id));
  }, [schema]);

  const onDragStart = (e: DragStartEvent) => {
    const a = e.active.data.current as any;
    setDragging(a?.kind === "new" ? typeLabel(a.type) : a?.key ?? null);
  };
  const onDragEnd = (e: DragEndEvent) => {
    setDragging(null);
    if (!schema) return;
    const a = e.active.data.current as any;
    const o = e.over?.data.current as any;
    if (!a || !o) return;
    let list: string;
    let index: number;
    if (o.kind === "list") {
      list = o.listId;
      index = getList(schema, list).length;
    } else if (o.kind === "item") {
      list = o.listId;
      index = getList(schema, list).findIndex((c) => c.key === o.key);
      const r = e.active.rect.current.translated;
      if (r && e.over && r.top + r.height / 2 > e.over.rect.top + e.over.rect.height / 2) index += 1;
    } else return;
    if (a.kind === "new") {
      const c = newComponent(a.type, allKeys(schema));
      change(insert(schema, list, index, c));
      setSelected(c.key);
    } else if (a.kind === "item" && a.key !== o.key && !isInside(schema, list, a.key)) {
      change(move(schema, a.key, list, index));
    }
  };

  /** Click in the palette: after the selected field, or into the selected container, or at the end. */
  const addByClick = (type: FieldType | ContainerType) => {
    if (!schema) return;
    const c = newComponent(type, allKeys(schema));
    const sel = selected ? findComponent(schema, selected) : undefined;
    let list = "root";
    let index = schema.components.length;
    if (sel && innerLists(sel).length > 0 && (sel.type === "section" || sel.type === "columns" || sel.type === "tabs")) {
      const first = innerLists(sel)[0];
      list = first.id;
      index = first.components.length;
    } else if (sel) {
      const at = locate(schema, sel.key);
      if (at) { list = at.list; index = at.index + 1; }
    }
    change(insert(schema, list, index, c));
    setSelected(c.key);
  };

  if (detail.isLoading || (detail.data && !schema)) return <div className="page"><Spin /></div>;
  if (!detail.data) return <div className="page"><Alert type="error" title={errorMessage(detail.error)} /></div>;
  const form = detail.data.form;
  if (!can(form, "manage_lists")) return <div className="page"><Alert type="warning" title="برای طراحی این فرم دسترسی لازم است." /></div>;
  const s = schema!;
  const comp = selected ? findComponent(s, selected) : undefined;
  const allIssues = [...issues, ...(serverIssues ?? []).filter((i) => !issues.some((x) => x.message === i.message))];
  const errorCount = allIssues.filter((i) => i.severity === "error").length;
  const warningCount = allIssues.filter((i) => i.severity === "warning").length;
  // the workflow's tab takes the whole width (no palette, no properties)
  const wide = tab === "workflow";

  return (
    <div className="page">
      <PageHeader
        title={<Space>{form.title}{dirty && <Tag color="orange">ذخیره‌نشده</Tag>}</Space>}
        subtitle={<Space size={4}>
          <span className="ltr">{form.key}</span>
          {form.currentVersion ? <Tag color="green">منتشرشده · نسخهٔ {faNum(form.currentVersion)}</Tag> : <Tag>منتشرنشده</Tag>}
          {detail.data.draftChanged && !dirty && <Tag color="blue">پیش‌نویس با نسخهٔ منتشرشده فرق دارد</Tag>}
        </Space>}
        actions={<>
          <Badge count={errorCount} size="small" offset={[-4, 4]}>
            <Button icon={<WarningOutlined />} onClick={() => setDrawer("issues")}>{warningCount + errorCount > 0 ? `مشکلات (${faNum(errorCount + warningCount)})` : "بدون مشکل"}</Button>
          </Badge>
          <Button icon={<SaveOutlined />} loading={saving} disabled={!dirty} onClick={() => save()}>ذخیره</Button>
          <Button type="primary" icon={<CloudUploadOutlined />} onClick={() => setPublishing(true)}>انتشار</Button>
          {can(form, "manage_permissions") && <PermissionsButton item={form.kind === "list" ? "list" : "form"} onClick={() => setDrawer("permissions")} />}
          <Dropdown menu={{
            items: [
              { key: "settings", icon: <SettingOutlined />, label: "تنظیمات فرم", onClick: () => setDrawer("settings") },
              { key: "ai", icon: <RobotOutlined />, label: "ساخت با هوش مصنوعی", onClick: () => setDrawer("ai") },
              { key: "versions", icon: <HistoryOutlined />, label: "نسخه‌ها", onClick: () => setDrawer("versions") },
              ...(can(form, "manage_permissions") ? [{ key: "perm", icon: <LockOutlined />, label: "دسترسی‌ها", onClick: () => setDrawer("permissions") }] : []),
              { key: "records", icon: <TableOutlined />, label: "رکوردها", onClick: () => nav(`/forms/${id}/records`) },
            ],
          }}>
            <Button icon={<MoreOutlined />} />
          </Dropdown>
        </>}
      />
      <DndContext sensors={sensors} collisionDetection={collision} onDragStart={onDragStart} onDragEnd={onDragEnd} onDragCancel={() => setDragging(null)}>
        <Row gutter={12}>
          {!wide && (
            <Col xs={24} lg={5} xxl={4}>
              <Card size="small" title="اجزا" styles={{ body: { maxHeight: "calc(100vh - 220px)", overflow: "auto" } }}>
                <Palette onAdd={addByClick} />
              </Card>
            </Col>
          )}
          <Col xs={24} lg={wide ? 24 : 10} xxl={wide ? 24 : 11}>
            <Card size="small" styles={{ body: { padding: 8 } }}>
              <Tabs activeKey={tab} onChange={setTab} size="small" items={[
                {
                  key: "design",
                  label: "طراحی",
                  children: (
                    <div onClick={() => setSelected(null)} style={{ minHeight: 420, maxHeight: "calc(100vh - 240px)", overflow: "auto" }}>
                      {s.components.length === 0 && <Empty description="اجزا را از سمت راست بکشید و اینجا رها کنید" style={{ marginTop: 24 }} />}
                      <CanvasList id="root" components={s.components} selected={selected} onSelect={setSelected} issuesByKey={issuesByKey}
                        onRemove={(k) => { change(remove(s, k)); if (selected === k) setSelected(null); }}
                        onDuplicate={(k) => {
                          const c = findComponent(s, k);
                          const at = locate(s, k);
                          if (!c || !at) return;
                          const copy = duplicate(c, allKeys(s));
                          change(insert(s, at.list, at.index + 1, copy));
                          setSelected(copy.key);
                        }} />
                    </div>
                  ),
                },
                { key: "preview", label: <span><EyeOutlined /> پیش‌نمایش</span>, children: <Preview schema={s} formId={id!} /> },
                {
                  key: "workflow",
                  label: <span><BranchesOutlined /> گردش کار</span>,
                  children: (
                    <div style={{ maxHeight: "calc(100vh - 240px)", overflow: "auto", padding: 4 }}>
                      <WorkflowEditor schema={s} onChange={change} formId={id!} workspaceId={form.workspaceId} serverIssues={serverIssues ?? []} />
                    </div>
                  ),
                },
                { key: "json", label: "JSON", children: <JsonView schema={s} onApply={(next) => { change(next); setSelected(null); }} /> },
                { key: "print", label: "قالب‌های چاپ", children: <PrintTemplates formId={id!} schema={s} /> },
              ]} />
            </Card>
          </Col>
          {!wide && (
            <Col xs={24} lg={9}>
              <Card size="small" title="ویژگی‌ها" styles={{ body: { maxHeight: "calc(100vh - 220px)", overflow: "auto" } }}>
                {/* the workflow names fields by key: a renamed field stays its status field, who-field or required field */}
                <Properties
                  schema={s}
                  comp={comp}
                  keys={allKeys(s)}
                  onChange={(c) => comp && change(update(s, comp.key, c))}
                  onRename={(old, c) => { change({ ...update(s, old, c), workflow: renameField(s.workflow, old, c.key) }); setSelected(c.key); }}
                  onRemove={() => { if (comp) { change(remove(s, comp.key)); setSelected(null); } }}
                />
              </Card>
            </Col>
          )}
        </Row>
        <DragOverlay dropAnimation={null}>
          {dragging ? <div style={{ padding: "6px 10px", background: token.colorBgElevated, border: `1px solid ${token.colorPrimary}`, borderRadius: 6, boxShadow: token.boxShadowSecondary, width: 200 }}>{dragging}</div> : null}
        </DragOverlay>
      </DndContext>

      <IssuesDrawer open={drawer === "issues"} onClose={() => setDrawer(null)} issues={allIssues}
        onPick={(k) => { if (k === "workflow") setTab("workflow"); else { setSelected(k); setTab("design"); } setDrawer(null); }} />
      <SettingsDrawer open={drawer === "settings"} onClose={() => setDrawer(null)} formId={id!} schema={s} onChange={change} form={form}
        onMeta={() => qc.invalidateQueries({ queryKey: ["form", id] })} />
      <VersionsDrawer open={drawer === "versions"} onClose={() => setDrawer(null)} formId={id!}
        onRestored={async () => { await qc.invalidateQueries({ queryKey: ["form", id] }); setSchema(null); setDirty(false); setDrawer(null); }} />
      <AiDrawer open={drawer === "ai"} onClose={() => setDrawer(null)} workspaceId={form.workspaceId}
        onUse={(generated, mode) => { change(mode === "replace" ? { ...s, components: generated.components } : appendAll(s, generated.components)); setDrawer(null); setSelected(null); }} />
      {drawer === "permissions" && <DesignerPermissions formId={id!} securableId={form.securableId} title={form.title} onClose={() => setDrawer(null)} />}
      <PublishModal open={publishing} onClose={() => setPublishing(false)} formId={id!} dirty={dirty} save={save} saving={saving} errors={errorCount}
        onPublished={async () => { setPublishing(false); await qc.invalidateQueries({ queryKey: ["form", id] }); }} />
    </div>
  );
}

function DesignerPermissions({ formId, securableId, title, onClose }: { formId: string; securableId: string; title: string; onClose: () => void }) {
  const fields = useFormFields(formId);
  return <PermissionsPanel securableId={securableId} open onClose={onClose} title={`دسترسی‌های «${title}»`} rowFields={conditionFields(fields.data, false)} />;
}

function Preview({ schema, formId }: { schema: FormSchema; formId: string }) {
  const { token } = theme.useToken();
  const [data, setData] = useState<Record<string, any>>({});
  const [errors, setErrors] = useState<FormErrors>({});
  const [round, setRound] = useState(0);
  const { context } = useFormContext(schema);
  return (
    <div style={{ maxHeight: "calc(100vh - 240px)", overflow: "auto", padding: 4 }}>
      <FormRenderer key={round} schema={schema} value={data} onChange={setData} errors={errors} formId={formId} version="draft" newRecord />
      <Space>
        <Button type="primary" onClick={() => { const e = validateForm(schema, data, undefined, { context }); setErrors(e); if (!Object.keys(e).length) message.success("داده‌ها معتبرند."); }}>بررسی اعتبار</Button>
        <Button onClick={() => { setData({}); setErrors({}); setRound((n) => n + 1); }}>پاک کردن</Button>
      </Space>
      {Object.keys(data).length > 0 && <pre className="ltr" style={{ fontSize: 11, background: token.colorFillAlter, padding: 8, marginTop: 12, maxHeight: 200, overflow: "auto" }}>{JSON.stringify(data, null, 2)}</pre>}
    </div>
  );
}

function JsonView({ schema, onApply }: { schema: FormSchema; onApply: (s: FormSchema) => void }) {
  const [text, setText] = useState(() => JSON.stringify(schema, null, 2));
  const [error, setError] = useState<string>();
  useEffect(() => setText(JSON.stringify(schema, null, 2)), [schema]);
  return (
    <>
      <Input.TextArea className="ltr" value={text} onChange={(e) => { setText(e.target.value); setError(undefined); }} style={{ fontFamily: "Consolas, monospace", fontSize: 12, height: "calc(100vh - 320px)", minHeight: 300 }} />
      {error && <Alert type="error" title={error} style={{ marginTop: 8 }} />}
      <Space style={{ marginTop: 8 }}>
        <Button type="primary" onClick={() => {
          try {
            const parsed = JSON.parse(text);
            if (!parsed || typeof parsed !== "object" || !Array.isArray(parsed.components)) throw new Error("ساختار باید شیئی با فهرست components باشد.");
            onApply(parsed);
            message.success("اعمال شد.");
          } catch (e: any) {
            setError("JSON درست نیست: " + e.message);
          }
        }}>اعمال</Button>
        <Button onClick={() => navigator.clipboard?.writeText(text).then(() => message.success("رونوشت برداشته شد."))}>رونوشت</Button>
      </Space>
    </>
  );
}

function IssuesDrawer({ open, onClose, issues, onPick }: { open: boolean; onClose: () => void; issues: LintIssue[]; onPick: (key: string) => void }) {
  return (
    <Drawer title="مشکلات طرح" open={open} onClose={onClose}>
      <List
        dataSource={issues}
        locale={{ emptyText: "مشکلی پیدا نشد" }}
        renderItem={(i) => (
          <List.Item style={{ cursor: i.key ? "pointer" : undefined }} onClick={() => i.key && onPick(i.key)}>
            <Space align="start">
              <Tag color={i.severity === "error" ? "red" : "orange"}>{i.severity === "error" ? "خطا" : "هشدار"}</Tag>
              <span>{i.message}</span>
            </Space>
          </List.Item>
        )}
      />
    </Drawer>
  );
}

function SettingsDrawer({ open, onClose, formId, schema, onChange, form, onMeta }: {
  open: boolean; onClose: () => void; formId: string; schema: FormSchema; onChange: (s: FormSchema) => void;
  form: { key: string; title: string; description?: string; kind: string }; onMeta: () => void;
}) {
  const st: FormSettings = schema.settings ?? {};
  const set = (patch: Partial<FormSettings>) => onChange({ ...schema, settings: { ...st, ...patch } });
  const numbering = st.numbering ?? {};
  const [meta, setMeta] = useState({ title: form.title, description: form.description ?? "", kind: form.kind });
  useEffect(() => { if (open) setMeta({ title: form.title, description: form.description ?? "", kind: form.kind }); }, [open, form]);
  const indexes = useQuery({ queryKey: ["form-indexes", formId], queryFn: () => api.get<any[]>(`/forms/${formId}/indexes`), enabled: open });
  const fields = flattenFields(schema.components);
  const example = `${numbering.prefix ?? ""}${numbering.yearly === false ? "" : "1405-"}${"1".padStart(numbering.digits ?? 5, "0")}`;
  return (
    <Drawer title="تنظیمات فرم" open={open} onClose={onClose} size="large">
      <Typography.Title level={5}>مشخصات</Typography.Title>
      <Space orientation="vertical" style={{ width: "100%" }}>
        <Input placeholder="عنوان" value={meta.title} onChange={(e) => setMeta({ ...meta, title: e.target.value })} />
        <Input.TextArea rows={2} placeholder="توضیح" value={meta.description} onChange={(e) => setMeta({ ...meta, description: e.target.value })} />
        <Radio.Group value={meta.kind} onChange={(e) => setMeta({ ...meta, kind: e.target.value })} options={[{ value: "form", label: "فرم" }, { value: "list", label: "فهرست" }]} />
        <Button size="small" onClick={async () => {
          try { await api.put(`/forms/${formId}`, meta); message.success("مشخصات ذخیره شد."); onMeta(); } catch (e) { message.error(errorMessage(e)); }
        }}>ذخیرهٔ مشخصات</Button>
      </Space>
      <Typography.Title level={5} style={{ marginTop: 24 }}>شماره‌گذاری</Typography.Title>
      <Space orientation="vertical">
        <Checkbox checked={numbering.enabled !== false} onChange={(e) => set({ numbering: { ...numbering, enabled: e.target.checked ? undefined : false } })}>رکوردها شماره بگیرند</Checkbox>
        <Space wrap>
          <span>پیشوند</span>
          <Input className="ltr" style={{ width: 160 }} placeholder="LN-" value={numbering.prefix ?? ""} onChange={(e) => set({ numbering: { ...numbering, prefix: e.target.value || undefined } })} />
          <span>تعداد رقم</span>
          <InputNumber min={1} max={12} value={numbering.digits ?? 5} onChange={(d) => set({ numbering: { ...numbering, digits: d ?? undefined } })} />
        </Space>
        <Checkbox checked={numbering.yearly !== false} onChange={(e) => set({ numbering: { ...numbering, yearly: e.target.checked ? undefined : false } })}>سال شمسی در شماره و شروع دوباره هر سال</Checkbox>
        <Typography.Text type="secondary">نمونه: <span className="ltr">{example}</span></Typography.Text>
      </Space>
      <Typography.Title level={5} style={{ marginTop: 24 }}>عنوان رکوردها</Typography.Title>
      <Input className="ltr" placeholder="{{fullName}} — {{amount}}" value={st.titleTemplate ?? ""} onChange={(e) => set({ titleTemplate: e.target.value || undefined })} />
      <Space wrap size={4} style={{ marginTop: 4 }}>
        {fields.slice(0, 12).map((f) => <Tag key={f.key} style={{ cursor: "pointer" }} onClick={() => set({ titleTemplate: `${st.titleTemplate ?? ""}{{${f.key}}}` })}>{f.label}</Tag>)}
      </Space>
      <Typography.Title level={5} style={{ marginTop: 24 }}>ثبت</Typography.Title>
      <Space orientation="vertical">
        <Space><span>متن دکمهٔ ثبت</span><Input style={{ width: 220 }} value={st.submitLabel ?? ""} placeholder="ثبت" onChange={(e) => set({ submitLabel: e.target.value || undefined })} /></Space>
        <Checkbox checked={st.allowDraft !== false} onChange={(e) => set({ allowDraft: e.target.checked ? undefined : false })}>ذخیرهٔ پیش‌نویس مجاز است</Checkbox>
      </Space>
      <Typography.Title level={5} style={{ marginTop: 24 }}>دسترسی موردی (مانند فهرست‌های شیرپوینت)</Typography.Title>
      <Space orientation="vertical">
        <span>خواندن:</span>
        <Radio.Group value={st.itemLevel?.read ?? "all"} onChange={(e) => set({ itemLevel: { ...st.itemLevel, read: e.target.value } })}
          options={[{ value: "all", label: "همهٔ موارد" }, { value: "own", label: "فقط موارد خود فرد" }]} />
        <span>ثبت و ویرایش:</span>
        <Radio.Group value={st.itemLevel?.edit ?? "all"} onChange={(e) => set({ itemLevel: { ...st.itemLevel, edit: e.target.value } })}
          options={[{ value: "all", label: "همهٔ موارد" }, { value: "own", label: "فقط موارد خود فرد" }, { value: "none", label: "هیچ (فقط طراحان)" }]} />
        <Typography.Text type="secondary" style={{ fontSize: 12 }}>طراحان فهرست همیشه همه را می‌بینند. این تنظیمات با انتشار اعمال می‌شود.</Typography.Text>
      </Space>
      <Typography.Title level={5} style={{ marginTop: 24 }}>بررسی روی رکوردهای دیگر</Typography.Title>
      <ChecksEditor schema={schema} formKey={form.key} value={st.checks ?? []} onChange={(checks) => set({ checks })} />
      <Typography.Title level={5} style={{ marginTop: 24 }}>استعلام از سامانه‌های دیگر</Typography.Title>
      <InquiriesEditor schema={schema} value={st.inquiries ?? []} onChange={(inquiries) => set({ inquiries })} />
      <Typography.Title level={5} style={{ marginTop: 24 }}>رکوردهای نسخه‌های پیشین</Typography.Title>
      <Space orientation="vertical">
        <Checkbox checked={st.upgrade?.drafts !== false}
          onChange={(e) => set({ upgrade: { ...st.upgrade, drafts: e.target.checked ? undefined : false } })}>
          پیش‌نویس با ذخیره یا ثبت به نسخهٔ فعلی منتقل شود
        </Checkbox>
        <Checkbox checked={st.upgrade?.edits ?? form.kind === "list"}
          onChange={(e) => set({ upgrade: { ...st.upgrade, edits: e.target.checked === (form.kind === "list") ? undefined : e.target.checked } })}>
          ویرایش رکورد آن را به نسخهٔ فعلی منتقل کند
        </Checkbox>
      </Space>
      {(indexes.data?.length ?? 0) > 0 && (
        <>
          <Typography.Title level={5} style={{ marginTop: 24 }}>نمایه‌ها</Typography.Title>
          <Table size="small" rowKey="fieldKey" pagination={false} dataSource={indexes.data}
            columns={[
              { title: "فیلد", dataIndex: "fieldKey", render: (k) => fields.find((f) => f.key === k)?.label ?? k },
              { title: "وضعیت", dataIndex: "status", render: (s, r: any) => <Tag color={s === "ready" ? "green" : s === "failed" ? "red" : "blue"}>{s === "ready" ? "آماده" : s === "failed" ? "خطا" : "در حال ساخت"}{r.error ? `: ${r.error}` : ""}</Tag> },
            ]} />
        </>
      )}
    </Drawer>
  );
}

interface VersionRow { version: number; publishedAt: string; publishedByName?: string; note?: string; components: number }

function VersionsDrawer({ open, onClose, formId, onRestored }: { open: boolean; onClose: () => void; formId: string; onRestored: () => void }) {
  const versions = useQuery({ queryKey: ["form-versions", formId], queryFn: () => api.get<VersionRow[]>(`/forms/${formId}/versions`), enabled: open });
  const [preview, setPreview] = useState<{ version: number; schema: FormSchema } | null>(null);
  return (
    <Drawer title="نسخه‌های منتشرشده" open={open} onClose={onClose} size="large">
      <Table size="small" rowKey="version" loading={versions.isLoading} dataSource={versions.data ?? []} pagination={false}
        columns={[
          { title: "نسخه", dataIndex: "version", width: 70, render: (v) => faNum(v) },
          { title: "انتشار", render: (_, v) => <span>{formatJalali(v.publishedAt, true)} · {v.publishedByName ?? "—"}</span> },
          { title: "یادداشت", dataIndex: "note" },
          {
            title: "", width: 190,
            render: (_, v) => (
              <Space>
                <Button size="small" onClick={async () => { const r = await api.get<{ schema: FormSchema }>(`/forms/${formId}/schema`, { version: v.version }); setPreview({ version: v.version, schema: r.schema }); }}>پیش‌نمایش</Button>
                <Button size="small" onClick={() => Modal.confirm({
                  title: `بازگردانی نسخهٔ ${faNum(v.version)} به پیش‌نویس؟`,
                  content: "پیش‌نویس فعلی جایگزین می‌شود؛ برای اعمال، دوباره منتشر کنید.",
                  onOk: async () => { try { await api.post(`/forms/${formId}/versions/${v.version}/restore`); message.success("به پیش‌نویس بازگشت."); onRestored(); } catch (e) { message.error(errorMessage(e)); } },
                })}>بازگردانی</Button>
              </Space>
            ),
          },
        ]} />
      <Modal title={preview ? `نسخهٔ ${faNum(preview.version)}` : ""} open={!!preview} onCancel={() => setPreview(null)} footer={null} width={760} destroyOnHidden>
        {preview && <FormRenderer schema={preview.schema} value={{}} readOnly />}
      </Modal>
    </Drawer>
  );
}

export function AiDrawer({ open, onClose, workspaceId, onUse }: { open: boolean; onClose: () => void; workspaceId: string; onUse: (s: FormSchema, mode: "replace" | "append") => void }) {
  const [description, setDescription] = useState("");
  const [busy, setBusy] = useState(false);
  const [result, setResult] = useState<GeneratedForm | null>(null);
  const run = async () => {
    setBusy(true);
    try {
      setResult(await api.post<GeneratedForm>("/forms/ai/generate", { workspaceId, description }));
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Drawer title="ساخت فرم از توصیف" open={open} onClose={onClose} size="large"
      extra={result && <Space><Button onClick={() => onUse(result.schema, "append")}>افزودن به طرح</Button><Button type="primary" onClick={() => onUse(result.schema, "replace")}>جایگزینی طرح</Button></Space>}>
      <Input.TextArea rows={5} value={description} onChange={(e) => setDescription(e.target.value)}
        placeholder="مثلاً: فرم درخواست وام مسکن شامل نام و نام خانوادگی، کد ملی، شماره همراه، مبلغ درخواستی، مدت بازپرداخت، نشانی ملک و پیوست سند" />
      <Button type="primary" icon={<RobotOutlined />} loading={busy} disabled={description.trim().length < 3} onClick={run} style={{ marginTop: 8 }}>ساخت</Button>
      {result && (
        <div style={{ marginTop: 16 }}>
          <Space style={{ marginBottom: 8 }}>
            <Tag color={result.source === "ai" ? "purple" : "default"}>{SOURCE_LABEL[result.source]}</Tag>
            <span>{result.title}</span>
          </Space>
          <GeneratedNotes form={result} />
          <Card size="small" title="پیش‌نمایش"><FormRenderer schema={result.schema} value={{}} readOnly /></Card>
          <Typography.Paragraph type="secondary" style={{ marginTop: 8, fontSize: 12 }}>خروجی پیش‌نویس است؛ پیش از انتشار فیلدها و قواعد را بازبینی کنید.</Typography.Paragraph>
        </div>
      )}
    </Drawer>
  );
}

/**
 * Publishes the draft, saved first if it has unsaved changes. «انتشار» is off while a save is on its way (Ctrl+S, pressed
 * with the dialog open or just before): its own save would carry the revision that save is about to replace, and be
 * refused as someone else's («ذخیرهٔ هم‌زمان») over the person's own design.
 */
function PublishModal({ open, onClose, formId, dirty, save, saving, errors, onPublished }: {
  open: boolean; onClose: () => void; formId: string; dirty: boolean; save: (quiet?: boolean) => Promise<boolean>; saving: boolean; errors: number;
  onPublished: () => void;
}) {
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState(false);
  const [lint, setLint] = useState<Record<string, string[]> | null>(null);
  const publish = async () => {
    setBusy(true);
    setLint(null);
    try {
      if (dirty && !(await save(true))) return;
      const r = await api.post<{ version: number }>(`/forms/${formId}/publish`, { note: note || undefined });
      message.success(`نسخهٔ ${faNum(r.version)} منتشر شد.`);
      setNote("");
      onPublished();
    } catch (e) {
      if (e instanceof ApiError && e.errors) setLint(e.errors);
      else message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal title="انتشار نسخهٔ تازه" open={open} onCancel={onClose} onOk={publish} okText="انتشار" confirmLoading={busy || saving} destroyOnHidden>
      {errors > 0 && <Alert type="error" showIcon style={{ marginBottom: 12 }} title={`طرح ${faNum(errors)} خطا دارد و منتشر نمی‌شود؛ فهرست «مشکلات» را ببینید.`} />}
      {lint && (
        <Alert type="error" showIcon style={{ marginBottom: 12 }} title="سرور طرح را نپذیرفت"
          description={<ul style={{ margin: 0 }}>{Object.values(lint).flat().map((m, i) => <li key={i}>{m}</li>)}</ul>} />
      )}
      <Typography.Paragraph type="secondary">رکوردهای پیشین با نسخهٔ خودشان می‌مانند؛ ثبت‌های تازه با این نسخه انجام می‌شود.</Typography.Paragraph>
      <Input.TextArea rows={3} placeholder="یادداشت نسخه (اختیاری)" value={note} onChange={(e) => setNote(e.target.value)} />
    </Modal>
  );
}


