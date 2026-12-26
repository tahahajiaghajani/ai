// «مهارت‌ها و ظرفیت»: the skills catalogue and people's skills (level 1–5), working days and hours and capacity — what
// the process engine's skill rule and its least-loaded / round-robin pickers read (who is qualified, on duty, not full).
import { useEffect, useState } from "react";
import { Button, Checkbox, Col, Drawer, Empty, Form, Input, InputNumber, Modal, Popconfirm, Row, Select, Space, Table, Tabs, Tag } from "antd";
import { PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, type Paged } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { SKILL_LEVELS, WEEK_DAYS, skillLevelLabel } from "@/lib/skills";
import { faDigits, faNum } from "@/lib/persian";
import { ErrorAlert, run, useRefresh } from "../shared";

export interface Skill {
  id: string;
  code: string;
  name: string;
  category?: string | null;
  description?: string | null;
  people: number;
}

export interface WorkRow {
  skills: { skillId?: string; level: number; note?: string | null }[];
  capacity?: number | null;
  workDays?: number[] | null;
  workStart?: string | null;
  workEnd?: string | null;
}

/** What the drawer sends: rows without a skill dropped, empty values as null (the server then keeps no profile). */
export function workPayload(v: WorkRow) {
  const days = v.workDays && v.workDays.length > 0 ? [...v.workDays].sort((a, b) => a - b) : null;
  return {
    skills: (v.skills ?? []).filter((s) => s.skillId).map((s) => ({ skillId: s.skillId, level: s.level ?? 3, note: s.note?.trim() || null })),
    capacity: v.capacity ?? null,
    workDays: days,
    workStart: v.workStart?.trim() || null,
    workEnd: v.workEnd?.trim() || null,
  };
}

/** A one-line summary of a person's profile for the table. */
export function profileSummary(p: { capacity?: number | null; workDays?: number[] | null; workStart?: string | null; workEnd?: string | null }): string {
  const parts: string[] = [];
  if (p.workDays?.length) parts.push(p.workDays.map((d) => WEEK_DAYS.find((w) => w.value === d)?.label ?? d).join("، "));
  if (p.workStart && p.workEnd) parts.push(`${faDigits(p.workStart)} تا ${faDigits(p.workEnd)}`);
  if (p.capacity) parts.push(`حداکثر ${faNum(p.capacity)} کار باز`);
  return parts.length ? parts.join(" · ") : "تقویم سازمان، بی‌سقف";
}

function useSkills() {
  return useQuery({ queryKey: ["admin-skills"], queryFn: () => api.get<Skill[]>("/admin/skills") });
}

export default function SkillsPage() {
  const [tab, setTab] = useState("people");
  return (
    <div className="page">
      <PageHeader title="مهارت‌ها و ظرفیت" />
      <Tabs activeKey={tab} onChange={setTab} destroyOnHidden items={[
        { key: "people", label: "افراد", children: <People /> },
        { key: "catalog", label: "فهرست مهارت‌ها", children: <Catalog /> },
      ]} />
    </div>
  );
}

