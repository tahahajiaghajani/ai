import { useState } from "react";
import { useNavigate } from "react-router";
import { Button, Card, Col, Empty, Form, Input, List, Modal, Radio, Row, Space, Spin, Table, Tag, Typography, message, theme } from "antd";
import { DatabaseOutlined, EditOutlined, FormOutlined, PlusOutlined, RobotOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import type { Workspace } from "@/app/modules";
import { PageHeader } from "@/components/PageHeader";
import { PermissionsPanel } from "@/components/PermissionsPanel";
import { PermissionsButton } from "@/components/PermissionsButton";
import { STATUS_LABELS } from "@/components/forms/schema";
import { WithCode } from "@/components/forms/Bidi";
import { formatJalali, relativeTime } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { can, conditionFields, useFormFields, type FormSummary } from "./api";
import { GeneratedNotes, type GeneratedForm } from "./generated";

interface Mine {
  forms: FormSummary[];
  drafts: { id: string; formId: string; formKey: string; formTitle: string; title?: string; number?: string; updatedAt: string }[];
  recent: { id: string; formId: string; formKey: string; formTitle: string; title?: string; number?: string; status: string; submittedAt?: string; updatedAt: string }[];
}

const useMine = () => useQuery({ queryKey: ["forms-mine"], queryFn: () => api.get<Mine>("/forms/mine") });

/** «فرم‌های من»: forms the person may fill, their drafts and latest submissions. */
export function MyForms() {
  const nav = useNavigate();
  const { token } = theme.useToken();
  const mine = useMine();
  const [q, setQ] = useState("");
  if (mine.isLoading) return <div className="page"><Spin /></div>;
  const forms = (mine.data?.forms ?? []).filter((f) => !q || (f.title + " " + (f.description ?? "") + " " + (f.workspaceName ?? "")).includes(q));
  return (
    <div className="page">
      <PageHeader title="فرم‌های من" actions={<Input.Search allowClear placeholder="جستجوی فرم" onChange={(e) => setQ(e.target.value)} style={{ width: 240 }} />} />
      {mine.error && <Typography.Text type="danger">{errorMessage(mine.error)}</Typography.Text>}
      <Row gutter={[16, 16]}>
        <Col xs={24} xl={16}>
          <Card size="small" title="فرم‌هایی که می‌توانم پر کنم">
            {forms.length === 0 ? <Empty description="فرمی در دسترس نیست" /> : (
              <Row gutter={[12, 12]}>
                {forms.map((f) => (
                  <Col key={f.id} xs={24} md={12}>
                    <Card size="small" hoverable onClick={() => nav(`/forms/${f.key}/new`)}>
                      <Card.Meta
                        avatar={f.kind === "list" ? <DatabaseOutlined style={{ fontSize: 20, color: token.colorPrimary }} /> : <FormOutlined style={{ fontSize: 20, color: token.colorPrimary }} />}
                        title={f.title}
                        description={<Space orientation="vertical" size={0}>{f.description && <span>{f.description}</span>}<span className="muted">{f.workspaceName}</span></Space>}
                      />
                      <Space style={{ marginTop: 8 }} onClick={(e) => e.stopPropagation()}>
                        <Button size="small" type="primary" onClick={() => nav(`/forms/${f.key}/new`)}>تکمیل فرم</Button>
                        <Button size="small" onClick={() => nav(`/forms/${f.id}/records`)}>{can(f, "view") ? "فهرست" : "ثبت‌های من"}</Button>
                      </Space>
                    </Card>
                  </Col>
                ))}
              </Row>
            )}
          </Card>
        </Col>
        <Col xs={24} xl={8}>
          <Space orientation="vertical" style={{ width: "100%" }} size={16}>
            <Card size="small" title={`پیش‌نویس‌ها (${faNum(mine.data?.drafts.length ?? 0)})`}>
              <List
                size="small"
                dataSource={mine.data?.drafts ?? []}
                locale={{ emptyText: "پیش‌نویسی ندارید" }}
                renderItem={(d) => (
                  <List.Item actions={[<Button key="c" size="small" icon={<EditOutlined />} onClick={() => nav(`/forms/${d.formId}/records/${d.id}?edit=1`)}>ادامه</Button>]}>
                    <List.Item.Meta title={d.formTitle} description={<span className="muted"><WithCode text={d.title ?? ""} code={d.number} /> · {relativeTime(d.updatedAt)}</span>} />
                  </List.Item>
                )}
              />
            </Card>
            <Card size="small" title="آخرین ثبت‌های من">
              <List
                size="small"
                dataSource={mine.data?.recent ?? []}
                locale={{ emptyText: "هنوز چیزی ثبت نکرده‌اید" }}
                renderItem={(r) => (
                  <List.Item style={{ cursor: "pointer" }} onClick={() => nav(`/forms/${r.formId}/records/${r.id}`)}>
                    <List.Item.Meta
                      title={<Space>{r.formTitle}{r.number && <Tag className="ltr">{r.number}</Tag>}</Space>}
                      description={<span className="muted">{r.title ? <WithCode text={r.title} code={r.number} /> : STATUS_LABELS[r.status]} · {formatJalali(r.submittedAt ?? r.updatedAt, true)}</span>}
                    />
                  </List.Item>
                )}
              />
            </Card>
          </Space>
        </Col>
      </Row>
    </div>
  );
}

/** Home widget: a few forms to fill and the drafts waiting. */
export function MyFormsWidget() {
  const nav = useNavigate();
  const mine = useMine();
  const forms = (mine.data?.forms ?? []).slice(0, 6);
  return (
    <Card size="small" title="فرم‌های من" extra={<Button type="link" size="small" onClick={() => nav("/forms")}>همه</Button>}>
      {mine.isLoading ? <Spin /> : (
        <List
          size="small"
          dataSource={forms}
          locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="فرمی در دسترس نیست" /> }}
          renderItem={(f) => (
            <List.Item style={{ cursor: "pointer" }} onClick={() => nav(`/forms/${f.key}/new`)}>
              <List.Item.Meta title={f.title} description={<span className="muted">{f.workspaceName}</span>} />
            </List.Item>
          )}
          footer={(mine.data?.drafts.length ?? 0) > 0 ? <Typography.Text type="secondary">{faNum(mine.data!.drafts.length)} پیش‌نویس ناتمام</Typography.Text> : undefined}
        />
      )}
    </Card>
  );
}

