import { useMemo, useState } from "react";
import { Alert, Button, Card, Checkbox, Drawer, Dropdown, Empty, Input, List, Popconfirm, Radio, Select, Space, Tag, Tooltip, Typography, message } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, EyeOutlined, PlusOutlined, SaveOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { ApiError, errorMessage } from "@/app/api";
import { flattenFields, type FieldComponent, type FormSchema } from "@/components/forms/schema";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import {
  BLOCK_LABELS, PRINT_INDEX, PRINT_SYSTEM, printApi, printKeys, type PrintBlock, type PrintBlockType, type PrintBody, type PrintTemplateInput,
} from "./api";

interface Draft extends PrintTemplateInput {
  id?: string;
}

/** A new template: the record's title, then every field the reader may see (the layout printed when a form has none). */
const blank = (): Draft => ({ name: "", isDefault: false, body: { orientation: "portrait", blocks: [{ type: "heading", text: "{{$title}}" }, { type: "fields" }] } });

const NEW_BLOCK: Record<PrintBlockType, PrintBlock> = {
  heading: { type: "heading", text: "" },
  text: { type: "text", text: "" },
  fields: { type: "fields" },
  repeat: { type: "repeat" },
  divider: { type: "divider" },
  signatures: { type: "signatures", labels: [] },
};

/**
 * The form's print templates (the designer's «قالب‌های چاپ» tab): how its records print as PDF — headings and text with
 * placeholders, its fields, blocks repeated over a grid's rows, signature boxes; one may be the default of «چاپ».
 */
export function PrintTemplates({ formId, schema }: { formId: string; schema: FormSchema }) {
  const list = useQuery({ queryKey: printKeys.templates(formId), queryFn: () => printApi.templates(formId) });
  const [draft, setDraft] = useState<Draft | null>(null);
  return (
    <div style={{ minHeight: 420 }}>
      <Button type="primary" icon={<PlusOutlined />} style={{ marginBottom: 8 }} onClick={() => setDraft(blank())}>قالب تازه</Button>
      {list.error ? <Alert type="error" title={errorMessage(list.error)} /> : (
        <List
          loading={list.isLoading}
          dataSource={list.data ?? []}
          locale={{ emptyText: <Empty description="قالب چاپی ندارد؛ چاپ همهٔ فیلدها را نشان می‌دهد" /> }}
          renderItem={(t) => (
            <List.Item actions={[<a key="design" onClick={() => setDraft({ id: t.id, name: t.name, isDefault: t.isDefault, body: t.body })}>طراحی</a>]}>
              <List.Item.Meta
                title={<Space size={4}>{t.name}{t.isDefault && <Tag color="blue">پیش‌فرض</Tag>}</Space>}
                description={<span className="muted">
                  {faNum(t.body.blocks.length)} بخش · {t.body.orientation === "landscape" ? "افقی" : "عمودی"} · {formatJalali(t.updatedAt, true)}
                </span>}
              />
            </List.Item>
          )}
        />
      )}
      {draft && <TemplateDrawer key={draft.id ?? "new"} formId={formId} schema={schema} draft={draft} onClose={() => setDraft(null)} />}
    </div>
  );
}

/** The messages of the server's checks for one place (`name`, `blocks[2]` with what is under it …). */
const messagesAt = (errors: Record<string, string[]>, at: string) =>
  Object.entries(errors).filter(([k]) => k === at || k.startsWith(`${at}.`)).flatMap(([, v]) => v);

