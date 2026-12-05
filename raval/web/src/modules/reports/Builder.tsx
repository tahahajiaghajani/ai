import { useEffect, useMemo, useState } from "react";
import { Button, Card, Col, Divider, InputNumber, Row, Segmented, Select, Space, Switch, Typography } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, PlayCircleOutlined, PlusOutlined } from "@ant-design/icons";
import { useQueries } from "@tanstack/react-query";
import { ConditionBuilder, type FieldDef } from "@/components/ConditionBuilder";
import { JalaliDateInput } from "@/components/JalaliDateInput";
import { RqlInput } from "@/components/RqlInput";
import { reportsApi, type Catalog, type DatasetInfo, type FieldInfo, type QuerySpec } from "./api";
import { AGG_NAMES, BUCKET_NAMES, CHART_NAMES, PRESETS } from "./format";
import { isList, MAX_COLUMNS, moveColumn, toAggregate, toList, withColumns } from "./list";

const GROUPS: Record<string, string> = { form: "فرم‌ها و فهرست‌ها", process: "فرایندها", document: "اسناد", directory: "سازمان", admin: "مدیریت سامانه" };
const LOOKUP_TYPES = ["user", "unit", "group", "process", "library", "workspace"];

export function datasetOptions(catalog: Catalog) {
  const groups = new Map<string, DatasetInfo[]>();
  for (const d of catalog.datasets) {
    if (!groups.has(d.group)) groups.set(d.group, []);
    groups.get(d.group)!.push(d);
  }
  return [...groups.entries()].map(([g, list]) => ({ label: GROUPS[g] ?? g, options: list.map((d) => ({ value: d.key, label: d.label })) }));
}

/** Options for condition fields that hold ids (people, units, processes): their names under the person's access. */
function useLookupOptions(dataset: DatasetInfo | undefined) {
  const lookups = (dataset?.fields ?? []).filter((f) => f.filterable && LOOKUP_TYPES.includes(f.type === "multi" ? f.elementType ?? "" : f.type)).slice(0, 6);
  const results = useQueries({
    queries: lookups.map((f) => ({
      queryKey: ["report-values", dataset!.key, f.key],
      queryFn: () => reportsApi.values(dataset!.key, f.key),
      staleTime: 60_000,
    })),
  });
  return useMemo(() => {
    const map: Record<string, { value: string; label: string }[]> = {};
    lookups.forEach((f, i) => {
      const data = results[i]?.data;
      if (data) map[f.key] = data.map((v) => ({ value: v.value, label: v.label }));
    });
    return map;
  }, [lookups.map((f) => f.key).join(","), results.map((r) => r.dataUpdatedAt).join(",")]);
}

function conditionFields(ds: DatasetInfo | undefined, lookups: Record<string, { value: string; label: string }[]>): FieldDef[] {
  return (ds?.fields ?? [])
    .filter((f) => f.filterable)
    .map((f) => ({
      key: f.key,
      label: f.label,
      type: f.type === "number" ? "number" : f.type === "date" ? "date" : f.type === "bool" ? "bool" : "text",
      options: f.type === "bool" ? [{ value: "true", label: "بله" }, { value: "false", label: "خیر" }] : f.options ?? lookups[f.key] ?? undefined,
    }));
}

const emptySpec = (dataset: string): QuerySpec => ({ dataset, dimensions: [], measures: [{ agg: "count" }], sort: [] });
const DIRS = [{ value: "asc", label: "صعودی" }, { value: "desc", label: "نزولی" }];

/** The editable spec behind every report: what the question was turned into, changeable by hand — figures (measures by
 * groupings) or a list of the rows themselves («فهرست ردیف‌ها»: columns, their order, how the rows are ordered and how many). */
