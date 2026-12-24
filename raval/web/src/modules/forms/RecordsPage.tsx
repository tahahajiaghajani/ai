import { useEffect, useMemo, useRef, useState } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router";
import {
  Alert, Badge, Button, Checkbox, Drawer, Dropdown, Form, Input, Modal, Popconfirm, Select, Space, Spin, Table, Tag, Tooltip, Typography, message,
} from "antd";
import type { SorterResult } from "antd/es/table/interface";
import {
  DeleteOutlined, DownloadOutlined, EditOutlined, FilterOutlined, HistoryOutlined, LockOutlined, MoreOutlined, PlusOutlined, RestOutlined, SaveOutlined,
  TableOutlined, UploadOutlined,
} from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { AccessDenied, refusedSecurable, requestAccessItem } from "@/components/AccessDenied";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import { ConditionBuilder } from "@/components/ConditionBuilder";
import { RqlInput } from "@/components/RqlInput";
import { formatSystem, formatValue } from "@/components/forms/format";
import { WithCode } from "@/components/forms/Bidi";
import { flattenFields, STATUS_LABELS, SYSTEM_FIELDS, type FieldComponent, type FormSchema } from "@/components/forms/schema";
import { OPERATORS, type Condition } from "@/lib/conditions";
import { faNum } from "@/lib/persian";
import { can, conditionFields, useFormDetail, useFormFields, useViews, type RecordItem, type RecordList, type SavedView, type ViewDefinition } from "./api";
import { ImportWizard } from "./ImportWizard";
import { LayoutBar, LayoutBody, layoutDefinition, useLayout } from "./views/LayoutSwitch";
import { MAX_RECORDS, offerAll, pickRows, tableSelection, type BulkOp } from "./bulk/bulk";
import { BulkMenu } from "./bulk/BulkMenu";
import { BulkHistory, BulkProgress } from "./bulk/BulkProgress";

const STATUS_COLOR: Record<string, string> = { draft: "default", submitted: "blue", archived: "purple" };

/**
 * Drops rules still being written (an operator that needs a value without one, «بین» without both its ends — [null, null]
 * as it is chosen, [500, null] with one end typed: every evaluator reads that as false, so the list would show nothing),
 * and groups left empty.
 */
export function finishedRules(c: Condition | null | undefined): Condition | null {
  if (!c) return null;
  if ("all" in c || "any" in c) {
    const mode = "all" in c ? "all" : "any";
    const list = ((c as any)[mode] as Condition[]).map(finishedRules).filter(Boolean) as Condition[];
    return list.length ? ({ [mode]: list } as Condition) : null;
  }
  if ("not" in c) { const inner = finishedRules(c.not); return inner ? { not: inner } : null; }
  const needsValue = OPERATORS.find((o) => o.op === c.op)?.needsValue ?? true;
  const v = c.value;
  const blank = (x: unknown) => x === undefined || x === null || (typeof x === "string" && x.trim() === "");
  const blankValue = blank(v) || (Array.isArray(v) && (v.length === 0 || (c.op === "between" && (v.length !== 2 || v.some(blank)))));
  return needsValue && !c.ref && blankValue ? null : c;
}

/** Records of a form or list: saved views, filter, search, sort, group, columns, Excel export/import, permissions, and bulk
 * changes to the chosen records or to all the list matches (./bulk). */