function TemplateDrawer({ formId, schema, draft, onClose }: { formId: string; schema: FormSchema; draft: Draft; onClose: () => void }) {
  const qc = useQueryClient();
  const [value, setValue] = useState<Draft>(draft);
  const [errors, setErrors] = useState<Record<string, string[]>>({});
  const [busy, setBusy] = useState<null | "save" | "preview" | "delete">(null);
  const fields = useMemo(() => flattenFields(schema.components).filter((f) => f.type !== "hidden"), [schema]);
  const blocks = value.body.blocks;
  const setBody = (body: Partial<PrintBody>) => setValue((v) => ({ ...v, body: { ...v.body, ...body } }));
  const setBlocks = (next: PrintBlock[]) => setBody({ blocks: next });

  const failed = (e: unknown) => {
    setErrors(e instanceof ApiError && e.errors ? e.errors : {});
    message.error(errorMessage(e));
  };
  const save = async () => {
    setBusy("save");
    try {
      const input: PrintTemplateInput = { name: value.name, isDefault: value.isDefault, body: value.body };
      if (value.id) await printApi.update(formId, value.id, input);
      else await printApi.create(formId, input);
      message.success("قالب چاپ ذخیره شد.");
      qc.invalidateQueries({ queryKey: printKeys.templates(formId) });
      onClose();
    } catch (e) {
      failed(e);
    } finally {
      setBusy(null);
    }
  };
  const preview = async () => {
    setBusy("preview");
    try {
      await printApi.preview(formId, value.body);
      setErrors({});
    } catch (e) {
      failed(e);
    } finally {
      setBusy(null);
    }
  };
  const remove = async () => {
    setBusy("delete");
    try {
      await printApi.remove(formId, value.id!);
      qc.invalidateQueries({ queryKey: printKeys.templates(formId) });
      onClose();
    } catch (e) {
      failed(e);
    } finally {
      setBusy(null);
    }
  };
  const move = (i: number, by: number) => {
    const next = [...blocks];
    const [b] = next.splice(i, 1);
    next.splice(i + by, 0, b);
    setBlocks(next);
  };
  // what is wrong with the template as a whole (none of its blocks, too many, the page's turn)
  const general = [...messagesAt(errors, "blocks"), ...messagesAt(errors, "orientation")];

  return (
    <Drawer
      open
      title={value.id ? `قالب چاپ «${draft.name}»` : "قالب چاپ تازه"}
      size={720}
      onClose={onClose}
      footer={<Space wrap>
        <Button type="primary" icon={<SaveOutlined />} loading={busy === "save"} onClick={save}>ذخیره</Button>
        <Button icon={<EyeOutlined />} loading={busy === "preview"} onClick={preview}>پیش‌نمایش</Button>
        {value.id && (
          <Popconfirm title="این قالب حذف شود؟" onConfirm={remove}>
            <Button danger icon={<DeleteOutlined />} loading={busy === "delete"}>حذف</Button>
          </Popconfirm>
        )}
      </Space>}
    >
      <Space orientation="vertical" style={{ width: "100%" }} size="middle">
        <div>
          <Input aria-label="نام قالب" placeholder="نام قالب، مانند «نامهٔ تأیید»" value={value.name} maxLength={120}
            status={messagesAt(errors, "name").length ? "error" : undefined} onChange={(e) => setValue({ ...value, name: e.target.value })} />
          <Problems messages={messagesAt(errors, "name")} />
        </div>
        <Space wrap>
          <Radio.Group optionType="button" value={value.body.orientation} onChange={(e) => setBody({ orientation: e.target.value })}
            options={[{ value: "portrait", label: "صفحهٔ عمودی" }, { value: "landscape", label: "صفحهٔ افقی" }]} />
          <Checkbox checked={value.isDefault} onChange={(e) => setValue({ ...value, isDefault: e.target.checked })}>پیش‌فرض چاپ رکوردها</Checkbox>
        </Space>
        {general.length > 0 && <Alert type="error" title={general.join(" ")} />}
        {blocks.map((b, i) => (
          <Card
            key={i}
            size="small"
            title={BLOCK_LABELS[b.type] ?? b.type}
            extra={<Space size={0}>
              <Tooltip title="بالاتر"><Button type="text" size="small" icon={<ArrowUpOutlined />} disabled={i === 0} onClick={() => move(i, -1)} /></Tooltip>
              <Tooltip title="پایین‌تر"><Button type="text" size="small" icon={<ArrowDownOutlined />} disabled={i === blocks.length - 1} onClick={() => move(i, 1)} /></Tooltip>
              <Tooltip title="حذف بخش">
                <Button type="text" size="small" danger icon={<DeleteOutlined />} onClick={() => setBlocks(blocks.filter((_, j) => j !== i))} />
              </Tooltip>
            </Space>}
          >
            <BlockEditor block={b} fields={fields} onChange={(next) => setBlocks(blocks.map((x, j) => (j === i ? next : x)))} />
            <Problems messages={messagesAt(errors, `blocks[${i}]`)} />
          </Card>
        ))}
        <Dropdown trigger={["click"]} menu={{
          items: (Object.keys(BLOCK_LABELS) as PrintBlockType[]).map((t) => ({ key: t, label: BLOCK_LABELS[t], onClick: () => setBlocks([...blocks, { ...NEW_BLOCK[t] }]) })),
        }}>
          <Button icon={<PlusOutlined />}>افزودن بخش</Button>
        </Dropdown>
      </Space>
    </Drawer>
  );
}

function Problems({ messages }: { messages: string[] }) {
  if (messages.length === 0) return null;
  return <div>{messages.map((m, i) => <div key={i}><Typography.Text type="danger">{m}</Typography.Text></div>)}</div>;
}