function Catalog() {
  const { can } = useAuth();
  const skills = useSkills();
  const refresh = useRefresh();
  const [editing, setEditing] = useState<Partial<Skill> | null>(null);
  const [form] = Form.useForm();
  const manage = can("manage_org");
  useEffect(() => {
    if (editing) form.setFieldsValue(editing.id ? editing : { code: "", name: "", category: "", description: "" });
  }, [editing]);
  const after = () => refresh("admin-skills", "admin-skill-people");
  return (
    <>
      {manage && <Button type="primary" icon={<PlusOutlined />} style={{ marginBottom: 12 }} onClick={() => setEditing({})}>مهارت جدید</Button>}
      <ErrorAlert error={skills.error} />
      <Table size="small" rowKey="id" loading={skills.isLoading} dataSource={skills.data ?? []} pagination={false}
        locale={{ emptyText: <Empty description="هنوز مهارتی تعریف نشده است." /> }}
        columns={[
          { title: "نام", dataIndex: "name" },
          { title: "کد", dataIndex: "code", render: (v) => <span className="ltr">{v}</span> },
          { title: "دسته", dataIndex: "category" },
          { title: "افراد", dataIndex: "people", render: (v) => faNum(v) },
          ...(manage ? [{
            title: "",
            width: 150,
            render: (_: unknown, r: Skill) => (
              <Space>
                <Button size="small" onClick={() => setEditing(r)}>ویرایش</Button>
                <Popconfirm title="مهارت حذف شود؟ از همهٔ افراد هم برداشته می‌شود." okButtonProps={{ danger: true }}
                  onConfirm={() => run(() => api.del(`/admin/skills/${r.id}`), "حذف شد.", after)}>
                  <Button size="small" danger>حذف</Button>
                </Popconfirm>
              </Space>
            ),
          }] : []),
        ]} />
      <Modal title={editing?.id ? "ویرایش مهارت" : "مهارت جدید"} open={!!editing} onCancel={() => setEditing(null)} onOk={() => form.submit()} okText="ذخیره" destroyOnHidden>
        <Form form={form} layout="vertical" onFinish={async (v) => {
          const ok = editing?.id
            ? await run(() => api.put(`/admin/skills/${editing.id}`, v), "ذخیره شد.", after)
            : await run(() => api.post("/admin/skills", v), "مهارت ساخته شد.", after);
          if (ok) setEditing(null);
        }}>
          <Form.Item name="name" label="نام مهارت" rules={[{ required: true, message: "نام مهارت لازم است." }]}><Input placeholder="تحلیل اعتبار" /></Form.Item>
          <Form.Item name="code" label="کد لاتین" rules={[{ required: true, pattern: /^[A-Za-z0-9][A-Za-z0-9._-]{0,40}$/, message: "حرف و عدد لاتین و . _ -" }]}>
            <Input className="ltr" placeholder="credit_analysis" />
          </Form.Item>
          <Form.Item name="category" label="دسته"><Input placeholder="اعتبارات" /></Form.Item>
          <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
        </Form>
      </Modal>
    </>
  );
}

function People() {
  const skills = useSkills();
  const [q, setQ] = useState("");
  const [skillId, setSkillId] = useState<string>();
  const [minLevel, setMinLevel] = useState(1);
  const [page, setPage] = useState(1);
  const [editing, setEditing] = useState<any | null>(null);
  const people = useQuery({
    queryKey: ["admin-skill-people", q, skillId, minLevel, page],
    queryFn: () => api.get<Paged<any>>("/admin/skills/people", { q: q || undefined, skillId, minLevel: skillId ? minLevel : undefined, page, pageSize: 30 }),
  });
  return (
    <>
      <Space wrap style={{ marginBottom: 12 }}>
        <Input.Search allowClear placeholder="جستجوی نام یا نام کاربری" style={{ width: 240 }} onSearch={(v) => { setQ(v); setPage(1); }} />
        <Select allowClear placeholder="دارای مهارت …" style={{ width: 220 }} value={skillId} showSearch optionFilterProp="label"
          options={(skills.data ?? []).map((s) => ({ value: s.id, label: s.name }))} onChange={(v) => { setSkillId(v); setPage(1); }} />
        {skillId && (
          <Select style={{ width: 170 }} value={minLevel} onChange={(v) => { setMinLevel(v); setPage(1); }}
            options={SKILL_LEVELS.map((l) => ({ value: l.value, label: `${l.label} یا بالاتر` }))} />
        )}
      </Space>
      <ErrorAlert error={people.error} />
      <Table size="small" rowKey="id" loading={people.isLoading} dataSource={people.data?.items ?? []}
        pagination={{ current: page, pageSize: 30, total: people.data?.total ?? 0, onChange: setPage, showSizeChanger: false }}
        columns={[
          { title: "نام", dataIndex: "displayName", render: (v, r: any) => <span>{v} <span className="muted ltr">{r.username}</span></span> },
          { title: "واحد", dataIndex: "orgUnitName" },
          {
            title: "مهارت‌ها", dataIndex: "skills",
            render: (v: any[]) => v?.length
              ? <Space size={4} wrap>{v.map((s) => <Tag key={s.skillId}>{s.name}: {skillLevelLabel(s.level)}</Tag>)}</Space>
              : <span className="muted">—</span>,
          },
          { title: "ساعات و ظرفیت", render: (_, r: any) => <span className="muted">{profileSummary(r)}</span> },
          { title: "", width: 90, render: (_, r: any) => <Button size="small" onClick={() => setEditing(r)}>ویرایش</Button> },
        ]} />
      <Drawer title={editing ? `مهارت‌ها و ظرفیت «${editing.displayName}»` : ""} open={!!editing} onClose={() => setEditing(null)} size={640} destroyOnHidden>
        {editing && <WorkEditor userId={editing.id} skills={skills.data ?? []} onSaved={() => setEditing(null)} />}
      </Drawer>
    </>
  );
}