export function RecordsPage() {
  const { id } = useParams();
  const nav = useNavigate();
  const qc = useQueryClient();
  const [params, setParams] = useSearchParams();
  const detail = useFormDetail(id);
  const fields = useFormFields(id);
  const views = useViews(id);

  const [viewId, setViewId] = useState<string | undefined>(params.get("view") ?? undefined);
  const [filter, setFilter] = useState<Condition | null>(null);
  const [q, setQ] = useState("");
  const [sort, setSort] = useState<string | undefined>();
  const [groupBy, setGroupBy] = useState<string | undefined>();
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState<number | undefined>();
  const [columns, setColumns] = useState<string[] | null>(null);
  const [deleted, setDeleted] = useState(false);
  const [filterOpen, setFilterOpen] = useState(false);
  const [saveView, setSaveView] = useState(false);
  const [importing, setImporting] = useState(false);
  const [perm, setPerm] = useState(false);
  // «پیشرفته»: RQL text instead of the search box (the text that ran and its parsed condition, for saved views); ?rql= opens
  // with it (a report's drill into its records: the group's rows, under this list's own row security)
  const linked = params.get("rql");
  const [advanced, setAdvanced] = useState(!!linked);
  const [rql, setRql] = useState(linked ?? "");
  const [rqlRun, setRqlRun] = useState<{ text: string; condition: Condition | null } | null>(linked ? { text: linked, condition: null } : null);

  // the default view when nothing was chosen (nor a ?rql= text: a default view's filter would narrow its rows); a view that
  // no longer exists (deleted here or elsewhere, or a stale ?view= link) is dropped — the server answers 404 for it and the
  // list would stay empty
  useEffect(() => {
    if (!views.data) return;
    if (viewId !== undefined && !views.data.some((v) => v.id === viewId)) {
      setViewId(views.data.find((v) => v.isDefault)?.id);
      if (params.has("view")) setParams({});
      return;
    }
    if (viewId === undefined && !params.has("view") && !params.has("rql")) {
      const def = views.data.find((v) => v.isDefault);
      if (def) setViewId(def.id);
    }
  }, [views.data]); // eslint-disable-line react-hooks/exhaustive-deps

  const view = views.data?.find((v) => v.id === viewId);
  // board, calendar or timeline instead of the table (views/LayoutSwitch.tsx); the recycle bin stays a table
  const layouts = useLayout(view);
  const layout = deleted ? "table" : layouts.layout;
  useEffect(() => {
    // a chosen view resets ad-hoc choices
    setColumns(null);
    setSort(undefined);
    setGroupBy(undefined);
    setPage(1);
    setPageSize(undefined);
  }, [viewId]);
  // a saved view's RQL text comes back into the advanced search box (the server runs the view's text unless the page
  // sends its own: the box's text, or "" once the box is emptied)
  const viewRql = view?.definition.rql ?? null;
  const shownRql = useRef<string | null>(null);
  useEffect(() => {
    if (viewRql) {
      setAdvanced(true);
      setRql(viewRql);
      setRqlRun({ text: viewRql, condition: null });
    } else if (shownRql.current) {
      setRql("");
      setRqlRun(null);
    }
    shownRql.current = viewRql;
  }, [viewId, viewRql]);

  const activeFilter = finishedRules(filter);
  const base = { viewId, filter: activeFilter, q: advanced ? undefined : q || undefined, rql: advanced ? rqlRun?.text ?? "" : undefined, sort };
  const query = { ...base, groupBy, page, pageSize, deleted };
  const list = useQuery({
    queryKey: ["records", id, query],
    queryFn: () => api.post<RecordList>(`/forms/${id}/records/query`, query),
    enabled: !!id && layout === "table",
    placeholderData: (prev) => prev,
  });

  // bulk changes: rows chosen one by one (with the version seen), or every record the list matches; another view, filter,
  // search or layout starts a new choice. ?bulk= (the link of the notification that an operation ended) opens its report.
  const [picked, setPicked] = useState<Map<string, number>>(() => new Map());
  const [allChosen, setAllChosen] = useState(false);
  const [bulkShown, setBulkShown] = useState<string | null>(null);
  const [bulkHistory, setBulkHistory] = useState(false);
  const choiceKey = JSON.stringify([viewId, activeFilter, advanced, advanced ? rqlRun?.text ?? "" : q, deleted, layout]);
  useEffect(() => { setPicked(new Map()); setAllChosen(false); }, [choiceKey]);
  const bulkId = bulkShown ?? params.get("bulk");
  const closeBulk = () => {
    setBulkShown(null);
    if (params.has("bulk")) {
      const next = new URLSearchParams(params);
      next.delete("bulk");
      setParams(next);
    }
  };
  const onBulkStarted = (op: BulkOp) => { setPicked(new Map()); setAllChosen(false); setBulkShown(op.id); };

  const form = detail.data?.form;
  const schema: FormSchema | undefined = detail.data?.schema ?? detail.data?.draftSchema ?? undefined;
  const schemaFields = useMemo(() => (schema ? flattenFields(schema.components) : []), [schema]);
  const fieldMap = useMemo(() => new Map(schemaFields.map((f) => [f.key, f])), [schemaFields]);
  const defaultColumns = useMemo(() => ["$number", ...schemaFields.filter((f) => !["grid", "hidden", "textarea", "richtext"].includes(f.type)).slice(0, 5).map((f) => f.key), "$createdAt", "$createdBy"], [schemaFields]);
  const shown = columns ?? (view?.definition.columns.length ? view.definition.columns : defaultColumns);
  const effectiveGroup = groupBy ?? view?.definition.groupBy ?? undefined;

  if (detail.isLoading) return <div className="page"><Spin /></div>;
  if (!form) return <div className="page">{refusedSecurable(detail.error) ? <AccessDenied error={detail.error} /> : <Alert type="error" title={errorMessage(detail.error)} />}</div>;

  const exportUrl = (format: "xlsx" | "csv") => {
    const p = new URLSearchParams();
    p.set("format", format);
    if (viewId) p.set("viewId", viewId);
    if (activeFilter) p.set("filter", JSON.stringify(activeFilter));
    if (q && !advanced) p.set("q", q);
    if (advanced) p.set("rql", rqlRun?.text ?? "");
    if (sort) p.set("sort", sort);
    return `/api/forms/${id}/export?${p}`;
  };

  const label = (key: string) => SYSTEM_FIELDS.find((s) => s.key === key)?.label ?? fieldMap.get(key)?.label ?? key;
  const tableColumns = shown.map((key) => {
    const f = fieldMap.get(key);
    const sortable = !f || !["grid", "files", "users", "multiselect", "checkboxes"].includes(f.type);
    return {
      key,
      title: label(key),
      sorter: sortable,
      sortOrder: sort?.split(",")[0]?.startsWith(key + ":") ? (sort.endsWith(":asc") ? ("ascend" as const) : ("descend" as const)) : null,
      render: (_: unknown, r: RecordItem) => <Cell field={f} keyName={key} record={r} />,
    };
  });

  const menu = [
    can(form, "export") && { key: "xlsx", icon: <DownloadOutlined />, label: "خروجی اکسل", onClick: () => window.open(exportUrl("xlsx"), "_blank") },
    can(form, "export") && { key: "csv", icon: <DownloadOutlined />, label: "خروجی CSV", onClick: () => window.open(exportUrl("csv"), "_blank") },
    can(form, "add") && form.currentVersion && { key: "import", icon: <UploadOutlined />, label: "ورود از اکسل یا CSV", onClick: () => setImporting(true) },
    can(form, "delete") && { key: "bin", icon: <RestOutlined />, label: deleted ? "بازگشت به فهرست" : "حذف‌شده‌ها", onClick: () => { setDeleted(!deleted); setPage(1); } },
    (can(form, "manage_permissions") || can(form, "share")) && { key: "perm", icon: <LockOutlined />, label: "دسترسی‌ها", onClick: () => setPerm(true) },
    !can(form, "manage_permissions") && requestAccessItem(form.securableId, nav),
    can(form, "manage_lists") && { key: "design", icon: <EditOutlined />, label: "طراحی فرم", onClick: () => nav(`/forms/${id}/design`) },
    { key: "bulk", icon: <HistoryOutlined />, label: "عملیات‌های گروهی من", onClick: () => setBulkHistory(true) },
  ].filter(Boolean) as any[];

  const pageItems = list.data?.items ?? [];
  const total = list.data?.total ?? 0;
  const selection = layout === "table" && !deleted ? tableSelection(picked, allChosen, base, total) : null;

  const groups = list.data?.groups;
  // a view, filter or search narrows the list (and the recycle bin): an empty table does not mean there is nothing
  const narrowed = !!viewId || !!activeFilter || (!advanced && !!q) || (advanced && !!rqlRun?.text);
  return (
    <div className="page">
      <PageHeader
        title={form.title}
        subtitle={<Space size={4}>{form.workspaceName}{deleted && <Tag color="red">حذف‌شده‌ها</Tag>}</Space>}
        actions={<>
          {form.currentVersion && can(form, "add") && <Button type="primary" icon={<PlusOutlined />} onClick={() => nav(`/forms/${form.key}/new`)}>ثبت جدید</Button>}
          {(can(form, "manage_permissions") || can(form, "share")) && <PermissionsButton item={form.kind === "list" ? "list" : "form"} onClick={() => setPerm(true)} />}
          {menu.length > 0 && <Dropdown menu={{ items: menu }}><Button icon={<MoreOutlined />} /></Dropdown>}
        </>}
      />
      {!form.currentVersion && <Alert type="info" showIcon style={{ marginBottom: 12 }} title="این فرم هنوز منتشر نشده است." />}
      <Space wrap style={{ marginBottom: 12 }}>
        <Select
          style={{ minWidth: 180 }}
          placeholder="نما"
          allowClear
          value={viewId}
          onChange={(v) => { setViewId(v); setParams(v ? { view: v } : {}); }}
          options={(views.data ?? []).map((v) => ({ value: v.id, label: <span>{v.name}{v.shared ? "" : " (شخصی)"}{v.isDefault ? " ★" : ""}</span> }))}
        />
        <Button icon={<SaveOutlined />} onClick={() => setSaveView(true)}>ذخیرهٔ نما</Button>
        <LayoutBar layout={layout} onLayout={layouts.setLayout} options={layouts.options} onOptions={layouts.setOptions} fields={schemaFields}
          workflowField={schema?.workflow?.field} disabled={deleted} />
        {advanced
          ? <RqlInput style={{ width: 460 }} value={rql} onChange={setRql} source={{ formId: id }}
              onSubmit={(text, r) => { setRqlRun(text.trim() ? { text, condition: r.condition } : null); setPage(1); }} />
          // the box comes back (after «پیشرفته» is turned off) with the search that still narrows the list
          : <Input.Search allowClear placeholder="جستجو در متن و شماره" style={{ width: 240 }} defaultValue={q} onSearch={(v) => { setQ(v.trim()); setPage(1); }} />}
        <Tooltip title="جستجوی پیشرفته با RQL (زبان پرس‌وجو)">
          <Button type={advanced ? "primary" : "default"} ghost={advanced} onClick={() => { setAdvanced(!advanced); setPage(1); }}>پیشرفته</Button>
        </Tooltip>
        <Badge dot={!!activeFilter}>
          <Button icon={<FilterOutlined />} onClick={() => setFilterOpen(true)}>فیلتر</Button>
        </Badge>
        {layout === "table" && <>
        <ColumnPicker all={[...SYSTEM_FIELDS.map((s) => ({ key: s.key, label: s.label })), ...schemaFields.map((f) => ({ key: f.key, label: f.label }))]} value={shown} onChange={setColumns} />
        <Select
          style={{ minWidth: 160 }}
          placeholder="گروه‌بندی"
          allowClear
          value={effectiveGroup || undefined}
          onChange={(v) => { setGroupBy(v ?? ""); setPage(1); }}
          options={[
            ...SYSTEM_FIELDS.filter((s) => ["$status", "$createdBy", "$owner", "$orgUnit", "$createdAt"].includes(s.key)).map((s) => ({ value: s.key, label: s.label })),
            ...schemaFields.filter((f) => ["select", "radio", "checkbox", "switch", "user", "group", "orgUnit", "lookup", "date", "text"].includes(f.type) && !f.sensitive && !f.multiple)
              .map((f) => ({ value: f.key, label: f.label })),
          ]}
        />
        </>}
      </Space>
      {list.error && <Alert type="error" showIcon style={{ marginBottom: 12 }} title={errorMessage(list.error)} />}
      {layout !== "table" && <LayoutBody layout={layout} options={layouts.options} formId={id!} query={base} fields={schemaFields} workflowField={schema?.workflow?.field}
        onOpen={(r) => nav(`/forms/${id}/records/${r.id}`)}
        bulk={{ form, onStarted: onBulkStarted }} />}
      {selection && (
        <Alert type="info" style={{ marginBottom: 8 }}
          title={
            <Space wrap size={4}>
              <span>{allChosen ? `همهٔ ${faNum(total)} رکورد منطبق انتخاب شده است.` : `${faNum(picked.size)} رکورد انتخاب شده است.`}</span>
              {offerAll(picked, allChosen, pageItems, total) && (total <= MAX_RECORDS
                ? <Button type="link" size="small" onClick={() => setAllChosen(true)}>انتخاب همهٔ {faNum(total)} رکورد منطبق</Button>
                : <Typography.Text type="secondary">بیش از {faNum(MAX_RECORDS)} رکورد منطبق است؛ برای عملیات روی همه، فهرست را محدودتر کنید.</Typography.Text>)}
              <Button type="link" size="small" onClick={() => { setPicked(new Map()); setAllChosen(false); }}>لغو انتخاب</Button>
            </Space>
          }
          action={<BulkMenu form={form} fields={schemaFields} selection={selection} query={base} onStarted={onBulkStarted} />} />
      )}
      {layout === "table" && groups && groups.length > 0 && (
        <div style={{ marginBottom: 12 }}>
          <Space wrap>
            {groups.map((g) => (
              <Tag key={g.value ?? "_"} style={{ cursor: list.data?.groupBy?.startsWith("$") ? undefined : "pointer" }}
                onClick={() => {
                  const key = list.data?.groupBy;
                  if (!key || key.startsWith("$")) return;
                  setFilter(g.value === null ? { field: key, op: "empty" } : { field: key, op: "eq", value: g.value });
                  setPage(1);
                }}>
                {g.label}: <b>{faNum(g.count)}</b>
              </Tag>
            ))}
          </Space>
        </div>
      )}
      {layout === "table" && <Table<RecordItem>
        size="small"
        rowKey="id"
        loading={list.isFetching}
        dataSource={list.data?.items ?? []}
        columns={[
          ...(effectiveGroup ? [{ key: "_g", title: label(effectiveGroup), render: (_: unknown, r: RecordItem) => <Cell field={fieldMap.get(effectiveGroup)} keyName={effectiveGroup} record={r} /> }] : []),
          ...tableColumns,
          { key: "_s", title: "وضعیت", width: 100, render: (_: unknown, r: RecordItem) => <Space size={2}><Tag color={STATUS_COLOR[r.status]}>{STATUS_LABELS[r.status]}</Tag>{r.uniquePermissions && <Tooltip title="دسترسی اختصاصی"><LockOutlined /></Tooltip>}</Space> },
        ]}
        rowSelection={deleted ? undefined : {
          selectedRowKeys: allChosen ? pageItems.map((r) => r.id) : [...picked.keys()],
          preserveSelectedRowKeys: true,
          // with every matching record chosen, a row taken out leaves the rows of this page that are still ticked
          onChange: (keys) => {
            if (allChosen) { setAllChosen(false); setPicked(pickRows(new Map(), keys, pageItems)); }
            else setPicked((prev) => pickRows(prev, keys, pageItems));
          },
        }}
        onRow={(r) => ({
          style: { cursor: "pointer" },
          onClick: (e) => { if (!(e.target as HTMLElement).closest?.(".ant-table-selection-column")) nav(`/forms/${id}/records/${r.id}`); },
        })}
        onChange={(pg, _filters, sorter) => {
          const s = (Array.isArray(sorter) ? sorter[0] : sorter) as SorterResult<RecordItem>;
          setSort(s?.order ? `${String(s.columnKey)}:${s.order === "ascend" ? "asc" : "desc"}` : undefined);
          if (pg.current) setPage(pg.current);
          if (pg.pageSize) setPageSize(pg.pageSize);
        }}
        pagination={{
          current: page,
          pageSize: list.data?.pageSize ?? 50,
          total: list.data?.total ?? 0,
          showSizeChanger: true,
          pageSizeOptions: [20, 50, 100, 200],
          showTotal: (t) => `${faNum(t)} مورد`,
        }}
        scroll={{ x: true }}
        locale={{ emptyText: list.error ? "فهرست بارگذاری نشد." : narrowed
          ? (deleted ? "موردی با این نما، فیلتر یا جستجو در سطل بازیافت نیست." : "رکوردی با این نما، فیلتر یا جستجو نیست.")
          : (deleted ? "سطل بازیافت خالی است." : "رکوردی نیست.") }}
      />}

      <Drawer title="فیلتر" open={filterOpen} onClose={() => setFilterOpen(false)} size="large"
        extra={<Space><Button onClick={() => { setFilter(null); setPage(1); }}>پاک کردن</Button><Button type="primary" onClick={() => setFilterOpen(false)}>بستن</Button></Space>}>
        <ConditionBuilder fields={conditionFields(fields.data)} value={filter} onChange={(v) => { setFilter(v); setPage(1); }} allowUserRefs />
        <Typography.Paragraph type="secondary" style={{ marginTop: 12 }}>
          تاریخ‌ها را به شکل ۱۴۰۵/۰۹/۱۰ بنویسید. فیلتر نما (اگر نمایی انتخاب شده باشد) هم برقرار است.
        </Typography.Paragraph>
      </Drawer>

      <SaveViewModal open={saveView} onClose={() => setSaveView(false)} formId={id!} canShare={can(form, "manage_lists")} current={view}
        definition={{ ...layoutDefinition(layout, layouts.options, schemaFields, schema?.workflow?.field), columns: shown, filter: activeFilter ?? view?.definition.filter ?? null,
          rql: advanced ? rqlRun?.text || null : view?.definition.rql ?? null, sort: sort ? [{ field: sort.split(":")[0], dir: sort.endsWith(":asc") ? "asc" : "desc" }] : view?.definition.sort ?? [], groupBy: effectiveGroup ?? null, pageSize: list.data?.pageSize ?? 50 }}
        onSaved={async (vid) => { await qc.invalidateQueries({ queryKey: ["form-views", id] }); setViewId(vid); setFilter(null); }}
        onDeleted={() => { setViewId(undefined); setParams({}); }} />

      {importing && <ImportWizard formId={id!} open={importing} onClose={(changed) => { setImporting(false); if (changed) qc.invalidateQueries({ queryKey: ["records", id] }); }} />}
      {bulkId && <BulkProgress key={bulkId} formId={id!} bulkId={bulkId} onClose={closeBulk} />}
      <BulkHistory formId={id!} open={bulkHistory} onClose={() => setBulkHistory(false)} onOpen={(b) => { setBulkHistory(false); setBulkShown(b); }} />
      <PermissionsPanel securableId={form.securableId} open={perm} onClose={() => setPerm(false)} title={`دسترسی‌های «${form.title}»`}
        rowFields={conditionFields(fields.data, false)} />
    </div>
  );
}

