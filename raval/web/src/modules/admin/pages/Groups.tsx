import { useEffect, useState } from "react";
import { Alert, Button, Drawer, Form, Input, Popconfirm, Radio, Select, Space, Spin, Switch, Table, Tabs, Tag, Typography, message } from "antd";
import { PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useSearchParams } from "react-router";
import { api, errorMessage, type Paged } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { ConditionBuilder } from "@/components/ConditionBuilder";
import { DateInput as JalaliDateInput } from "../components/DateInput";
import { faNum } from "@/lib/persian";
import { AccessReport } from "../components/AccessReport";
import { ErrorAlert, GROUP_KINDS, GROUP_KIND_COLORS, When, run, useRefresh, useUserFields } from "../shared";

export default function GroupsPage() {
  const [params, setParams] = useSearchParams();
  const [q, setQ] = useState("");
  const [kind, setKind] = useState("");
  const [page, setPage] = useState(1);
  const [creating, setCreating] = useState(false);
  const selected = params.get("group");
  const list = useQuery({ queryKey: ["admin-groups", q, kind, page], queryFn: () => api.get<Paged<any>>("/admin/groups", { q, kind, page, pageSize: 50 }) });
  const open = (id: string | null) => {
    const p = new URLSearchParams(params);
    if (id) p.set("group", id);
    else p.delete("group");
    setParams(p, { replace: true });
  };
  return (
    <div className="page">
      <PageHeader title="گروه‌ها" actions={<Button type="primary" icon={<PlusOutlined />} onClick={() => setCreating(true)}>گروه جدید</Button>} />
      <Space wrap style={{ marginBottom: 12 }}>
        <Input.Search allowClear placeholder="جستجوی گروه" style={{ width: 280 }} onSearch={(v) => { setQ(v); setPage(1); }} />
        <Select value={kind} onChange={(v) => { setKind(v); setPage(1); }} style={{ width: 170 }}
          options={[{ value: "", label: "همهٔ گروه‌ها" }, ...Object.entries(GROUP_KINDS).map(([value, label]) => ({ value, label }))]} />
      </Space>
      <ErrorAlert error={list.error} />
      <Table
        size="small"
        rowKey="id"
        loading={list.isLoading}
        dataSource={list.data?.items ?? []}
        onRow={(r: any) => ({ onClick: () => open(r.id), style: { cursor: "pointer" } })}
        pagination={{ current: page, pageSize: 50, total: list.data?.total ?? 0, onChange: setPage, showSizeChanger: false }}
        columns={[
          { title: "نام", render: (_, g: any) => <Space orientation="vertical" size={0}><span>{g.name}</span>{g.description && <Typography.Text type="secondary" style={{ fontSize: 12 }}>{g.description}</Typography.Text>}</Space> },
          { title: "نوع", dataIndex: "kind", width: 140, render: (k) => <Tag color={GROUP_KIND_COLORS[k]}>{GROUP_KINDS[k] ?? k}</Tag> },
          { title: "اعضای مستقیم", dataIndex: "directMembers", width: 110, render: (v, g: any) => (g.kind === "dynamic" ? <span className="muted">با قاعده</span> : faNum(v)) },
          { title: "زیرگروه / والد", width: 130, render: (_, g: any) => `${faNum(g.childGroups)} / ${faNum(g.parentGroups)}` },
          { title: "دسترسی‌ها", dataIndex: "grants", width: 100, render: (v) => faNum(v) },
          { title: "مالکان", dataIndex: "owners", responsive: ["lg"] },
        ]}
      />
      {selected && <GroupDrawer id={selected} onClose={() => open(null)} />}
      <CreateGroup open={creating} onClose={() => setCreating(false)} onCreated={(id) => { setCreating(false); open(id); }} />
    </div>
  );
}

function RulePreview({ rule }: { rule: any }) {
  const [result, setResult] = useState<any>(null);
  return (
    <>
      <Button size="small" onClick={async () => setResult(await run(() => api.post("/admin/groups/preview-rule", { rule })))}>پیش‌نمایش اعضا</Button>
      {result && (
        <div style={{ marginTop: 8 }}>
          <Typography.Text strong>{faNum(result.count)} نفر</Typography.Text>
          <div style={{ marginTop: 4 }}>{(result.sample as any[]).slice(0, 30).map((u) => <Tag key={u.id}>{u.displayName}</Tag>)}</div>
        </div>
      )}
    </>
  );
}

