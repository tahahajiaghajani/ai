// A record of an older version of its form on the record page (upgrade.ts): the note that says so, the form the page edits
// it on — the current version's when the form's settings save edits under it, or when the person chose to — and the
// dialog that moves it: a field the current version dropped into one it added (same kind of value), values for the fields
// it added, the current version's rules checked first.
import { useEffect, useMemo, useState } from "react";
import { Alert, Button, Empty, Modal, Select, Space, Spin, Table, Typography, message } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { ApiError, errorMessage } from "@/app/api";
import { FormRenderer, validateForm, type FormErrors } from "@/components/forms/FormRenderer";
import { useFormContext } from "@/components/forms/context";
import { formatValue } from "@/components/forms/format";
import { fieldByKey, flattenFields, type FieldStates, type FormSchema } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";
import { fieldErrors, type RecordView } from "../api";
import {
  mappingOf, moveStates, targetsFor, upgradeApi, upgradeKeys, upgradeNote, valuesOf, VERSION_CHANGED, type VersionField,
} from "./upgrade";

/** What the record page edits: the form, its rules for the person and the version the save names. */
export interface EditTarget {
  schema: FormSchema;
  fieldAccess: FieldStates;
  masked: string[];
  /** the form version the page edits the record on (sent with the save: RecordInput.formVersion) */
  formVersion: number;
  /** the record as the current version holds it, once read (the page edits it from there) */
  data?: Record<string, any>;
  /** the save moves the record to the current version */
  moving: boolean;
  loading: boolean;
  /** edit it on the current version (the move dialog's way to fix what the current version's rules find) */
  editOnCurrent: () => void;
}

/**
 * The form the record page edits the record on. A record of an older version is edited on the current version when the
 * form's settings save edits under it (`upgrade.onEdit`) or the person chose to: then the record as it would move, read for
 * them, is what they change, and the save names the current version — the server refuses it (409) when a newer one came
 * meanwhile. Otherwise the record's own version, named too, so a version published while they edit does not move it.
 */
export function useEditTarget(formId: string | undefined, recordId: string | undefined, view: RecordView | undefined, editing: boolean): EditTarget | null {
  const [chosen, setChosen] = useState(false);
  useEffect(() => { if (!editing) setChosen(false); }, [editing]);
  const info = view?.upgrade;
  const wanted = !!view && editing && !!info && (info.onEdit || (chosen && info.canMove));
  const preview = useQuery({
    queryKey: [...upgradeKeys.preview(formId ?? "", recordId ?? ""), view?.record.version],
    queryFn: () => upgradeApi.preview(formId!, recordId!),
    enabled: wanted && !!formId && !!recordId,
  });
  const p = preview.data;
  return useMemo(() => {
    if (!view) return null;
    const own: EditTarget = {
      schema: view.schema, fieldAccess: view.fieldAccess, masked: view.masked, formVersion: view.record.formVersion,
      moving: false, loading: false, editOnCurrent: () => setChosen(true),
    };
    if (!wanted) return own;
    if (!p) return { ...own, loading: preview.isLoading };
    if (p.upToDate || !p.canMove || !p.schema) return own;
    return { ...own, schema: p.schema, fieldAccess: p.fieldAccess ?? {}, masked: p.masked ?? [], formVersion: p.to, data: p.data ?? {}, moving: true };
  }, [view, wanted, p, preview.isLoading]);
}

/** The note on a record of an older version, with the way to move it. */
export function UpgradeNotice({ formId, view, editing, target, onMoved, onEditCurrent }: {
  formId: string;
  view: RecordView;
  editing: boolean;
  target: EditTarget;
  onMoved: () => void;
  onEditCurrent: () => void;
}) {
  const [open, setOpen] = useState(false);
  const info = view.upgrade;
  if (!info) return null;
  const r = view.record;
  return (
    <>
      <Alert type="info" showIcon style={{ marginBottom: 12 }}
        title={upgradeNote(info, editing, target.moving)}
        description={r.processInstanceId ? "رکورد متصل به پرونده با نسخهٔ خود می‌ماند." : undefined}
        action={!editing && info.canMove && !r.deletedAt ? <Button size="small" onClick={() => setOpen(true)}>انتقال به نسخهٔ فعلی</Button> : undefined} />
      {open && (
        <MoveDialog formId={formId} view={view} onClose={() => setOpen(false)}
          onMoved={() => { setOpen(false); onMoved(); }}
          onEditCurrent={() => { setOpen(false); onEditCurrent(); }} />
      )}
    </>
  );
}