function Cell({ field, keyName, record }: { field?: FieldComponent; keyName: string; record: RecordItem }) {
  if (keyName.startsWith("$")) {
    const text = formatSystem(keyName, record);
    return keyName === "$number" ? <span className="ltr" style={{ whiteSpace: "nowrap" }}>{text}</span> : <WithCode text={text} code={record.number} />;
  }
  const v = record.data?.[keyName];
  const text = formatValue(field, v);
  if (record.masked?.includes(keyName)) return <Tooltip title="ماسک‌شده"><span className="ltr muted">{text}</span></Tooltip>;
  if (field && ["nationalCode", "legalId", "sheba", "card", "postalCode", "mobile", "phone", "email"].includes(field.type)) return <span className="ltr">{text}</span>;
  return <>{text.length > 80 ? text.slice(0, 80) + "…" : text}</>;
}

function ColumnPicker({ all, value, onChange }: { all: { key: string; label: string }[]; value: string[]; onChange: (v: string[]) => void }) {
  const [open, setOpen] = useState(false);
  return (
    <>
      <Button icon={<TableOutlined />} onClick={() => setOpen(true)}>ستون‌ها</Button>
      <Drawer title="ستون‌ها" open={open} onClose={() => setOpen(false)}>
        <Checkbox.Group style={{ display: "flex", flexDirection: "column", gap: 6 }} value={value}
          onChange={(v) => onChange(all.map((a) => a.key).filter((k) => (v as string[]).includes(k)))}
          options={all.map((a) => ({ value: a.key, label: a.label }))} />
      </Drawer>
    </>
  );
}

