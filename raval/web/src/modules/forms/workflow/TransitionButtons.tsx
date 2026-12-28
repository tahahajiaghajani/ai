// The record page's transitions: a button for each the person may take now (the server's list, docs/spec/WORK.md §G).
import { useState } from "react";
import { App, Button, Dropdown, Tag } from "antd";
import { DownOutlined } from "@ant-design/icons";
import { api, ApiError } from "@/app/api";
import { fieldByKey, type FieldComponent, type FieldStates, type FormSchema } from "@/components/forms/schema";
import type { FormErrors } from "@/components/forms/FormRenderer";
import { fieldErrors, type RecordItem } from "../api";
import { screenOf, type RecordWorkflowInfo, type StatusInfo, type TransitionInfo } from "./model";
import { TransitionScreen } from "./TransitionScreen";

/** Buttons shown before the others go into «گذارهای دیگر». */
const SHOWN = 3;

/** Why a transition was not taken, each message once (the title repeats the status field's error). */
export function refusalText(e: unknown): string {
  if (e instanceof ApiError) return [...new Set([e.message, ...Object.values(e.errors ?? {}).flat()])].join(" ");
  return e instanceof Error ? e.message : "انجام نشد.";
}

/** The record's status as a coloured tag. */
export function StatusTag({ workflow }: { workflow: { status: string | null; statuses: StatusInfo[] } }) {
  const s = workflow.statuses.find((x) => x.value === workflow.status);
  return s ? <Tag color={s.color ?? undefined}>{s.label}</Tag> : null;
}

/**
 * One button per transition the person may take (the first ones; the rest in a menu). A transition with a screen, or
 * whose required fields are empty, shows them first; it is taken with the board's PATCH (the status and those fields, at
 * the version the page shows): a refusal shows the server's Persian reason, a record changed meanwhile loads again.
 */
export function TransitionButtons({ formId, record, schema, workflow, fieldStates, onDone }: {
  formId: string;
  record: RecordItem;
  schema: FormSchema;
  workflow: RecordWorkflowInfo;
  fieldStates?: FieldStates;
  onDone: () => void;
}) {
  const { message } = App.useApp();
  const [busy, setBusy] = useState<string | null>(null);
  const [asking, setAsking] = useState<{ t: TransitionInfo; fields: FieldComponent[] } | null>(null);

  const take = async (t: TransitionInfo, values: Record<string, unknown> = {}): Promise<FormErrors | null> => {
    setBusy(t.id);
    try {
      await api.patch(`/forms/${formId}/records/${record.id}`, { set: { ...values, [workflow.field]: t.to }, expectedVersion: record.version });
      message.success(`«${t.label}» انجام شد.`);
      setAsking(null);
      onDone();
      return null;
    } catch (e) {
      if (e instanceof ApiError && e.status === 409) {
        message.error("این رکورد را شخص دیگری در این فاصله تغییر داده است؛ نسخهٔ تازه بارگذاری شد.");
        setAsking(null);
        onDone();
        return null;
      }
      // a required field the server refused stays in the dialog; anything else is told
      const fe = fieldErrors(e);
      if (asking && fe && Object.keys(fe).some((k) => asking.fields.some((f) => f.key === k))) return fe;
      message.error(refusalText(e));
      return null;
    } finally {
      setBusy(null);
    }
  };

  const start = (t: TransitionInfo) => {
    const fields = screenOf(t, record.data, (k) => fieldByKey(schema, k));
    if (fields.length) setAsking({ t, fields });
    else void take(t);
  };

  if (workflow.transitions.length === 0) return null;
  const first = workflow.transitions.slice(0, SHOWN);
  const rest = workflow.transitions.slice(SHOWN);
  return (
    <>
      {first.map((t) => (
        <Button key={t.id} loading={busy === t.id} disabled={!!busy && busy !== t.id} onClick={() => start(t)}>{t.label}</Button>
      ))}
      {rest.length > 0 && (
        <Dropdown trigger={["click"]} disabled={!!busy} menu={{ items: rest.map((t) => ({ key: t.id, label: t.label })), onClick: ({ key }) => start(rest.find((t) => t.id === key)!) }}>
          <Button icon={<DownOutlined />} iconPlacement="end">گذارهای دیگر</Button>
        </Dropdown>
      )}
      <TransitionScreen open={!!asking} title={asking?.t.label ?? ""} fields={asking?.fields ?? []} required={asking?.t.require ?? []}
        initial={record.data ?? {}} fieldStates={fieldStates} formId={formId} version={record.formVersion}
        onCancel={() => setAsking(null)} onSubmit={(values) => take(asking!.t, values)} />
    </>
  );
}
