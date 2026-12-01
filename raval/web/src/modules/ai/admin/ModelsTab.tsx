import { useState } from "react";
import { Alert, Button, Card, Form, Input, Modal, Popconfirm, Progress, Select, Space, Spin, Switch, Table, Tag, Tooltip, Typography, message } from "antd";
import { CheckCircleOutlined, CloudUploadOutlined, DeleteOutlined, EditOutlined, SafetyCertificateOutlined, SearchOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, ApiError, errorMessage } from "@/app/api";
import { formatJalali } from "@/lib/jalali";
import { CAPABILITY_LABELS, TIER_LABELS, bytesText } from "../labels";
import type { ModelEntry, ModelFile, ModelRole, ModelsResponse } from "../types";

const ROLE_OPTIONS = (Object.keys(CAPABILITY_LABELS) as ModelRole[]).map((r) => ({ value: r, label: CAPABILITY_LABELS[r] }));
const STATUS: Record<string, { label: string; color: string }> = {
  ok: { label: "سالم", color: "green" },
  unverified: { label: "بررسی‌نشده", color: "default" },
  hashing: { label: "در حال محاسبهٔ SHA-256", color: "processing" },
  missing: { label: "فایل نیست", color: "red" },
  corrupt: { label: "خراب یا دست‌کاری‌شده", color: "red" },
  invalid: { label: "GGUF نامعتبر", color: "red" },
};

/** Streams a model file to the server (gigabytes: XMLHttpRequest for the progress bar). */
function uploadModel(file: File, params: Record<string, string>, onProgress: (percent: number) => void): Promise<ModelEntry> {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    const query = new URLSearchParams({ fileName: file.name, ...params }).toString();
    xhr.open("POST", `/api/ai/admin/models/upload?${query}`);
    xhr.setRequestHeader("X-Raval-Request", "1");
    xhr.setRequestHeader("Content-Type", "application/octet-stream");
    xhr.upload.onprogress = (e) => e.lengthComputable && onProgress(Math.floor((e.loaded * 100) / e.total));
    xhr.onload = () => {
      let data: any;
      try {
        data = JSON.parse(xhr.responseText);
      } catch {
        data = undefined;
      }
      if (xhr.status >= 200 && xhr.status < 300) resolve(data);
      else reject(new ApiError(xhr.status, data?.code ?? "error", data?.title ?? `خطای ${xhr.status}`, data?.errors, data?.extra));
    };
    xhr.onerror = () => reject(new ApiError(0, "network", "ارتباط با سرور قطع شد."));
    xhr.send(file);
  });
}