/** Workspace tab «فرم‌ها و فهرست‌ها». */
export function WorkspaceForms({ ws }: { ws: Workspace }) {
  const nav = useNavigate();
  const qc = useQueryClient();
  const forms = useQuery({ queryKey: ["forms", ws.id], queryFn: () => api.get<FormSummary[]>("/forms", { workspaceId: ws.id }) });
  const [creating, setCreating] = useState(false);
  const [perm, setPerm] = useState<FormSummary | null>(null);
  // nothing new in an archived workspace (each form's own actions follow its workspaceArchived: `can`)
  const designer = !ws.archivedAt && ws.permissions.includes("manage_lists");
  return (
    <>
      <Space style={{ marginBottom: 12 }}>
        {designer && <Button type="primary" icon={<PlusOutlined />} onClick={() => setCreating(true)}>فرم یا فهرست جدید</Button>}
      </Space>
      <Table
        size="small"
        rowKey="id"
        loading={forms.isLoading}
        dataSource={forms.data ?? []}
        locale={{ emptyText: <Empty description="فرمی در این فضا نیست" /> }}
        pagination={false}
        columns={[
          {
            title: "عنوان",
            render: (_, f) => (
              <Space>
                {f.kind === "list" ? <DatabaseOutlined /> : <FormOutlined />}
                {/* its records for a reader, its fill page for whoever adds records there, their own records on a form they
                    fill only through its process (a case form), the designer otherwise — as the header search opens it */}
                <a onClick={() => nav(can(f, "view") || f.kind === "list" ? `/forms/${f.id}/records`
                  : f.canSubmit ? `/forms/${f.key}/new` : f.currentVersion ? `/forms/${f.id}/records` : `/forms/${f.id}/design`)}>{f.title}</a>
                {f.description && <span className="muted">{f.description}</span>}
              </Space>
            ),
          },
          { title: "نوع", width: 90, render: (_, f) => (f.kind === "list" ? "فهرست" : "فرم") },
          {
            title: "وضعیت",
            width: 140,
            render: (_, f) => (f.currentVersion ? <Tag color="green">منتشرشده · نسخهٔ {faNum(f.currentVersion)}</Tag> : <Tag>پیش‌نویس</Tag>),
          },
          {
            title: "",
            width: 360,
            render: (_, f) => (
              <Space wrap size={[8, 4]}>
                {f.canSubmit && <Button size="small" onClick={() => nav(`/forms/${f.key}/new`)}>ثبت</Button>}
                {f.currentVersion && <Button size="small" onClick={() => nav(`/forms/${f.id}/records`)}>رکوردها</Button>}
                {can(f, "manage_lists") && <Button size="small" icon={<EditOutlined />} onClick={() => nav(`/forms/${f.id}/design`)}>طراحی</Button>}
                {(can(f, "manage_permissions") || can(f, "share")) && <PermissionsButton item={f.kind === "list" ? "list" : "form"} size="small" onClick={() => setPerm(f)} />}
              </Space>
            ),
          },
        ]}
      />
      {perm && <FormPermissions form={perm} onClose={() => setPerm(null)} />}
      <NewFormModal open={creating} onClose={() => setCreating(false)} workspaceId={ws.id}
        onCreated={async (id) => { setCreating(false); await qc.invalidateQueries({ queryKey: ["forms", ws.id] }); nav(`/forms/${id}/design`); }} />
    </>
  );
}