const flat = (errors?: Record<string, string[]>): FormErrors =>
  Object.fromEntries(Object.entries(errors ?? {}).map(([k, v]) => [k, v[0] ?? ""]));

/** Moves the record to the current version: as the preview shows it, with the mapping and the values the person gives. */
export function MoveDialog({ formId, view, onClose, onMoved, onEditCurrent }: {
  formId: string;
  view: RecordView;
  onClose: () => void;
  onMoved: () => void;
  onEditCurrent: () => void;
}) {
  const qc = useQueryClient();
  const r = view.record;
  const preview = useQuery({
    queryKey: [...upgradeKeys.preview(formId, r.id), r.version],
    queryFn: () => upgradeApi.preview(formId, r.id),
  });
  const p = preview.data;
  const [choice, setChoice] = useState<Record<string, string | undefined>>({});
  const [data, setData] = useState<Record<string, any>>({});
  const [errors, setErrors] = useState<FormErrors>({});
  const [problems, setProblems] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const { context } = useFormContext(p?.schema);
  useEffect(() => {
    if (!p) return;
    setData(p.data ?? {});
    setErrors(flat(p.errors));
  }, [p]);

  const keys = useMemo(() => (p?.schema ? flattenFields(p.schema.components).map((f) => f.key) : []), [p?.schema]);
  const mapping = useMemo(() => mappingOf(choice), [choice]);
  const added = useMemo(() => p?.added ?? [], [p?.added]);
  const states = useMemo(() => moveStates(keys, added, mapping, p?.fieldAccess), [keys, added, mapping, p?.fieldAccess]);
  // what the current version's rules find in fields the dialog takes no value for (the server's check of the record as it
  // would move): an edit on the current version fixes them
  const blocked = useMemo(() => Object.entries(flat(p?.errors)).filter(([k]) => {
    const top = k.split(".")[0];
    return states[top] === "readonly" && !mapping.some((m) => m.to === top);
  }), [p?.errors, states, mapping]);
  const refused = Object.values(p?.refused ?? {}).flat();

  const pick = (from: VersionField, to: string | undefined) => {
    const before = choice[from.key];
    setChoice((c) => ({ ...c, [from.key]: to }));
    setData((d) => {
      const next = { ...d };
      // a field freed goes back to what the move gives it; the one chosen shows the value it will carry
      if (before) next[before] = p?.data?.[before];
      if (to) next[to] = r.data[from.key];
      return next;
    });
    setErrors((e) => Object.fromEntries(Object.entries(e).filter(([k]) => k !== to && k !== before)));
  };

  const ok = async () => {
    if (!p?.schema) return;
    setProblems([]);
    if (r.status !== "draft") {
      const errs = validateForm(p.schema, data, states, { skip: [...(p.masked ?? []), ...mapping.map((m) => m.to)], context });
      setErrors(errs);
      if (Object.keys(errs).length) {
        message.error(`${faNum(Object.keys(errs).length)} مورد نیاز به اصلاح دارد.`);
        return;
      }
    }
    setBusy(true);
    try {
      const res = await upgradeApi.move(formId, r.id, {
        mapping, values: valuesOf(data, added, mapping, p.fieldAccess), version: r.version, formVersion: p.to,
      });
      message.success(`رکورد به نسخهٔ ${faNum(res.formVersion)} فرم منتقل شد.`);
      onMoved();
    } catch (e) {
      if (e instanceof ApiError && e.status === 409) {
        message.error(e.code === VERSION_CHANGED
          ? "در این فاصله نسخهٔ تازه‌تری از فرم منتشر شده است؛ رکورد را دوباره بررسی کنید."
          : e.code === "in_case" ? e.message : "این رکورد در این فاصله تغییر کرده است؛ آن را دوباره بررسی کنید.");
        await qc.invalidateQueries({ queryKey: upgradeKeys.preview(formId, r.id) });
        onMoved();
        return;
      }
      const fe = fieldErrors(e);
      if (fe && e instanceof ApiError) {
        setErrors(fe);
        // what concerns a field the form does not show (a field of the record's version in the mapping, or one hidden)
        setProblems(Object.entries(fe).filter(([k]) => !keys.includes(k.split(".")[0])).map(([, m]) => m));
        message.error(e.message);
      } else message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const oldText = (key: string) => {
    const text = formatValue(fieldByKey(view.schema, key), r.data[key]);
    return text === "" ? <span className="muted">(خالی)</span> : <span className={view.masked.includes(key) ? "ltr muted" : undefined}>{text}</span>;
  };

  return (
    <Modal open width={900} title={p ? `انتقال به نسخهٔ ${faNum(p.to)} فرم` : "انتقال به نسخهٔ فعلی فرم"} onCancel={onClose} destroyOnHidden
      footer={[
        <Button key="cancel" onClick={onClose}>انصراف</Button>,
        p?.canMove && <Button key="edit" onClick={onEditCurrent}>ویرایش با نسخهٔ فعلی</Button>,
        <Button key="ok" type="primary" loading={busy} disabled={!p?.canMove} onClick={ok}>انتقال</Button>,
      ]}>
      {preview.isLoading && <Spin />}
      {preview.error && <Alert type="error" title={errorMessage(preview.error)} />}
      {p?.upToDate && <Empty description="این رکورد با نسخهٔ فعلی فرم است." />}
      {p && !p.upToDate && (
        <Space orientation="vertical" style={{ width: "100%" }} size="middle">
          {refused.length > 0 && <Alert type="error" showIcon title="این رکورد را نمی‌توانید منتقل کنید." description={refused.join(" ")} />}
          {problems.length > 0 && <Alert type="error" showIcon title={problems.join(" ")} />}
          {blocked.length > 0 && (
            <Alert type="warning" showIcon title="قواعد نسخهٔ فعلی در این رکورد مواردی می‌یابند که با «ویرایش با نسخهٔ فعلی» اصلاح می‌شوند."
              description={blocked.map(([k, m]) => `«${fieldByKey(p.schema!, k.split(".")[0])?.label ?? k}»: ${m}`).join(" ")} />
          )}
          {(p.dropped?.length ?? 0) > 0 && (
            <>
              <Typography.Text strong>فیلدهایی که در نسخهٔ فعلی نیستند</Typography.Text>
              <Table size="small" pagination={false} rowKey="key" dataSource={p.dropped}
                columns={[
                  { title: "فیلد", dataIndex: "label", width: 180 },
                  { title: "مقدار", render: (_, f: VersionField) => oldText(f.key) },
                  {
                    title: "انتقال به", width: 260,
                    render: (_, f: VersionField) => {
                      const options = targetsFor(f, added.map((a) => ({ ...a, editable: p.fieldAccess?.[a.key] !== "readonly" })), choice);
                      return (
                        <Select style={{ width: "100%" }} allowClear placeholder="فقط در تاریخچه می‌ماند" value={choice[f.key]}
                          disabled={!p.canMove || options.length === 0} onChange={(to) => pick(f, to)}
                          options={options.map((o) => ({ value: o.key, label: o.label }))} />
                      );
                    },
                  },
                ]} />
            </>
          )}
          <FormRenderer schema={p.schema!} value={data} onChange={setData} errors={errors} fieldStates={states} masked={p.masked}
            formId={formId} version={p.to} />
        </Space>
      )}
    </Modal>
  );
}