export function Builder({ catalog, spec, onRun, running }: { catalog: Catalog; spec: QuerySpec | null; onRun: (spec: QuerySpec) => void; running?: boolean }) {
  const [s, setS] = useState<QuerySpec>(spec ?? emptySpec(catalog.datasets[0]?.key ?? ""));
  useEffect(() => { if (spec) setS(spec); }, [spec]);
  const ds = catalog.datasets.find((d) => d.key === s.dataset);
  const lookups = useLookupOptions(ds);
  const fields = ds?.fields ?? [];
  const field = (k?: string | null) => fields.find((f) => f.key === k);
  const dimFields = fields.filter((f) => f.dimension || f.type === "date");
  // a masked (sensitive) date cannot bound a time range or be bucketed: that would reveal it
  const dateFields = fields.filter((f) => f.type === "date" && !f.masked);
  const set = (patch: Partial<QuerySpec>) => setS((x) => ({ ...x, ...patch }));
  const list = isList(s);
  const columns = s.dimensions.map((d) => d.field);
  const setColumns = (keys: string[]) => setS((x) => withColumns(x, keys));
  const columnOptions = [...new Set(columns)].map((k) => ({ value: k, label: field(k)?.label ?? k }));
  const sorts = s.sort ?? [];
  const tr = s.timeRange ?? null;
  const preset = tr ? tr.preset ?? (tr.jalaliYear ? "custom" : tr.last ? "last_n" : tr.from || tr.to ? "custom" : null) : null;
  const measureFields = (agg: string): FieldInfo[] => fields.filter((f) => f.aggs.includes(agg) && (agg !== "count" || f.type === "bool"));
  const sortOptions = [
    ...s.measures.map((m, i) => ({ value: `m${i}`, label: `${AGG_NAMES[m.agg]} ${field(m.field)?.label ?? ""}`.trim() })),
    ...s.dimensions.map((d, i) => ({ value: `d${i}`, label: field(d.field)?.label ?? d.field })),
  ];

  return (
    <Card size="small" title="ویرایش دستی گزارش" className="no-print">
      <Row gutter={[16, 12]}>
        <Col xs={24} md={10}>
          <Typography.Text type="secondary">منبع داده</Typography.Text>
          <Select style={{ width: "100%" }} showSearch optionFilterProp="label" value={s.dataset} options={datasetOptions(catalog)}
            onChange={(v) => setS(list ? toList(emptySpec(v), catalog.datasets.find((d) => d.key === v)) : emptySpec(v))} />
          {ds?.description && <Typography.Text type="secondary" style={{ fontSize: 12 }}>{ds.description}</Typography.Text>}
        </Col>
        <Col xs={24} md={7}>
          <Typography.Text type="secondary">خروجی</Typography.Text>
          <Segmented block value={list ? "list" : "figures"} options={[{ value: "figures", label: "سنجه‌ها" }, { value: "list", label: "فهرست ردیف‌ها" }]}
            onChange={(v) => setS(v === "list" ? toList(s, ds) : toAggregate(s, ds))} />
        </Col>
        {!list && (
          <Col xs={24} md={7}>
            <Typography.Text type="secondary">نمودار</Typography.Text>
            <Select style={{ width: "100%" }} allowClear placeholder="انتخاب خودکار" value={s.chart ?? undefined}
              options={Object.entries(CHART_NAMES).map(([value, label]) => ({ value, label }))} onChange={(v) => set({ chart: v ?? null })} />
          </Col>
        )}
      </Row>

      {list ? (
        <>
          <Divider titlePlacement="start" plain>ستون‌ها</Divider>
          {columns.map((key, i) => (
            <Space key={i} wrap style={{ marginBottom: 6 }}>
              <Select style={{ minWidth: 220 }} showSearch optionFilterProp="label" value={key} aria-label="ستون"
                options={fields.map((x) => ({ value: x.key, label: x.label + (x.masked ? " (محرمانه)" : "") }))}
                onChange={(v) => setColumns(columns.map((c, j) => (j === i ? v : c)))} />
              <Button type="text" icon={<ArrowUpOutlined />} aria-label="ستون قبل" title="ستون قبل" disabled={i === 0} onClick={() => setColumns(moveColumn(columns, i, -1))} />
              <Button type="text" icon={<ArrowDownOutlined />} aria-label="ستون بعد" title="ستون بعد" disabled={i === columns.length - 1}
                onClick={() => setColumns(moveColumn(columns, i, 1))} />
              <Button type="text" danger icon={<DeleteOutlined />} aria-label="حذف ستون" onClick={() => setColumns(columns.filter((_, j) => j !== i))} />
            </Space>
          ))}
          {columns.length < MAX_COLUMNS && (
            <Button size="small" icon={<PlusOutlined />} disabled={!fields.length}
              onClick={() => setColumns([...columns, (fields.find((f) => !columns.includes(f.key)) ?? fields[0]).key])}>ستون</Button>
          )}
        </>
      ) : (
        <>
          <Divider titlePlacement="start" plain>بُعدها (تفکیک)</Divider>
          {s.dimensions.map((d, i) => {
            const f = field(d.field);
            return (
              <Space key={i} wrap style={{ marginBottom: 6 }}>
                <Select style={{ minWidth: 200 }} showSearch optionFilterProp="label" value={d.field}
                  options={dimFields.map((x) => ({ value: x.key, label: x.label + (x.masked ? " (محرمانه)" : "") }))}
                  onChange={(v) => set({ dimensions: s.dimensions.map((x, j) => (j === i ? { field: v, bucket: field(v)?.buckets.length ? "jalali_month" : null } : x)) })} />
                {!!f?.buckets.length && (
                  <Select style={{ minWidth: 130 }} value={d.bucket ?? "jalali_month"} options={f.buckets.map((b) => ({ value: b, label: BUCKET_NAMES[b] ?? b }))}
                    onChange={(v) => set({ dimensions: s.dimensions.map((x, j) => (j === i ? { ...x, bucket: v } : x)) })} />
                )}
                <Button type="text" danger icon={<DeleteOutlined />} onClick={() => set({ dimensions: s.dimensions.filter((_, j) => j !== i), sort: [] })} />
              </Space>
            );
          })}
          {s.dimensions.length < 3 && (
            <Button size="small" icon={<PlusOutlined />} disabled={!dimFields.length}
              onClick={() => {
                const f = dimFields.find((x) => !x.highCardinality && !s.dimensions.some((d) => d.field === x.key)) ?? dimFields[0];
                set({ dimensions: [...s.dimensions, { field: f.key, bucket: f.buckets.length ? "jalali_month" : null }] });
              }}>بُعد</Button>
          )}

          <Divider titlePlacement="start" plain>سنجه‌ها</Divider>
          {s.measures.map((m, i) => (
            <Space key={i} wrap style={{ marginBottom: 6 }}>
              <Select style={{ minWidth: 120 }} value={m.agg} options={Object.entries(AGG_NAMES).map(([value, label]) => ({ value, label }))}
                onChange={(agg) => {
                  const keep = m.field && field(m.field)?.aggs.includes(agg) ? m.field : agg === "count" ? null : measureFields(agg)[0]?.key ?? null;
                  set({ measures: s.measures.map((x, j) => (j === i ? { agg, field: keep } : x)) });
                }} />
              <Select style={{ minWidth: 200 }} allowClear={m.agg === "count"} placeholder={m.agg === "count" ? "همهٔ ردیف‌ها" : "فیلد"} value={m.field ?? undefined}
                options={measureFields(m.agg).map((f) => ({ value: f.key, label: f.label }))}
                onChange={(v) => set({ measures: s.measures.map((x, j) => (j === i ? { ...x, field: v ?? null } : x)) })} />
              <Button type="text" danger icon={<DeleteOutlined />} onClick={() => set({ measures: s.measures.filter((_, j) => j !== i), sort: [] })} />
            </Space>
          ))}
          {s.measures.length < 8 && <Button size="small" icon={<PlusOutlined />} onClick={() => set({ measures: [...s.measures, { agg: "count" }] })}>سنجه</Button>}
        </>
      )}

      <Divider titlePlacement="start" plain>فیلترها</Divider>
      <ConditionBuilder fields={conditionFields(ds, lookups)} value={s.filters ?? null} onChange={(c) => set({ filters: c })} />
      {s.dataset && (
        <div style={{ marginTop: 8 }}>
          <Typography.Text type="secondary">جستجوی پیشرفته (RQL)</Typography.Text>
          <RqlInput key={s.dataset} value={s.rql ?? ""} source={{ datasetKey: s.dataset }} style={{ width: "100%" }}
            onChange={(text) => set({ rql: text })} onSubmit={(text) => onRun({ ...s, rql: text.trim() || null })} />
        </div>
      )}

      <Divider titlePlacement="start" plain>بازهٔ زمانی و مقایسه</Divider>
      <Space wrap>
        <Select style={{ minWidth: 160 }} placeholder="فیلد تاریخ" value={tr?.field ?? ds?.defaultTime ?? undefined}
          options={dateFields.map((f) => ({ value: f.key, label: f.label }))}
          onChange={(v) => set({ timeRange: { ...(tr ?? { preset: "this_year" }), field: v === ds?.defaultTime ? null : v } })} />
        <Select style={{ minWidth: 160 }} allowClear placeholder="همهٔ زمان‌ها" value={preset ?? undefined} options={PRESETS}
          onChange={(v) => set({ timeRange: v ? { field: tr?.field ?? null, preset: v, last: v === "last_n" ? tr?.last ?? 30 : null, unit: v === "last_n" ? tr?.unit ?? "day" : null } : null, compare: v ? s.compare : null })} />
        {preset === "last_n" && (
          <>
            <InputNumber min={1} max={3650} value={tr?.last ?? 30} onChange={(v) => set({ timeRange: { ...tr, last: v ?? 30 } })} />
            <Select style={{ width: 90 }} value={tr?.unit ?? "day"} options={[{ value: "day", label: "روز" }, { value: "week", label: "هفته" }, { value: "month", label: "ماه" }, { value: "year", label: "سال" }]}
              onChange={(v) => set({ timeRange: { ...tr, unit: v } })} />
          </>
        )}
        {preset === "custom" && (
          <>
            <span>از</span>
            <div style={{ width: 150 }}><JalaliDateInput value={tr?.from ?? null} onChange={(v) => set({ timeRange: { ...tr, preset: "custom", from: v } })} /></div>
            <span>تا</span>
            <div style={{ width: 150 }}><JalaliDateInput value={tr?.to ?? null} onChange={(v) => set({ timeRange: { ...tr, preset: "custom", to: v } })} /></div>
          </>
        )}
        {!list && (
          <Select style={{ minWidth: 180 }} allowClear placeholder="بدون مقایسه" disabled={!tr} value={s.compare ?? undefined}
            options={[{ value: "previous_period", label: "مقایسه با دورهٔ قبل" }, { value: "previous_year", label: "مقایسه با سال قبل" }]}
            onChange={(v) => set({ compare: v ?? null })} />
        )}
      </Space>

      <Divider titlePlacement="start" plain>{list ? "ترتیب و تعداد ردیف‌ها" : "مرتب‌سازی و تعداد"}</Divider>
      {list ? (
        <>
          {sorts.map((o, i) => (
            <Space key={i} wrap style={{ marginBottom: 6 }}>
              <Select style={{ minWidth: 200 }} value={o.by} options={columnOptions} aria-label="ترتیب بر اساس"
                onChange={(v) => set({ sort: sorts.map((x, j) => (j === i ? { ...x, by: v } : x)) })} />
              <Select style={{ width: 110 }} value={o.dir} options={DIRS} aria-label="جهت ترتیب" onChange={(v) => set({ sort: sorts.map((x, j) => (j === i ? { ...x, dir: v } : x)) })} />
              <Button type="text" danger icon={<DeleteOutlined />} aria-label="حذف ترتیب" onClick={() => set({ sort: sorts.filter((_, j) => j !== i) })} />
            </Space>
          ))}
          <Space wrap>
            {sorts.length < 3 && columns.length > 0 && (
              <Button size="small" icon={<PlusOutlined />}
                onClick={() => set({ sort: [...sorts, { by: columns.find((c) => !sorts.some((o) => o.by === c)) ?? columns[0], dir: "asc" }] })}>ترتیب</Button>
            )}
            <InputNumber min={1} max={5000} placeholder="همهٔ ردیف‌ها" aria-label="حداکثر ردیف" value={s.limit ?? undefined} onChange={(v) => set({ limit: v ?? null })} />
          </Space>
        </>
      ) : (
        <Space wrap>
          <Select style={{ minWidth: 200 }} allowClear placeholder="مرتب‌سازی پیش‌فرض" value={s.sort?.[0]?.by}
            options={sortOptions} onChange={(v) => set({ sort: v ? [{ by: v, dir: s.sort?.[0]?.dir ?? "desc" }] : [] })} />
          <Select style={{ width: 110 }} disabled={!s.sort?.length} value={s.sort?.[0]?.dir ?? "desc"}
            options={[{ value: "desc", label: "نزولی" }, { value: "asc", label: "صعودی" }]}
            onChange={(v) => set({ sort: s.sort?.length ? [{ ...s.sort[0], dir: v }] : [] })} />
          <InputNumber min={1} max={5000} placeholder="همهٔ ردیف‌ها" value={s.limit ?? undefined} onChange={(v) => set({ limit: v ?? null })} />
          <Space size={4}><Switch size="small" checked={!!s.others} onChange={(v) => set({ others: v })} /><span>گروه «سایر» برای بقیه</span></Space>
        </Space>
      )}

      <div style={{ marginTop: 16 }}>
        <Button type="primary" icon={<PlayCircleOutlined />} loading={running} disabled={!s.dataset} onClick={() => onRun({ ...s, rql: s.rql?.trim() || null })}>اجرای گزارش</Button>
      </div>
    </Card>
  );
}
