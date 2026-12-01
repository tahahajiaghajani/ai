// The field-state matrix: rows are the fields of a form, columns are the steps that show it; each cell says
// whether the field is hidden, read-only, editable or required at that step (written to each step's raval config).
import { useMemo, useReducer, useState } from "react";
import { Alert, AutoComplete, Empty, Modal, Select, Spin, Table, Tag } from "antd";
import { readConfig, writeConfig } from "../bpmn/bpmn";
import { useFormFields } from "./PropertiesPanel";

const STATES = [
  { value: "", label: "—" },
  { value: "hidden", label: "پنهان" },
  { value: "readonly", label: "فقط خواندنی" },
  { value: "editable", label: "قابل ویرایش" },
  { value: "required", label: "الزامی" },
];
const COLORS: Record<string, string> = { hidden: "default", readonly: "blue", editable: "green", required: "red" };

export function FieldStateMatrix({ modeler, open, onClose, initialKey }: { modeler: any; open: boolean; onClose: () => void; initialKey?: string }) {
  const [, force] = useReducer((x: number) => x + 1, 0);
  const steps = useMemo(() => {
    if (!modeler || !open) return [];
    return modeler.get("elementRegistry").filter((e: any) => ["bpmn:UserTask", "bpmn:ManualTask", "bpmn:StartEvent"].includes(e.type) && !e.businessObject.eventDefinitions?.length);
  }, [modeler, open]);
  const keys = useMemo(() => [...new Set(steps.map((s: any) => readConfig(s.businessObject).form?.key).filter(Boolean))] as string[], [steps]);
  const [key, setKey] = useState<string | undefined>(initialKey);
  const formKey = key ?? initialKey ?? keys[0];
  const fields = useFormFields(formKey);
  const columns = steps.filter((s: any) => readConfig(s.businessObject).form?.key === formKey);

  const setState = (step: any, field: string, state: string) => {
    const cfg = readConfig(step.businessObject);
    const fs = { ...(cfg.fieldStates ?? {}) };
    if (state) fs[field] = state;
    else delete fs[field];
    writeConfig(modeler, step, { ...cfg, fieldStates: fs });
    force();
  };
  const setDefault = (step: any, state: string) => {
    const cfg = readConfig(step.businessObject);
    writeConfig(modeler, step, { ...cfg, defaultFieldState: state || undefined });
    force();
  };

  return (
    <Modal title="ماتریس وضعیت فیلدها در مراحل" open={open} onCancel={onClose} footer={null} width="90vw" destroyOnHidden>
      <div style={{ marginBottom: 12, display: "flex", gap: 8, alignItems: "center" }}>
        <span>فرم:</span>
        <AutoComplete style={{ width: 260 }} value={formKey} options={keys.map((k) => ({ value: k, label: k }))} onChange={setKey} placeholder="کلید فرم" />
        <span className="muted" style={{ fontSize: 12 }}>«—» یعنی مطابق طراحی فرم یا پیش‌فرض همان مرحله.</span>
      </div>
      {!formKey ? <Empty description="هیچ مرحله‌ای فرم ندارد" /> : fields.isLoading ? <Spin /> : fields.error ? (
        <Alert type="warning" title="فیلدهای این فرم خوانده نشد (فرم منتشر نشده یا ماژول فرم‌ها در دسترس نیست)." />
      ) : !fields.data?.available ? (
        <Alert type="info" title="ماژول فرم‌ها در دسترس نیست؛ وضعیت فیلدها را در هر مرحله با کلید فیلد وارد کنید." />
      ) : columns.length === 0 ? (
        <Empty description="هیچ مرحله‌ای از این فرم استفاده نمی‌کند" />
      ) : (
        <Table
          className="raval-matrix"
          size="small"
          bordered
          pagination={false}
          scroll={{ x: true }}
          rowKey="key"
          dataSource={[{ key: "__default", label: "پیش‌فرض مرحله", type: "", sensitive: false }, ...fields.data.fields]}
          columns={[
            {
              title: "فیلد", dataIndex: "label", fixed: "left", render: (label: string, f: any) => f.key === "__default" ? <b>{label}</b> : (
                <span>{label} <span className="muted ltr" style={{ fontSize: 11 }}>{f.key}</span>{f.sensitive && <Tag color="red" style={{ marginInlineStart: 4 }}>حساس</Tag>}</span>
              ),
            },
            ...columns.map((step: any) => ({
              title: step.businessObject.name || step.id,
              key: step.id,
              render: (_: any, f: any) => {
                const cfg = readConfig(step.businessObject);
                if (f.key === "__default")
                  return <Select size="small" style={{ width: 120 }} value={cfg.defaultFieldState ?? ""} onChange={(s) => setDefault(step, s)} options={STATES.filter((s) => s.value !== "required")} />;
                const v = cfg.fieldStates?.[f.key] ?? "";
                return (
                  <Select size="small" style={{ width: 120 }} value={v} onChange={(s) => setState(step, f.key, s)}
                    options={STATES.map((s) => ({ value: s.value, label: s.value ? <Tag color={COLORS[s.value]}>{s.label}</Tag> : s.label }))} />
                );
              },
            })),
          ]}
        />
      )}
    </Modal>
  );
}
