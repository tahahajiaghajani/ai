// The «عملیات گروهی» menu of the records table and the board: the actions on the chosen records, each with its dialog,
// sent as one operation (bulk.ts). The menu offers what the person's rights on the form allow; the server decides again
// for every record and reports why one was not changed.
import { useMemo, useState } from "react";
import { Alert, Button, Dropdown, Form, Input, Modal, Select, Typography, message, type MenuProps } from "antd";
import {
  CheckSquareOutlined, CommentOutlined, DeleteOutlined, DownloadOutlined, DownOutlined, EditOutlined, EyeInvisibleOutlined, EyeOutlined,
  SyncOutlined, UserSwitchOutlined,
} from "@ant-design/icons";
import { errorMessage } from "@/app/api";
import { checkType, FormRenderer } from "@/components/forms/FormRenderer";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { COMPUTED_TYPES, FILE_TYPES, NON_VALUE_TYPES, STATUS_LABELS, type FieldComponent } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";
import { can, type FormSummary } from "../api";
import { BulkUpgradeDialog } from "../upgrade/BulkUpgradeDialog";
import {
  bulkBody, exportSelection, selectionSize, startBulk, type BulkAction, type BulkExtra, type BulkOp, type BulkQuery, type BulkSelection,
} from "./bulk";

/** Fields a bulk change may set (the server refuses the others: BulkOps.CheckSet). */
export const settableFields = (fields: FieldComponent[]) =>
  fields.filter((f) => !COMPUTED_TYPES.includes(f.type) && !FILE_TYPES.includes(f.type) && !NON_VALUE_TYPES.includes(f.type) && !["grid", "hidden"].includes(f.type));

/** Statuses a bulk change may give: a submitted record does not go back to draft. */
const STATUSES = Object.entries(STATUS_LABELS).filter(([value]) => value !== "draft").map(([value, label]) => ({ value, label }));

type Dialog = "field" | "status" | "owner" | "comment" | "delete";