export function WorkEditor({ userId, skills, onSaved }: { userId: string; skills: Skill[]; onSaved: () => void }) {
  const refresh = useRefresh();
  const work = useQuery({ queryKey: ["admin-skill-work", userId], queryFn: () => api.get<any>(`/admin/skills/people/${userId}`) });
  const [form] = Form.useForm<WorkRow>();
  useEffect(() => {
    if (work.data)
      form.setFieldsValue({
        skills: (work.data.skills ?? []).map((s: any) => ({ skillId: s.skillId, level: s.level, note: s.note })),
        capacity: work.data.capacity ?? null,
        workDays: work.data.workDays ?? [],
        workStart: work.data.workStart ?? "",
        workEnd: work.data.workEnd ?? "",
      });
  }, [work.data]);
  if (work.error) return <ErrorAlert error={work.error} />;
  return (
    <Form form={form} layout="vertical" disabled={work.isLoading} onFinish={async (v) => {
      const ok = await run(() => api.put(`/admin/skills/people/${userId}`, workPayload(v)), "ذخیره شد.",
        () => refresh("admin-skill-people", "admin-skills", "admin-skill-work"));
      if (ok) onSaved();
    }}>
      <Form.List name="skills">
        {(fields, { add, remove }) => (
          <>
            {fields.map((f) => (
              <Row key={f.key} gutter={6} wrap={false}>
                <Col flex={1}>
                  <Form.Item name={[f.name, "skillId"]} rules={[{ required: true, message: "مهارت را انتخاب کنید." }]}>
                    <Select placeholder="مهارت" showSearch optionFilterProp="label" options={skills.map((s) => ({ value: s.id, label: s.name }))} />
                  </Form.Item>
                </Col>
                <Col flex="130px">
                  <Form.Item name={[f.name, "level"]} initialValue={3}>
                    <Select options={SKILL_LEVELS} />
                  </Form.Item>
                </Col>
                <Col flex={1}>
                  <Form.Item name={[f.name, "note"]}><Input placeholder="یادداشت (اختیاری)" /></Form.Item>
                </Col>
                <Col flex="32px"><Button type="text" danger onClick={() => remove(f.name)}>×</Button></Col>
              </Row>
            ))}
            <Button size="small" icon={<PlusOutlined />} onClick={() => add({ level: 3 })} style={{ marginBottom: 16 }}>افزودن مهارت</Button>
          </>
        )}
      </Form.List>
      <Form.Item name="workDays" label="روزهای کاری (خالی: تقویم سازمان)">
        <Checkbox.Group options={WEEK_DAYS} />
      </Form.Item>
      <Row gutter={8}>
        <Col span={8}><Form.Item name="workStart" label="شروع ساعت کاری"><Input className="ltr" placeholder="07:30" /></Form.Item></Col>
        <Col span={8}><Form.Item name="workEnd" label="پایان ساعت کاری"><Input className="ltr" placeholder="15:30" /></Form.Item></Col>
        <Col span={8}><Form.Item name="capacity" label="سقف کارهای باز"><InputNumber min={1} max={1000} style={{ width: "100%" }} placeholder="بی‌سقف" /></Form.Item></Col>
      </Row>
      <div className="muted" style={{ fontSize: 12, marginBottom: 12 }}>
        شروعِ پس از پایان یعنی شیفتی که از نیمه‌شب می‌گذرد (مثلاً ۲۲:۰۰ تا ۰۶:۰۰). بیرون از این ساعت‌ها یا با سقف پر، کارهای چرخشی و کم‌بارترین به دیگران می‌رسد.
      </div>
      <Button type="primary" htmlType="submit">ذخیره</Button>
    </Form>
  );
}