/** The values a text may name: of the print and the record, the form's fields, and within a repeated block the grid's
 * columns and the row's number. */
function valueOptions(fields: FieldComponent[], grid?: FieldComponent) {
  return [
    ...(grid ? [{ value: PRINT_INDEX, label: "شمارهٔ ردیف" }, ...(grid.components ?? []).map((c) => ({ value: c.key, label: `${grid.label}: ${c.label}` }))] : []),
    ...fields.filter((f) => f.type !== "grid").map((f) => ({ value: f.key, label: f.label })),
    ...PRINT_SYSTEM.map((s) => ({ value: s.key, label: s.label })),
  ];
}

/** A text with its placeholders, and a list to put one more at its end. */
function TextWithValues({ text, multiline, onChange, options, label }: {
  text: string; multiline?: boolean; onChange: (text: string) => void; options: { value: string; label: string }[]; label: string;
}) {
  return (
    <Space orientation="vertical" style={{ width: "100%" }} size={4}>
      {multiline
        ? <Input.TextArea aria-label={label} value={text} autoSize={{ minRows: 2, maxRows: 10 }} onChange={(e) => onChange(e.target.value)} />
        : <Input aria-label={label} value={text} onChange={(e) => onChange(e.target.value)} />}
      <Select size="small" showSearch optionFilterProp="label" value={null} placeholder="درج مقدار…" style={{ minWidth: 220 }} options={options}
        onChange={(key: string) => onChange(`${text}{{${key}}}`)} />
    </Space>
  );
}

function BlockEditor({ block, fields, onChange }: { block: PrintBlock; fields: FieldComponent[]; onChange: (b: PrintBlock) => void }) {
  const fieldOptions = fields.map((f) => ({ value: f.key, label: f.label }));
  switch (block.type) {
    case "heading":
    case "text":
      return <TextWithValues text={block.text ?? ""} multiline={block.type === "text"} label={block.type === "heading" ? "متن عنوان" : "متن"}
        options={valueOptions(fields)} onChange={(text) => onChange({ ...block, text })} />;
    case "fields":
      return (
        <Space orientation="vertical" style={{ width: "100%" }} size={4}>
          <Input aria-label="عنوان بخش" placeholder="عنوان (اختیاری)" value={block.title ?? ""} onChange={(e) => onChange({ ...block, title: e.target.value })} />
          <Select mode="multiple" style={{ width: "100%" }} value={block.fields ?? []} options={fieldOptions} placeholder="همهٔ فیلدهایی که خواننده می‌بیند"
            optionFilterProp="label" onChange={(keys: string[]) => onChange({ ...block, fields: keys })} />
        </Space>
      );
    case "repeat": {
      const grids = fields.filter((f) => f.type === "grid");
      const grid = grids.find((g) => g.key === block.field);
      const asText = block.text !== undefined;
      return (
        <Space orientation="vertical" style={{ width: "100%" }} size={4}>
          <Select style={{ width: "100%" }} value={block.field} placeholder="جدول" options={grids.map((g) => ({ value: g.key, label: g.label }))}
            notFoundContent="این فرم جدول تکرارشونده ندارد" onChange={(field: string) => onChange({ ...block, field, columns: [] })} />
          <Input aria-label="عنوان بخش" placeholder="عنوان (اختیاری)" value={block.title ?? ""} onChange={(e) => onChange({ ...block, title: e.target.value })} />
          <Radio.Group size="small" optionType="button" value={asText ? "text" : "table"}
            options={[{ value: "table", label: "جدول ستون‌ها" }, { value: "text", label: "متنی برای هر ردیف" }]}
            onChange={(e) => onChange(e.target.value === "text" ? { ...block, text: "", columns: [] } : { ...block, text: undefined })} />
          {asText
            ? <TextWithValues text={block.text ?? ""} multiline label="متن هر ردیف" options={valueOptions(fields, grid)} onChange={(text) => onChange({ ...block, text })} />
            : <Select mode="multiple" style={{ width: "100%" }} value={block.columns ?? []} placeholder="همهٔ ستون‌ها" optionFilterProp="label"
                options={(grid?.components ?? []).map((c) => ({ value: c.key, label: c.label }))} onChange={(columns: string[]) => onChange({ ...block, columns })} />}
        </Space>
      );
    }
    case "signatures":
      return (
        <Select mode="tags" style={{ width: "100%" }} value={block.labels ?? []} maxCount={4} open={false} tokenSeparators={["،", ","]}
          placeholder="عنوان هر جای امضا، مانند «امضای متقاضی»" onChange={(labels: string[]) => onChange({ ...block, labels })} />
      );
    default:
      return null;
  }
}
