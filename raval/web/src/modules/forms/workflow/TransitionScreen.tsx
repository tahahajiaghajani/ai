// A transition's screen, shown before it is taken (the record page's buttons, a card moved on the board): the fields of
// its screen and the required fields the record leaves empty (model.screenOf).
import { useEffect, useState } from "react";
import { Modal } from "antd";
import { FormRenderer, type FormErrors } from "@/components/forms/FormRenderer";
import type { FieldComponent, FieldStates } from "@/components/forms/schema";
import { isEmptyValue } from "./model";

/** The fields to fill or change with a transition, the required ones marked and checked. The values filled or changed go
 * with the move (one PATCH); the server checks them again — what it refuses comes back under the fields. */
export function TransitionScreen({ open, title, fields, required, initial, fieldStates, formId, version, onCancel, onSubmit }: {
  open: boolean;
  /** the transition's label */
  title: string;
  fields: FieldComponent[];
  /** the transition's required fields (its validators) */
  required: string[];
  initial: Record<string, unknown>;
  fieldStates?: FieldStates;
  formId: string;
  version?: number;
  onCancel: () => void;
  /** takes the transition with the values; field errors keep the dialog open */
  onSubmit: (values: Record<string, unknown>) => Promise<FormErrors | null | void>;
}) {
  const [values, setValues] = useState<Record<string, unknown>>({});
  const [errors, setErrors] = useState<FormErrors>({});
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    if (!open) return;
    setValues(Object.fromEntries(fields.map((f) => [f.key, initial[f.key]])));
    setErrors({});
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open]);
  // each field alone: its conditions (shown if, read-only if) speak of the whole record, which is not here — the server
  // decided them on it, leaving out of the screen the fields they lock in the transition's state (TransitionInfo)
  const shown = fields.map((f) => ({ ...f, required: required.includes(f.key), visibleIf: undefined, readOnlyIf: undefined, requiredIf: undefined }));

  const ok = async () => {
    const missing: FormErrors = {};
    for (const f of shown) if (f.required && isEmptyValue(values[f.key])) missing[f.key] = `برای «${title}»، «${f.label}» را پر کنید.`;
    setErrors(missing);
    if (Object.keys(missing).length) return;
    setBusy(true);
    try {
      // what the person filled or changed (a field shown as it is stays as it is)
      const same = (k: string) => JSON.stringify(values[k] ?? null) === JSON.stringify(initial[k] ?? null);
      const refused = await onSubmit(Object.fromEntries(shown.filter((f) => !same(f.key)).map((f) => [f.key, values[f.key]])));
      if (refused) setErrors(refused);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal title={`«${title}»`} open={open} onCancel={onCancel} onOk={ok} okText={title} cancelText="انصراف" confirmLoading={busy} destroyOnHidden>
      <FormRenderer schema={{ components: shown }} value={values as Record<string, any>} onChange={setValues} errors={errors}
        fieldStates={fieldStates} formId={formId} version={version} />
    </Modal>
  );
}