function SaveViewModal({ open, onClose, formId, canShare, current, definition, onSaved, onDeleted }: {
  open: boolean; onClose: () => void; formId: string; canShare: boolean; current?: SavedView; definition: ViewDefinition; onSaved: (id: string) => void;
  onDeleted: () => void;
}) {
  const [form] = Form.useForm();
  const [saving, setSaving] = useState(false);
  const qc = useQueryClient();
  const mayUpdate = current && (!current.shared || canShare);
  useEffect(() => {
    if (open) form.setFieldsValue({ name: current?.name ?? "", shared: current?.shared ?? false, isDefault: current?.isDefault ?? false, mode: mayUpdate ? "update" : "new" });
  }, [open]); // eslint-disable-line react-hooks/exhaustive-deps
  const submit = async (v: any) => {
    setSaving(true);
    try {
      const body = { name: v.name, shared: !!v.shared, isDefault: !!v.isDefault, definition };
      if (v.mode === "update" && current) {
        await api.put(`/forms/${formId}/views/${current.id}`, body);
        onSaved(current.id);
      } else onSaved((await api.post<{ id: string }>(`/forms/${formId}/views`, body)).id);
      onClose();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <Modal title="ذخیرهٔ نما" open={open} onCancel={onClose} onOk={() => form.submit()} confirmLoading={saving} destroyOnHidden
      footer={(node) => (
        <Space>
          {current && mayUpdate && (
            <Popconfirm title={`نمای «${current.name}» حذف شود؟`} onConfirm={async () => {
              try { await api.del(`/forms/${formId}/views/${current.id}`); onDeleted(); await qc.invalidateQueries({ queryKey: ["form-views", formId] }); onClose(); }
              catch (e) { message.error(errorMessage(e)); }
            }}>
              <Button danger icon={<DeleteOutlined />}>حذف نما</Button>
            </Popconfirm>
          )}
          {node}
        </Space>
      )}>
      <Form form={form} layout="vertical" onFinish={submit}>
        {current && mayUpdate && (
          <Form.Item name="mode">
            <Select options={[{ value: "update", label: `به‌روزرسانی «${current.name}»` }, { value: "new", label: "نمای تازه" }]} />
          </Form.Item>
        )}
        <Form.Item name="name" label="نام" rules={[{ required: true, message: "نام نما لازم است" }]}><Input /></Form.Item>
        {canShare && <Form.Item name="shared" valuePropName="checked"><Checkbox>مشترک (برای همهٔ کاربران این فهرست)</Checkbox></Form.Item>}
        <Form.Item name="isDefault" valuePropName="checked"><Checkbox>نمای پیش‌فرض</Checkbox></Form.Item>
        <Typography.Text type="secondary">چیدمان (جدول، بورد، تقویم یا زمان‌بندی)، ستون‌ها، فیلتر، جستجوی پیشرفته، مرتب‌سازی، گروه‌بندی و اندازهٔ صفحهٔ فعلی ذخیره می‌شود.</Typography.Text>
      </Form>
    </Modal>
  );
}
