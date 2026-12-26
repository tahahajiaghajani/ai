// «انتقال به نسخهٔ فعلی فرم» of the bulk menu (upgrade.ts): how many of the records the person reads have each older
// version (counted by the server), a field the current version dropped into one it added, and values for the fields it
// added — one operation (bulk action "upgrade"); each record moves as RecordStore.Upgrade moves one, and the report says
// why one did not.
import { useMemo, useState } from "react";
import { Alert, Form, Modal, Select, Spin, Table, Typography } from "antd";
import { useQuery } from "@tanstack/react-query";
import { errorMessage } from "@/app/api";
import { FormRenderer } from "@/components/forms/FormRenderer";
import type { FieldComponent } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";
import type { FormSummary } from "../api";
import { mappingOf, targetsFor, upgradeApi, upgradeKeys, valuesOf, versionList, versionsText, type FieldMove, type PlanField } from "./upgrade";

export function BulkUpgradeDialog({ form, fields, count, busy, onCancel, onRun }: {
  form: FormSummary;
  /** the current version's fields */
  fields: FieldComponent[];
  count: number;
  busy: boolean;
  onCancel: () => void;
  onRun: (values: { mapping: FieldMove[]; values: Record<string, unknown> }) => void;
}) {
  const plan = useQuery({ queryKey: upgradeKeys.plan(form.id), queryFn: () => upgradeApi.plan(form.id) });
  const p = plan.data;
  const [choice, setChoice] = useState<Record<string, string | undefined>>({});
  const [values, setValues] = useState<Record<string, any>>({});
  const mapping = useMemo(() => mappingOf(choice), [choice]);
  const added = useMemo(() => p?.added ?? [], [p?.added]);
  // the fields the person gives a value for here (one a pair of the mapping fills takes the record's value instead), each
  // alone, without what other fields of a record decide (its conditions); the default is what a record gets without one
  const given = useMemo(() => added.filter((a) => a.editable && !a.computed && !mapping.some((m) => m.to === a.key))
    .map((a) => fields.find((f) => f.key === a.key)).filter((f): f is FieldComponent => !!f), [added, fields, mapping]);
  const schema = useMemo(() => ({
    components: given.map((f) => ({ ...f, visibleIf: undefined, requiredIf: undefined, readOnlyIf: undefined, defaultExpr: undefined, required: false, width: 24 })),
  }), [given]);
  const shown = useMemo(() => {
    const o: Record<string, any> = {};
    for (const f of given) o[f.key] = f.key in values ? values[f.key] : added.find((a) => a.key === f.key)?.default ?? undefined;
    return o;
  }, [given, values, added]);
  // a field a submitted record must have that neither a value, its default nor the mapping fills: such records stay
  const blank = (v: unknown) => v === undefined || v === null || v === "" || (Array.isArray(v) && v.length === 0);
  const missing = added.filter((a) => a.required && !a.computed && !mapping.some((m) => m.to === a.key)
    && blank(given.some((g) => g.key === a.key) ? shown[a.key] : a.default));
  const nothing = !!p && p.versions.length === 0;

  return (
    <Modal open width={760} title={`انتقال به نسخهٔ فعلی فرم — ${faNum(count)} رکورد`} onCancel={onCancel} destroyOnHidden
      okText="انتقال" cancelText="انصراف" confirmLoading={busy} okButtonProps={{ disabled: !p || nothing }}
      onOk={() => onRun({ mapping, values: valuesOf(shown, added, mapping) })}>
      {plan.isLoading && <Spin />}
      {plan.error && <Alert type="error" title={errorMessage(plan.error)} />}
      {p && (
        <Form layout="vertical" component="div">
          {nothing
            ? <Alert type="info" showIcon title="همهٔ رکوردهایی که می‌بینید با نسخهٔ فعلی فرم‌اند." />
            : <Typography.Paragraph>
                نسخهٔ فعلی {faNum(p.current ?? 0)} است؛ از رکوردهایی که می‌بینید: {versionsText(p.versions)}. رکوردهای نسخهٔ فعلی بدون تغییر می‌مانند.
              </Typography.Paragraph>}
          {!nothing && p.dropped.length > 0 && (
            <Form.Item label="فیلدهایی که در نسخهٔ فعلی نیستند">
              <Table size="small" pagination={false} rowKey="key" dataSource={p.dropped}
                columns={[
                  { title: "فیلد", render: (_, f: PlanField) => <>{f.label} <Typography.Text type="secondary">({versionList(f.versions)})</Typography.Text></> },
                  {
                    title: "انتقال به", width: 280,
                    render: (_, f: PlanField) => {
                      const options = targetsFor(f, added, choice);
                      return (
                        <Select style={{ width: "100%" }} allowClear placeholder="فقط در تاریخچه می‌ماند" value={choice[f.key]}
                          disabled={options.length === 0} onChange={(to) => setChoice((c) => ({ ...c, [f.key]: to }))}
                          options={options.map((o) => ({ value: o.key, label: o.label }))} />
                      );
                    },
                  },
                ]} />
            </Form.Item>
          )}
          {!nothing && given.length > 0 && (
            <Form.Item label="مقدار فیلدهای تازه">
              <FormRenderer schema={schema} value={shown} onChange={(d) => setValues((cur) => ({ ...cur, ...d }))}
                formId={form.id} version={p.current ?? undefined} />
            </Form.Item>
          )}
          {!nothing && missing.length > 0 && (
            <Alert type="warning" showIcon
              title={`رکوردهای ثبت‌شده بدون ${missing.map((a) => `«${a.label}»`).join("، ")} منتقل نمی‌شوند.`} />
          )}
        </Form>
      )}
    </Modal>
  );
}