/** A form's permissions from the list, with its fields for row filters (as on its records page). */
function FormPermissions({ form, onClose }: { form: FormSummary; onClose: () => void }) {
  const fields = useFormFields(form.id);
  return <PermissionsPanel securableId={form.securableId} open onClose={onClose} title={`دسترسی‌های «${form.title}»`} rowFields={conditionFields(fields.data, false)} />;
}

const slug = (s: string) =>
  s.toLowerCase().replace(/[^a-z0-9_-]+/g, "-").replace(/^-+|-+$/g, "").slice(0, 40);

/** New form: blank, or generated from a Persian description with the organisation's own fields. When it already has a form
 * like the one described, that form is shown first: a second one is made only when the person says so — and so is a form the agent
 * has more than one thing to say of (what of the description is not in it, fields a model added …): one line is told as it is made. */
export function NewFormModal({ open, onClose, workspaceId, onCreated }: { open: boolean; onClose: () => void; workspaceId: string; onCreated: (id: string) => void }) {
  const [form] = Form.useForm();
  const [saving, setSaving] = useState(false);
  /** Generated and waiting for the person's word, as there is a form like it or more than one warning (of the description it was made from). */
  const [pending, setPending] = useState<{ of: string; gen: GeneratedForm } | null>(null);
  const start: "blank" | "ai" = Form.useWatch("start", form) ?? "blank";
  const submit = async (v: any) => {
    setSaving(true);
    try {
      let schema: any = undefined;
      let title = v.title;
      if (v.start === "ai") {
        const confirmed = pending?.of === v.description ? pending!.gen : null;
        const gen = confirmed ?? (await api.post<GeneratedForm>("/forms/ai/generate", { workspaceId, description: v.description }));
        if (!confirmed && ((gen.similar ?? []).length > 0 || gen.warnings.length > 1)) {
          setPending({ of: v.description, gen });
          return;
        }
        schema = gen.schema;
        title = title || gen.title;
        // (what the person read in the window is not told again)
        if (!confirmed) gen.warnings.forEach((w) => message.warning(w));
      }
      const r = await api.post<{ id: string }>("/forms", { workspaceId, key: v.key, title, description: v.start === "ai" ? undefined : v.description, kind: v.kind, schema });
      form.resetFields();
      setPending(null);
      onCreated(r.id);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <Modal title="فرم یا فهرست جدید" open={open} onCancel={() => { setPending(null); onClose(); }} onOk={() => form.submit()} okText={pending ? "با این حال ساخته شود" : "ساخت"} confirmLoading={saving} destroyOnHidden>
      <Form form={form} layout="vertical" onFinish={submit} initialValues={{ kind: "form", start: "blank" }}
        onValuesChange={(ch) => {
          if (ch.title !== undefined && !form.isFieldTouched("key")) form.setFieldValue("key", slug(ch.title) || undefined);
          if (ch.description !== undefined || ch.start !== undefined) setPending(null);
        }}>
        <Form.Item name="kind" label="نوع">
          <Radio.Group options={[{ value: "form", label: "فرم (ثبت درخواست)" }, { value: "list", label: "فهرست (جدول داده)" }]} />
        </Form.Item>
        <Form.Item name="start" label="شروع از">
          <Radio.Group options={[{ value: "blank", label: "طرح خالی" }, { value: "ai", label: <span><RobotOutlined /> ساخت از توصیف</span> }]} />
        </Form.Item>
        <Form.Item name="title" label="عنوان" rules={[{ required: start !== "ai", message: "عنوان لازم است" }]}>
          <Input placeholder={start === "ai" ? "خالی بگذارید تا از توصیف پیشنهاد شود" : undefined} />
        </Form.Item>
        <Form.Item name="key" label="کلید لاتین (در نشانی و اتصال به فرایند)" rules={[{ required: true, pattern: /^[a-z][a-z0-9_-]{1,60}$/, message: "حروف کوچک لاتین، عدد، - و _" }]}>
          <Input className="ltr" placeholder="loan-request" />
        </Form.Item>
        <Form.Item name="description" label={start === "ai" ? "توصیف فرم (فیلدها و قواعد)" : "توضیح"} rules={[{ required: start === "ai", message: "توصیف لازم است" }]}>
          <Input.TextArea rows={start === "ai" ? 5 : 2}
            placeholder={start === "ai" ? "مثلاً: فرم درخواست وام شامل نام، کد ملی، شماره همراه، مبلغ وام، مدت بازپرداخت و توضیحات" : undefined} />
        </Form.Item>
        {pending && <GeneratedNotes form={pending.gen} />}
      </Form>
    </Modal>
  );
}