export function BulkMenu({ form, fields, selection, query, onStarted, extra }: {
  form: FormSummary;
  fields: FieldComponent[];
  selection: BulkSelection;
  /** the page's query: an export of chosen rows keeps its view's columns and sort */
  query: BulkQuery;
  onStarted: (op: BulkOp) => void;
  /** items of the caller at the top of the menu (the board's «انتقال به») */
  extra?: MenuProps["items"];
}) {
  const [dialog, setDialog] = useState<Dialog | "upgrade" | null>(null);
  const [busy, setBusy] = useState(false);
  const n = selectionSize(selection);

  const run = async (action: BulkAction, values: BulkExtra = {}) => {
    setBusy(true);
    try {
      const op = await startBulk(form.id, bulkBody(selection, action, values));
      setDialog(null);
      onStarted(op);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };
  const download = async (format: "xlsx" | "csv") => {
    try {
      await exportSelection(form.id, selection, query, format);
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  const items = [
    ...(extra ?? []),
    ...(extra?.length ? [{ type: "divider" as const }] : []),
    can(form, "edit") && settableFields(fields).length > 0 && { key: "field", icon: <EditOutlined />, label: "تغییر فیلد…", onClick: () => setDialog("field") },
    can(form, "edit") && { key: "status", icon: <CheckSquareOutlined />, label: "تغییر وضعیت…", onClick: () => setDialog("status") },
    can(form, "edit") && (form.currentVersion ?? 0) > 1
      && { key: "upgrade", icon: <SyncOutlined />, label: "انتقال به نسخهٔ فعلی فرم…", onClick: () => setDialog("upgrade") },
    can(form, "manage_lists") && { key: "owner", icon: <UserSwitchOutlined />, label: "تغییر مالک…", onClick: () => setDialog("owner") },
    can(form, "comment") && { key: "comment", icon: <CommentOutlined />, label: "افزودن نظر…", onClick: () => setDialog("comment") },
    { key: "watch", icon: <EyeOutlined />, label: "دنبال کردن", onClick: () => void run("watch") },
    { key: "unwatch", icon: <EyeInvisibleOutlined />, label: "دنبال نکردن", onClick: () => void run("unwatch") },
    can(form, "export") && { key: "xlsx", icon: <DownloadOutlined />, label: "خروجی اکسل", onClick: () => void download("xlsx") },
    can(form, "export") && { key: "csv", icon: <DownloadOutlined />, label: "خروجی CSV", onClick: () => void download("csv") },
    can(form, "delete") && { type: "divider" as const },
    can(form, "delete") && { key: "delete", icon: <DeleteOutlined />, danger: true, label: "حذف…", onClick: () => setDialog("delete") },
  ].filter(Boolean) as MenuProps["items"];

  return (
    <>
      <Dropdown menu={{ items }} trigger={["click"]} disabled={busy}>
        <Button loading={busy}>عملیات گروهی <DownOutlined /></Button>
      </Dropdown>
      {dialog === "upgrade" && (
        <BulkUpgradeDialog form={form} fields={fields} count={n} busy={busy} onCancel={() => setDialog(null)} onRun={(values) => run("upgrade", values)} />
      )}
      {dialog && dialog !== "upgrade" && (
        <BulkDialog kind={dialog} count={n} form={form} fields={fields} busy={busy} onCancel={() => setDialog(null)}
          onRun={(action, values) => run(action, values)} />
      )}
    </>
  );
}

const TITLES: Record<Dialog, string> = { field: "تغییر فیلد", status: "تغییر وضعیت", owner: "تغییر مالک", comment: "افزودن نظر", delete: "حذف" };

function BulkDialog({ kind, count, form, fields, busy, onCancel, onRun }: {
  kind: Dialog;
  count: number;
  form: FormSummary;
  fields: FieldComponent[];
  busy: boolean;
  onCancel: () => void;
  onRun: (action: BulkAction, values: { set?: Record<string, unknown>; comment?: string }) => void;
}) {
  const settable = useMemo(() => settableFields(fields), [fields]);
  const [key, setKey] = useState<string | undefined>(settable[0]?.key);
  const [value, setValue] = useState<unknown>(null);
  const [status, setStatus] = useState<string>("submitted");
  const [owner, setOwner] = useState<Principal | null>(null);
  const [comment, setComment] = useState("");
  const [error, setError] = useState<string | null>(null);
  const field = settable.find((f) => f.key === key);
  // the field alone, as the form shows it, without what other fields of a record decide (its conditions and default)
  const schema = useMemo(() => ({
    components: field ? [{ ...field, visibleIf: undefined, requiredIf: undefined, readOnlyIf: undefined, required: false, default: undefined, width: 24 }] : [],
  }), [field]);
  const blank = (v: unknown) => v === null || v === undefined || v === "" || (Array.isArray(v) && v.length === 0);

  const ok = () => {
    setError(null);
    switch (kind) {
      case "field": {
        if (!field) return;
        const problem = blank(value) ? null : checkType(field, value);
        if (problem) { setError(`«${field.label}»: ${problem}`); return; }
        onRun("set", { set: { [field.key]: blank(value) ? null : value } });
        return;
      }
      case "status": onRun("set", { set: { $status: status } }); return;
      case "owner":
        if (!owner?.id) { setError("مالک تازه را انتخاب کنید."); return; }
        onRun("set", { set: { $owner: owner.id } });
        return;
      case "comment":
        if (!comment.trim()) { setError("متن نظر خالی است."); return; }
        onRun("comment", { comment: comment.trim() });
        return;
      case "delete": onRun("delete", {}); return;
    }
  };

  return (
    <Modal open title={`${TITLES[kind]} — ${faNum(count)} رکورد`} onCancel={onCancel} onOk={ok} confirmLoading={busy} destroyOnHidden
      okText={kind === "delete" ? "حذف" : "اعمال"} okButtonProps={{ danger: kind === "delete" }} cancelText="انصراف">
      {kind === "field" && (
        <Form layout="vertical" component="div">
          <Form.Item label="فیلد">
            <Select value={key} onChange={(k) => { setKey(k); setValue(null); setError(null); }} showSearch optionFilterProp="label"
              options={settable.map((f) => ({ value: f.key, label: f.label }))} />
          </Form.Item>
          {field && <FormRenderer schema={schema} value={{ [field.key]: value }} onChange={(d) => setValue(d[field.key] ?? null)}
            formId={form.id} version={form.currentVersion ?? undefined} />}
          <Typography.Text type="secondary">خالی گذاشتن مقدار، فیلد را در رکوردها پاک می‌کند.</Typography.Text>
        </Form>
      )}
      {kind === "status" && (
        <Form layout="vertical" component="div">
          <Form.Item label="وضعیت تازه"><Select value={status} onChange={setStatus} options={STATUSES} /></Form.Item>
        </Form>
      )}
      {kind === "owner" && (
        <Form layout="vertical" component="div">
          <Form.Item label="مالک تازه">
            <PrincipalPicker types={["user"]} value={owner} onChange={setOwner} placeholder="جستجوی کاربر" style={{ width: "100%" }} />
          </Form.Item>
        </Form>
      )}
      {kind === "comment" && (
        <Input.TextArea rows={4} maxLength={4000} showCount value={comment} onChange={(e) => setComment(e.target.value)}
          placeholder="این نظر روی همهٔ رکوردهای انتخاب‌شده ثبت می‌شود." />
      )}
      {kind === "delete" && <Typography.Paragraph>{faNum(count)} رکورد به سطل بازیافت می‌رود.</Typography.Paragraph>}
      {error && <Alert type="error" showIcon style={{ marginTop: 12 }} title={error} />}
    </Modal>
  );
}
