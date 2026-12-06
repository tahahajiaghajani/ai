// The fields a transition requires, asked before it is taken (the record page's buttons, a card dropped on the board).
import { useEffect, useState } from "react";
import { Modal } from "antd";
import { FormRenderer, type FormErrors } from "@/components/forms/FormRenderer";
import type { FieldComponent, FieldStates } from "@/components/forms/schema";
import { isEmptyValue } from "./model";

/** A transition's required fields that are empty, to fill before it is taken. The values go with the move (one PATCH);
 * the server checks them again — what it refuses comes back under the fields. */
export function RequiredFieldsModal({ open, title, fields, initial, fieldStates, formId, version, onCancel, onSubmit }: {
  open: boolean;
  /** the transition's label */
  title: string;
  fields: FieldComponent[];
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
  // each field alone: its conditions (shown if, read-only if) speak of the whole record, which is not here
  const shown = fields.map((f) => ({ ...f, required: true, visibleIf: undefined, readOnlyIf: undefined, requiredIf: undefined }));

  const ok = async () => {
    const missing: FormErrors = {};
    for (const f of shown) if (isEmptyValue(values[f.key])) missing[f.key] = `برای «${title}»، «${f.label}» را پر کنید.`;
    setErrors(missing);
    if (Object.keys(missing).length) return;
    setBusy(true);
    try {
      const refused = await onSubmit(Object.fromEntries(shown.map((f) => [f.key, values[f.key]])));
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