function CreateGroup({ open, onClose, onCreated }: { open: boolean; onClose: () => void; onCreated: (id: string) => void }) {
  const [form] = Form.useForm();
  const fields = useUserFields();
  const kind = Form.useWatch("kind", form) ?? "local";
  const rule = Form.useWatch("rule", form);
  const refresh = useRefresh();
  const submit = async (v: any) => {
    const r = await run(() => api.post<{ id: string }>("/admin/groups", { ...v, owners: (v.owners ?? []).map((p: Principal) => p.id) }), "گروه ساخته شد.", () => refresh("admin-groups", "admin-groups-options"));
    if (r) { form.resetFields(); onCreated(r.id); }
  };
  return (
    <Drawer title="گروه جدید" open={open} onClose={onClose} size={720} destroyOnHidden extra={<Button type="primary" onClick={() => form.submit()}>ساخت</Button>}>
      <Form form={form} layout="vertical" onFinish={submit} initialValues={{ kind: "local" }}>
        <Form.Item name="name" label="نام گروه" rules={[{ required: true }]}><Input /></Form.Item>
        <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
        <Form.Item name="kind" label="نوع">
          <Radio.Group options={[{ value: "local", label: "محلی (اعضا دستی)" }, { value: "dynamic", label: "پویا (اعضا با قاعده)" }]} />
        </Form.Item>
        {kind === "dynamic" && (
          <>
            <Form.Item name="rule" label="قاعدهٔ عضویت" rules={[{ required: true, message: "قاعده را بنویسید" }]}>
              <ConditionBuilder fields={fields} />
            </Form.Item>
            {rule && <RulePreview rule={rule} />}
          </>
        )}
        <Form.Item name="owners" label="مالکان (اعضا را مدیریت می‌کنند)" style={{ marginTop: 12 }}>
          <PrincipalPicker types={["user"]} multiple />
        </Form.Item>
      </Form>
    </Drawer>
  );
}

function GroupDrawer({ id, onClose }: { id: string; onClose: () => void }) {
  const { can, canAny } = useAuth();
  const q = useQuery({ queryKey: ["admin-group", id], queryFn: () => api.get<any>(`/admin/groups/${id}`) });
  const g = q.data;
  const manage = can("manage_groups");
  return (
    <Drawer open onClose={onClose} size={860} destroyOnHidden title={g ? <Space>{g.name}<Tag color={GROUP_KIND_COLORS[g.kind]}>{GROUP_KINDS[g.kind]}</Tag></Space> : "گروه"}>
      <ErrorAlert error={q.error} />
      {q.isLoading && <Spin />}
      {g && (
        <>
          {g.kind === "ldap" && <Alert type="info" showIcon style={{ marginBottom: 12 }} title="اعضا و زیرگروه‌های این گروه از Active Directory همگام می‌شوند و اینجا فقط‌خواندنی‌اند." />}
          <Typography.Paragraph type="secondary">
            اعضای مؤثر (با زیرگروه‌ها و قاعده): {faNum(g.effectiveMembers)} نفر{g.lastSyncedAt && <> · همگام‌سازی <When value={g.lastSyncedAt} /></>}
          </Typography.Paragraph>
          <Tabs destroyOnHidden items={[
            { key: "members", label: "اعضا", children: <GroupMembers group={g} /> },
            ...(g.kind === "dynamic" && manage ? [{ key: "rule", label: "قاعدهٔ عضویت", children: <RuleTab group={g} /> }] : []),
            ...(manage ? [{ key: "nesting", label: "گروه‌های تودرتو", children: <NestingTab group={g} /> }] : []),
            ...(manage ? [{ key: "settings", label: "تنظیمات و مالکان", children: <SettingsTab group={g} onDeleted={onClose} /> }] : []),
            ...(canAny(["manage_security", "audit_log"]) ? [{ key: "access", label: "دسترسی‌ها", children: <AccessReport type="group" id={g.id} /> }] : []),
          ]} />
        </>
      )}
    </Drawer>
  );
}

