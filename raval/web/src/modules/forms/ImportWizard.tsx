import { useState } from "react";
import { Alert, Button, Checkbox, Modal, Result, Select, Space, Spin, Steps, Table, Tag, Typography, Upload, message } from "antd";
import { DownloadOutlined, InboxOutlined } from "@ant-design/icons";
import { api, errorMessage } from "@/app/api";
import { faNum } from "@/lib/persian";

interface Preview {
  headers: string[];
  sample: (string | null)[][];
  rowCount: number;
  mapping: Record<string, string | null>;
  fields: { key: string; label: string; type: string; required: boolean }[];
}

interface ImportResult {
  total: number;
  valid: number;
  failed: number;
  imported: number;
  committed: boolean;
  errors: { row: number; errors: Record<string, string> }[];
}

/** Excel/CSV import: upload → map columns to fields → check (dry run with per-row errors) → import. */
export function ImportWizard({ formId, open, onClose }: { formId: string; open: boolean; onClose: (changed: boolean) => void }) {
  const [step, setStep] = useState(0);
  const [blobId, setBlobId] = useState<string>();
  const [preview, setPreview] = useState<Preview>();
  const [mapping, setMapping] = useState<Record<string, string | null>>({});
  const [check, setCheck] = useState<ImportResult>();
  const [skipInvalid, setSkipInvalid] = useState(true);
  const [busy, setBusy] = useState(false);
  const [done, setDone] = useState<ImportResult>();

  const upload = async (file: File) => {
    setBusy(true);
    try {
      const [up] = await api.upload([file]);
      const p = await api.post<Preview>(`/forms/${formId}/import/preview`, { blobId: up.id });
      setBlobId(up.id);
      setPreview(p);
      setMapping(p.mapping);
      setStep(1);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const run = async (commit: boolean) => {
    setBusy(true);
    try {
      const r = await api.post<ImportResult>(`/forms/${formId}/import`, { blobId, mapping, commit, skipInvalid });
      if (commit) { setDone(r); setStep(3); } else { setCheck(r); setStep(2); }
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const labelOf = (key: string) => preview?.fields.find((f) => f.key === key)?.label ?? key;
  const missingRequired = (preview?.fields ?? []).filter((f) => f.required && !Object.values(mapping).includes(f.key));

  return (
    <Modal title="ورود از اکسل یا CSV" open={open} width={860} onCancel={() => onClose(!!done?.committed)} footer={null} destroyOnHidden>
      <Steps size="small" current={step} style={{ marginBottom: 16 }} items={[{ title: "فایل" }, { title: "تطبیق ستون‌ها" }, { title: "بررسی" }, { title: "پایان" }]} />
      <Spin spinning={busy}>
        {step === 0 && (
          <>
            <Upload.Dragger accept=".xlsx,.csv" showUploadList={false} customRequest={({ file }) => upload(file as File)}>
              <p className="ant-upload-drag-icon"><InboxOutlined /></p>
              <p>فایل اکسل (xlsx) یا CSV را اینجا بکشید یا انتخاب کنید</p>
              <p className="muted">ردیف نخست عنوان ستون‌هاست؛ حداکثر ۵٬۰۰۰ ردیف</p>
            </Upload.Dragger>
            <Button type="link" icon={<DownloadOutlined />} href={`/api/forms/${formId}/import/template`} target="_blank" style={{ marginTop: 8 }}>دریافت فایل نمونه</Button>
          </>
        )}
        {step === 1 && preview && (
          <>
            <Typography.Paragraph>{faNum(preview.rowCount)} ردیف پیدا شد. هر ستون فایل را به یک فیلد فرم وصل کنید.</Typography.Paragraph>
            <Table
              size="small"
              rowKey="header"
              pagination={false}
              dataSource={preview.headers.map((h, i) => ({ header: h, sample: preview.sample.map((r) => r[i]).filter(Boolean).slice(0, 3).join("، ") }))}
              columns={[
                { title: "ستون فایل", dataIndex: "header" },
                { title: "نمونه", dataIndex: "sample", render: (v) => <span className="muted">{v}</span> },
                {
                  title: "فیلد فرم",
                  width: 260,
                  render: (_, r: any) => (
                    <Select allowClear style={{ width: "100%" }} placeholder="(نادیده)" value={mapping[r.header] ?? undefined}
                      onChange={(v) => setMapping({ ...mapping, [r.header]: v ?? null })}
                      options={preview.fields.map((f) => ({ value: f.key, label: f.label + (f.required ? " *" : ""), disabled: Object.entries(mapping).some(([h, k]) => k === f.key && h !== r.header) }))} />
                  ),
                },
              ]}
            />
            {missingRequired.length > 0 && <Alert type="warning" showIcon style={{ marginTop: 12 }} title={`فیلدهای الزامی بدون ستون: ${missingRequired.map((f) => f.label).join("، ")}`} />}
            <Space style={{ marginTop: 12 }}>
              <Button onClick={() => setStep(0)}>فایل دیگر</Button>
              <Button type="primary" onClick={() => run(false)}>بررسی</Button>
            </Space>
          </>
        )}
        {step === 2 && check && (
          <>
            <Space style={{ marginBottom: 12 }}>
              <Tag color="green">درست: {faNum(check.valid)}</Tag>
              <Tag color={check.failed ? "red" : "default"}>خطادار: {faNum(check.failed)}</Tag>
            </Space>
            {check.errors.length > 0 && (
              <Table
                size="small"
                rowKey="row"
                pagination={{ pageSize: 8 }}
                dataSource={check.errors}
                columns={[
                  { title: "ردیف", dataIndex: "row", width: 70, render: (v) => faNum(v) },
                  { title: "خطا", render: (_, e) => <Space orientation="vertical" size={0}>{Object.entries(e.errors).map(([k, m]) => <span key={k}><b>{k === "_" ? "" : labelOf(k) + ": "}</b>{m}</span>)}</Space> },
                ]}
              />
            )}
            {check.failed > 0 && <Checkbox checked={skipInvalid} onChange={(e) => setSkipInvalid(e.target.checked)}>ردیف‌های خطادار نادیده گرفته و بقیه وارد شوند</Checkbox>}
            <Space style={{ marginTop: 12, display: "flex" }}>
              <Button onClick={() => setStep(1)}>اصلاح تطبیق</Button>
              <Button type="primary" disabled={check.valid === 0 || (check.failed > 0 && !skipInvalid)} onClick={() => run(true)}>ورود {faNum(check.valid)} ردیف</Button>
            </Space>
          </>
        )}
        {step === 3 && done && (
          <Result status={done.committed ? "success" : "warning"}
            title={done.committed ? `${faNum(done.imported)} ردیف وارد شد` : "چیزی وارد نشد"}
            subTitle={done.failed ? `${faNum(done.failed)} ردیف خطادار وارد نشد.` : undefined}
            extra={<Button type="primary" onClick={() => onClose(done.committed)}>بستن</Button>} />
        )}
      </Spin>
    </Modal>
  );
}