export function ModelsTab() {
  const qc = useQueryClient();
  const models = useQuery({ queryKey: ["ai-models"], queryFn: () => api.get<ModelsResponse>("/ai/admin/models"), refetchInterval: 10_000 });
  const [uploading, setUploading] = useState<{ name: string; percent: number } | null>(null);
  const [uploadOpen, setUploadOpen] = useState(false);
  const [edit, setEdit] = useState<ModelEntry | null>(null);
  const [register, setRegister] = useState<ModelFile | null>(null);

  const refresh = () => Promise.all([qc.invalidateQueries({ queryKey: ["ai-models"] }), qc.invalidateQueries({ queryKey: ["ai-overview"] })]);
  const run = async (f: () => Promise<unknown>, done?: string) => {
    try {
      await f();
      if (done) message.success(done);
      await refresh();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  if (models.isLoading) return <Spin />;
  if (models.error || !models.data) return <Alert type="error" showIcon title={errorMessage(models.error)} />;
  const data = models.data;

  const upload = async (v: { file: File; role?: ModelRole; name?: string; title?: string; licence?: string; activate?: boolean }) => {
    setUploadOpen(false);
    setUploading({ name: v.file.name, percent: 0 });
    try {
      const params: Record<string, string> = {};
      if (v.role) params.role = v.role;
      if (v.name) params.name = v.name;
      if (v.title) params.title = v.title;
      if (v.licence) params.licence = v.licence;
      if (v.activate !== undefined) params.activate = String(v.activate);
      const entry = await uploadModel(v.file, params, (percent) => setUploading({ name: v.file.name, percent }));
      message.success(`مدل «${entry.name}» افزوده شد.`);
      await refresh();
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setUploading(null);
    }
  };

  return (
    <Space orientation="vertical" size={16} style={{ width: "100%" }}>
      <Card
        size="small"
        title="مدل‌های محلی"
        extra={
          <Space>
            <Button icon={<CloudUploadOutlined />} type="primary" onClick={() => setUploadOpen(true)} disabled={!!uploading}>بارگذاری مدل</Button>
          </Space>
        }
      >
        {uploading && (
          <div style={{ marginBottom: 12 }}>
            <Typography.Text>در حال بارگذاری <span className="ltr">{uploading.name}</span></Typography.Text>
            <Progress percent={uploading.percent} />
          </div>
        )}
        <Table<ModelEntry>
          size="small"
          rowKey="name"
          pagination={false}
          scroll={{ x: true }}
          dataSource={data.models}
          locale={{ emptyText: "هنوز مدلی ثبت نشده است؛ فایل GGUF را بارگذاری کنید یا در پوشهٔ مدل‌ها بگذارید." }}
          columns={[
            {
              title: "مدل",
              render: (_, m) => (
                <Space orientation="vertical" size={0}>
                  <span className="ltr" style={{ fontWeight: 500 }}>{m.name}</span>
                  {m.title && <Typography.Text type="secondary" style={{ fontSize: 12 }}>{m.title}</Typography.Text>}
                </Space>
              ),
            },
            { title: "نقش", render: (_, m) => CAPABILITY_LABELS[m.role] },
            {
              title: "فعال",
              render: (_, m) =>
                m.active || m.inUse ? (
                  <Tag color="green" icon={<CheckCircleOutlined />}>{m.active ? "فعال" : "فعال (خودکار)"}</Tag>
                ) : (
                  <Button size="small" onClick={() => run(() => api.post(`/ai/admin/models/${m.name}/activate`), "مدل فعال شد؛ موتور با مدل تازه راه‌اندازی می‌شود.")}>فعال‌سازی</Button>
                ),
            },
            { title: "حجم", render: (_, m) => bytesText(m.size) },
            {
              title: "سخت‌افزار",
              render: (_, m) => (
                <Tooltip title={m.suitable ? "مناسب نمایهٔ این دستگاه" : `برای این دستگاه سنگین است (نمایهٔ پیشنهادی: ${TIER_LABELS[data.profileTier] ?? data.profileTier})`}>
                  <Tag color={m.suitable ? "default" : "orange"}>{TIER_LABELS[m.tier ?? ""] ?? m.tier ?? "—"}</Tag>
                </Tooltip>
              ),
            },
            { title: "ساختار", render: (_, m) => <span className="ltr">{[m.architecture, m.sizeLabel, m.layers ? `${m.layers}L` : null, m.trainCtx ? `${m.trainCtx} ctx` : null].filter(Boolean).join(" · ")}</span> },
            { title: "مجوز", dataIndex: "licence", render: (v) => (v ? <span className="ltr">{v}</span> : "—") },
            {
              title: "سلامت",
              render: (_, m) => {
                const s = STATUS[m.status ?? "ok"] ?? { label: m.status, color: "default" };
                return (
                  <Tooltip title={m.error ?? (m.sha256 ? `SHA-256: ${m.sha256}` : undefined)}>
                    <Tag color={s.color}>{s.label}</Tag>
                  </Tooltip>
                );
              },
            },
            { title: "افزوده", render: (_, m) => (m.addedAt ? formatJalali(m.addedAt) : "—") },
            {
              title: "",
              render: (_, m) => (
                <Space size={4}>
                  <Tooltip title="ویرایش"><Button size="small" icon={<EditOutlined />} onClick={() => setEdit(m)} /></Tooltip>
                  <Tooltip title="بررسی SHA-256"><Button size="small" icon={<SafetyCertificateOutlined />} onClick={() => run(() => api.post(`/ai/admin/models/${m.name}/verify`), "بررسی انجام شد.")} /></Tooltip>
                  <Popconfirm
                    title="مدل از فهرست حذف شود؟"
                    description="فایل مدل هم از دیسک پاک می‌شود."
                    okText="حذف با فایل"
                    cancelText="انصراف"
                    onConfirm={() => run(() => api.del(`/ai/admin/models/${m.name}`, { deleteFile: true }), "مدل حذف شد.")}
                  >
                    <Button size="small" danger icon={<DeleteOutlined />} />
                  </Popconfirm>
                </Space>
              ),
            },
          ]}
        />
        <Typography.Paragraph type="secondary" style={{ marginTop: 8, marginBottom: 0, fontSize: 12 }}>
          پوشهٔ مدل‌ها: <span className="ltr">{data.dir}</span>
        </Typography.Paragraph>
      </Card>

      {data.unlisted.length > 0 && (
        <Card size="small" title="فایل‌های ثبت‌نشده در پوشهٔ مدل‌ها" extra={<Button size="small" icon={<SearchOutlined />} onClick={() => run(() => api.post("/ai/admin/models/scan"), "فایل‌ها ثبت شدند.")}>ثبت همه</Button>}>
          <Table<ModelFile>
            size="small"
            rowKey="file"
            pagination={false}
            dataSource={data.unlisted}
            columns={[
              { title: "فایل", render: (_, f) => <span className="ltr">{f.file}</span> },
              { title: "حجم", render: (_, f) => bytesText(f.size) },
              { title: "نقش پیشنهادی", render: (_, f) => CAPABILITY_LABELS[f.suggestedRole] },
              { title: "", render: (_, f) => (f.gguf ? <Button size="small" onClick={() => setRegister(f)}>ثبت</Button> : <Tag color="red">GGUF نامعتبر</Tag>) },
            ]}
          />
        </Card>
      )}

      <UploadModal open={uploadOpen} onCancel={() => setUploadOpen(false)} onOk={upload} />
      <ModelForm
        open={!!register}
        title="ثبت فایل مدل"
        initial={register ? { name: register.suggestedName, role: register.suggestedRole } : undefined}
        onCancel={() => setRegister(null)}
        onOk={(v) => run(async () => {
          await api.post("/ai/admin/models/import", { file: register!.file, ...v });
          setRegister(null);
        }, "مدل ثبت شد؛ SHA-256 در پس‌زمینه محاسبه می‌شود.")}
      />
      <ModelForm
        open={!!edit}
        title={`ویرایش ${edit?.name ?? ""}`}
        editing
        initial={edit ? { role: edit.role, title: edit.title ?? "", licence: edit.licence ?? "", tier: edit.tier ?? undefined, ctx: edit.ctx ?? undefined, args: (edit.args ?? []).join(" ") } : undefined}
        onCancel={() => setEdit(null)}
        onOk={(v) => run(async () => {
          await api.put(`/ai/admin/models/${edit!.name}`, v);
          setEdit(null);
        }, "ذخیره شد.")}
      />
    </Space>
  );
}

function UploadModal({ open, onCancel, onOk }: { open: boolean; onCancel: () => void; onOk: (v: any) => void }) {
  const [file, setFile] = useState<File | null>(null);
  const [form] = Form.useForm();
  return (
    <Modal title="بارگذاری مدل GGUF" open={open} onCancel={onCancel} destroyOnHidden okText="بارگذاری" okButtonProps={{ disabled: !file }}
      onOk={() => form.validateFields().then((v) => onOk({ ...v, file }))}>
      <Form form={form} layout="vertical" initialValues={{ activate: true }}>
        <Form.Item label="فایل مدل (.gguf)" required>
          <input type="file" accept=".gguf" onChange={(e) => setFile(e.target.files?.[0] ?? null)} />
          {file && <div className="muted">{bytesText(file.size)}</div>}
        </Form.Item>
        <Form.Item name="role" label="نقش" extra="خالی: از نام و ساختار فایل تشخیص داده می‌شود.">
          <Select allowClear options={ROLE_OPTIONS} />
        </Form.Item>
        <Form.Item name="title" label="عنوان"><Input /></Form.Item>
        <Form.Item name="licence" label="مجوز"><Input className="ltr" placeholder="Apache-2.0" /></Form.Item>
        <Form.Item name="activate" label="فعال شود" valuePropName="checked"><Switch /></Form.Item>
      </Form>
    </Modal>
  );
}

function ModelForm({ open, title, initial, editing, onCancel, onOk }: { open: boolean; title: string; initial?: any; editing?: boolean; onCancel: () => void; onOk: (v: any) => void }) {
  const [form] = Form.useForm();
  return (
    <Modal title={title} open={open} onCancel={onCancel} destroyOnHidden okText="ذخیره"
      onOk={() => form.validateFields().then((v) => onOk({ ...v, args: typeof v.args === "string" ? v.args.split(/\s+/).filter(Boolean) : v.args, ctx: v.ctx ? Number(v.ctx) : undefined }))}>
      <Form form={form} layout="vertical" initialValues={initial} preserve={false}>
        {!editing && (
          <Form.Item name="name" label="شناسه" rules={[{ pattern: /^[a-z0-9][a-z0-9._-]{0,79}$/, message: "حروف کوچک لاتین، عدد، نقطه، - و _" }]}>
            <Input className="ltr" />
          </Form.Item>
        )}
        <Form.Item name="role" label="نقش" rules={[{ required: true }]}><Select options={ROLE_OPTIONS} /></Form.Item>
        <Form.Item name="title" label="عنوان"><Input /></Form.Item>
        <Form.Item name="licence" label="مجوز"><Input className="ltr" /></Form.Item>
        {editing && (
          <>
            <Form.Item name="tier" label="سخت‌افزار مناسب">
              <Select allowClear options={Object.entries(TIER_LABELS).map(([value, label]) => ({ value, label }))} />
            </Form.Item>
            <Form.Item name="ctx" label="بیشینهٔ طول متن هر slot" extra={`خالی: طول آموزش مدل`}><Input className="ltr" inputMode="numeric" /></Form.Item>
            <Form.Item name="args" label="آرگومان‌های اضافی llama-server" extra="مثلاً --jinja"><Input className="ltr" /></Form.Item>
          </>
        )}
        {!editing && <Form.Item name="activate" label="فعال شود" valuePropName="checked"><Switch /></Form.Item>}
      </Form>
    </Modal>
  );
}