/** Members with expiry; also used by group owners on their own page. */
export function GroupMembers({ group }: { group: any }) {
  const [effective, setEffective] = useState(false);
  const [q, setQ] = useState("");
  const [page, setPage] = useState(1);
  const [adding, setAdding] = useState<Principal[]>([]);
  const [expires, setExpires] = useState<string | null>(null);
  const refresh = useRefresh();
  const editable = group.kind === "local";
  const list = useQuery({
    queryKey: ["admin-group-members", group.id, effective, q, page],
    queryFn: () => api.get<Paged<any>>(`/admin/groups/${group.id}/members`, { effective, q, page, pageSize: 50 }),
  });
  const after = () => refresh("admin-group-members", "admin-group", "admin-groups");
  return (
    <>
      {editable && (
        <Space wrap style={{ marginBottom: 12 }}>
          <PrincipalPicker types={["user"]} multiple value={adding} onChange={setAdding} placeholder="افزودن عضو" style={{ minWidth: 280 }} />
          <JalaliDateInput value={expires} onChange={setExpires} placeholder="عضویت تا (اختیاری)" />
          <Button type="primary" disabled={adding.length === 0} onClick={async () => {
            if (await run(() => api.post(`/admin/groups/${group.id}/members`, { userIds: adding.map((p) => p.id), expiresAt: expires }), "اعضا افزوده شدند.", after)) { setAdding([]); setExpires(null); }
          }}>افزودن</Button>
        </Space>
      )}
      <Space wrap style={{ marginBottom: 8 }}>
        <Input.Search allowClear placeholder="جستجو" onSearch={(v) => { setQ(v); setPage(1); }} style={{ width: 220 }} />
        {group.kind !== "dynamic" && <Switch checked={effective} onChange={setEffective} checkedChildren="همهٔ اعضای مؤثر" unCheckedChildren="اعضای مستقیم" />}
      </Space>
      <Table size="small" rowKey="userId" loading={list.isLoading} dataSource={list.data?.items ?? []}
        pagination={{ current: page, pageSize: 50, total: list.data?.total ?? 0, onChange: setPage, showSizeChanger: false }}
        columns={[
          { title: "نام", render: (_, m: any) => <Space orientation="vertical" size={0}><span>{m.displayName}</span><span className="muted ltr" style={{ fontSize: 12 }}>{m.username}</span></Space> },
          { title: "واحد", dataIndex: "orgUnitName" },
          { title: "منبع", render: (_, m: any) => (!m.direct ? <Tag>غیرمستقیم</Tag> : m.source === "ldap" ? <Tag color="purple">دامنه</Tag> : <Tag>دستی</Tag>) },
          { title: "اعتبار تا", render: (_, m: any) => (m.expiresAt ? <Tag color={m.expired ? "red" : "default"}><When value={m.expiresAt} time={false} /></Tag> : m.direct ? "دائمی" : "—") },
          {
            title: "",
            width: 200,
            render: (_, m: any) => editable && m.direct && m.source !== "ldap" && (
              <Space>
                <MemberExpiry saved={m.expiresAt ? String(m.expiresAt).slice(0, 10) : null}
                  save={async (v) => !!(await run(async () => { await api.put(`/admin/groups/${group.id}/members/${m.userId}`, { expiresAt: v }); return true; }, "ذخیره شد.", after))} />
                <Popconfirm title="از گروه حذف شود؟" onConfirm={() => run(() => api.del(`/admin/groups/${group.id}/members/${m.userId}`), "حذف شد.", after)}>
                  <Button size="small" type="link" danger>حذف</Button>
                </Popconfirm>
              </Space>
            ),
          },
        ]} />
    </>
  );
}

/**
 * A member's expiry in the members' table, saved once the date is chosen (the calendar closes, focus leaves the field,
 * Enter): saved on every change, each whole date typed on the way was saved («۱۴۰۵/۱۱/۲» before «۱۴۰۵/۱۱/۲۸»), and the
 * list read back after it wrote that date over the text still being typed. Until then the field keeps what is typed;
 * a save refused leaves the saved date in it, and a list read again shows the date saved.
 */
function MemberExpiry({ saved, save }: { saved: string | null; save: (v: string | null) => Promise<boolean> }) {
  const [draft, setDraft] = useState(saved);
  const [shown, setShown] = useState(saved);
  if (saved !== shown) {
    setShown(saved);
    setDraft(saved);
  }
  return (
    <JalaliDateInput value={draft} onChange={setDraft} placeholder="تغییر انقضا"
      onCommit={async (v) => { if (!(await save(v))) setDraft(saved); }} />
  );
}

function RuleTab({ group }: { group: any }) {
  const fields = useUserFields();
  const [rule, setRule] = useState<any>(group.rule);
  const refresh = useRefresh();
  return (
    <>
      <Typography.Paragraph type="secondary">اعضا هر لحظه با این قاعده تعیین می‌شوند (مثلاً همهٔ «رئیس شعبه»‌ها در زیرمجموعهٔ استان فارس).</Typography.Paragraph>
      <ConditionBuilder value={rule} onChange={setRule} fields={fields} />
      <Space style={{ marginTop: 12 }}>
        <RulePreview rule={rule} />
        <Button type="primary" onClick={() => run(() => api.put(`/admin/groups/${group.id}`, { name: group.name, description: group.description, rule }), "قاعده ذخیره شد.", () => refresh("admin-group", "admin-group-members"))}>
          ذخیرهٔ قاعده
        </Button>
      </Space>
    </>
  );
}

function NestingTab({ group }: { group: any }) {
  const [child, setChild] = useState<string | null>(null);
  const options = useQuery({ queryKey: ["admin-groups-options"], queryFn: () => api.get<Paged<any>>("/admin/groups", { pageSize: 500 }) });
  const refresh = useRefresh();
  const after = () => refresh("admin-group", "admin-groups", "admin-group-members");
  return (
    <>
      <Typography.Title level={5}>زیرگروه‌ها (اعضای آن‌ها عضو این گروه هم هستند)</Typography.Title>
      {group.kind === "local" && (
        <Space style={{ marginBottom: 8 }}>
          <Select showSearch optionFilterProp="label" placeholder="گروه زیرمجموعه" style={{ minWidth: 260 }} value={child ?? undefined} onChange={setChild}
            options={(options.data?.items ?? []).filter((x: any) => x.id !== group.id && x.kind !== "dynamic").map((x: any) => ({ value: x.id, label: x.name }))} />
          <Button disabled={!child} onClick={async () => { if (await run(() => api.post(`/admin/groups/${group.id}/children`, { groupId: child }), "افزوده شد.", after)) setChild(null); }}>افزودن</Button>
        </Space>
      )}
      <Table size="small" rowKey="id" pagination={false} dataSource={group.children} locale={{ emptyText: "زیرگروهی ندارد" }} columns={[
        { title: "گروه", dataIndex: "name" },
        { title: "نوع", dataIndex: "kind", render: (k) => <Tag color={GROUP_KIND_COLORS[k]}>{GROUP_KINDS[k]}</Tag> },
        { title: "", width: 80, render: (_, c: any) => group.kind !== "ldap" && <Button size="small" type="link" danger onClick={() => run(() => api.del(`/admin/groups/${group.id}/children/${c.id}`), "برداشته شد.", after)}>برداشتن</Button> },
      ]} />
      <Typography.Title level={5} style={{ marginTop: 16 }}>عضو این گروه‌هاست</Typography.Title>
      <Space wrap>{(group.parents as any[]).length === 0 ? <span className="muted">—</span> : (group.parents as any[]).map((p) => <Tag key={p.id}>{p.name}</Tag>)}</Space>
    </>
  );
}

function SettingsTab({ group, onDeleted }: { group: any; onDeleted: () => void }) {
  const [form] = Form.useForm();
  const refresh = useRefresh();
  useEffect(() => {
    form.setFieldsValue({ name: group.name, description: group.description, owners: (group.owners as any[]).map((o) => ({ type: "user", id: o.id, name: o.displayName })) });
  }, [group]);
  const save = async (v: any) => {
    try {
      await api.put(`/admin/groups/${group.id}`, { name: v.name, description: v.description, rule: group.rule, owners: (v.owners ?? []).map((p: Principal) => p.id) });
      message.success("ذخیره شد.");
      await refresh("admin-group", "admin-groups");
    } catch (e) {
      message.error(errorMessage(e));
    }
  };
  return (
    <Form form={form} layout="vertical" onFinish={save}>
      <Form.Item name="name" label="نام" rules={[{ required: true }]}><Input disabled={group.kind === "ldap"} /></Form.Item>
      <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
      <Form.Item name="owners" label="مالکان"><PrincipalPicker types={["user"]} multiple /></Form.Item>
      <Space>
        <Button type="primary" htmlType="submit">ذخیره</Button>
        <Popconfirm title="گروه حذف شود؟ دسترسی‌هایی که به این گروه داده شده هم حذف می‌شود." okButtonProps={{ danger: true }}
          onConfirm={() => run(() => api.del(`/admin/groups/${group.id}`), "گروه حذف شد.", async () => { await refresh("admin-groups", "admin-groups-options"); onDeleted(); })}>
          <Button danger>حذف گروه</Button>
        </Popconfirm>
      </Space>
    </Form>
  );
}
