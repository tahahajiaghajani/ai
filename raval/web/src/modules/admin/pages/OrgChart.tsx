import { useEffect, useMemo, useState } from "react";
import {
  Button, Card, Checkbox, Col, Descriptions, Drawer, Empty, Form, Input, InputNumber, Modal, Popconfirm, Row, Select, Space, Table, Tabs, Tag, Tree, Typography,
} from "antd";
import { PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api, type Paged } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { DateInput as JalaliDateInput } from "../components/DateInput";
import { faNum, normalize } from "@/lib/persian";
import { matchProvince, PROVINCE_OPTIONS } from "@/lib/provinces";
import { AccessReport } from "../components/AccessReport";
import { orgDropMove } from "../orgDrop";
import { ErrorAlert, OrgUnitSelect, UNIT_KINDS, UNIT_KIND_COLORS, When, run, treeOf, useRefresh, useRoles } from "../shared";

export default function OrgChartPage() {
  const [tab, setTab] = useState("chart");
  return (
    <div className="page">
      <PageHeader title="چارت سازمانی و سمت‌ها" />
      <Tabs activeKey={tab} onChange={setTab} destroyOnHidden items={[
        { key: "chart", label: "چارت سازمانی", children: <Chart /> },
        { key: "roles", label: "سمت‌های سازمانی", children: <Roles /> },
      ]} />
    </div>
  );
}

function useUnits() {
  return useQuery({ queryKey: ["admin-units"], queryFn: () => api.get<any[]>("/admin/org/units") });
}

function Chart() {
  const units = useUnits();
  const refresh = useRefresh();
  const [selected, setSelected] = useState<string | null>(null);
  const [search, setSearch] = useState("");
  const [editing, setEditing] = useState<{ parentId?: string; unit?: any } | null>(null);
  const [expanded, setExpanded] = useState<string[] | null>(null);
  const byId = useMemo(() => new Map((units.data ?? []).map((u) => [u.id, u])), [units.data]);
  const treeData = useMemo(() => {
    const term = normalize(search);
    const match = (u: any) => !term || normalize(`${u.name} ${u.code ?? ""}`).includes(term);
    const conv = (n: any): any => ({
      key: n.id,
      title: (
        <Space size={4}>
          <span style={{ fontWeight: match(n) && term ? 700 : undefined }}>{n.name}</span>
          <Tag color={UNIT_KIND_COLORS[n.kind]} style={{ marginInlineStart: 4 }}>{UNIT_KINDS[n.kind] ?? n.kind}</Tag>
          {n.code && <span className="muted ltr" style={{ fontSize: 12 }}>{n.code}</span>}
          {n.users > 0 && <span className="muted" style={{ fontSize: 12 }}>{faNum(n.users)} نفر</span>}
        </Space>
      ),
      children: n.children.map(conv),
    });
    return treeOf(units.data ?? []).map(conv);
  }, [units.data, search]);
  const after = () => refresh("admin-units", "org-tree");
  const move = (dragKey: string, targetKey: string, name: string, target: string) =>
    Modal.confirm({
      title: "جابه‌جایی واحد",
      content: `«${name}» با همهٔ زیرواحدهایش زیر «${target}» برود؟ دسترسی‌هایی که با «زیرمجموعه‌ها» داده شده‌اند همراه ساختار تغییر می‌کنند.`,
      okText: "جابه‌جا کن",
      onOk: () => run(() => api.post(`/admin/org/units/${dragKey}/move`, { parentId: targetKey }), "جابه‌جا شد.", after),
    });
  const unit = selected ? byId.get(selected) : undefined;
  return (
    <Row gutter={16}>
      <Col xs={24} lg={10}>
        <Card size="small" title="ساختار" extra={<Input.Search allowClear size="small" placeholder="جستجو" onChange={(e) => setSearch(e.target.value)} style={{ width: 180 }} />}>
          <ErrorAlert error={units.error} />
          {treeData.length > 0 && (
            <Tree
              showLine
              draggable={{ icon: false }}
              blockNode
              treeData={treeData}
              expandedKeys={expanded ?? (units.data ?? []).map((u) => u.id)}
              onExpand={(k) => setExpanded(k as string[])}
              selectedKeys={selected ? [selected] : []}
              onSelect={(k) => setSelected((k[0] as string) ?? null)}
              allowDrop={({ dropNode, dropPosition }) => dropPosition === 0 && !!dropNode}
              onDrop={(info) => {
                const m = orgDropMove(info, byId);
                if (m) move(m.drag.id, m.target.id, m.drag.name, m.target.name);
              }}
            />
          )}
          <Typography.Paragraph type="secondary" style={{ marginTop: 8, marginBottom: 0, fontSize: 12 }}>برای جابه‌جایی، واحد را روی واحد مقصد بکشید.</Typography.Paragraph>
        </Card>
      </Col>
      <Col xs={24} lg={14}>
        {unit ? (
          <UnitPanel unit={unit} units={units.data ?? []} onEdit={() => setEditing({ unit })} onAddChild={() => setEditing({ parentId: unit.id })}
            onDeleted={() => { setSelected(null); after(); }} />
        ) : (
          <Card size="small"><Empty description="واحدی را از ساختار انتخاب کنید" /></Card>
        )}
      </Col>
      <UnitEditor value={editing} onClose={() => setEditing(null)} onSaved={(id) => { setEditing(null); after(); if (id) setSelected(id); }} />
    </Row>
  );
}

function UnitPanel({ unit, units, onEdit, onAddChild, onDeleted }: { unit: any; units: any[]; onEdit: () => void; onAddChild: () => void; onDeleted: () => void }) {
  const { canAny } = useAuth();
  const [moveTo, setMoveTo] = useState<string | null>(null);
  const refresh = useRefresh();
  const parent = units.find((u) => u.id === unit.parentId);
  return (
    <Card size="small" title={<Space>{unit.name}<Tag color={UNIT_KIND_COLORS[unit.kind]}>{UNIT_KINDS[unit.kind]}</Tag></Space>}
      extra={
        <Space>
          <Button size="small" icon={<PlusOutlined />} onClick={onAddChild}>زیرواحد</Button>
          <Button size="small" onClick={onEdit}>ویرایش</Button>
          {unit.parentId && (
            <Popconfirm title="این واحد حذف شود؟" onConfirm={() => run(() => api.del(`/admin/org/units/${unit.id}`), "حذف شد.", onDeleted)}>
              <Button size="small" danger>حذف</Button>
            </Popconfirm>
          )}
        </Space>
      }>
      <Descriptions size="small" column={{ xs: 1, md: 2 }} items={[
        { key: "code", label: "کد", children: unit.code ? <span className="ltr">{unit.code}</span> : "—" },
        { key: "parent", label: "واحد بالادست", children: parent?.name ?? "—" },
        { key: "manager", label: "مدیر واحد", children: unit.managerName ?? "—" },
        ...(unit.attributes?.province ? [{ key: "province", label: "استان", children: matchProvince(unit.attributes.province)?.name ?? String(unit.attributes.province) }] : []),
        { key: "users", label: "کارکنان", children: faNum(unit.users) },
        { key: "holders", label: "دارندگان سمت", children: faNum(unit.roleHolders) },
        { key: "grants", label: "دسترسی‌های داده‌شده", children: faNum(unit.grants) },
        ...(unit.description ? [{ key: "d", label: "توضیح", children: unit.description }] : []),
      ]} />
      {unit.parentId && (
        <Space style={{ margin: "8px 0" }}>
          <OrgUnitSelect value={moveTo} onChange={setMoveTo} placeholder="انتقال زیر…" />
          <Button disabled={!moveTo} onClick={() => run(() => api.post(`/admin/org/units/${unit.id}/move`, { parentId: moveTo }), "جابه‌جا شد.", async () => { setMoveTo(null); await refresh("admin-units", "org-tree"); })}>
            انتقال
          </Button>
        </Space>
      )}
      <Tabs destroyOnHidden items={[
        { key: "members", label: "کارکنان", children: <UnitMembers unitId={unit.id} /> },
        { key: "roles", label: "سمت‌ها در این واحد", children: <Holders unitId={unit.id} /> },
        ...(canAny(["manage_security", "audit_log"]) ? [{ key: "access", label: "دسترسی‌ها", children: <AccessReport type="org_unit" id={unit.id} /> }] : []),
      ]} />
    </Card>
  );
}

function UnitMembers({ unitId }: { unitId: string }) {
  const [subtree, setSubtree] = useState(false);
  const [page, setPage] = useState(1);
  const list = useQuery({ queryKey: ["admin-unit-members", unitId, subtree, page], queryFn: () => api.get<Paged<any>>(`/admin/org/units/${unitId}/members`, { subtree, page, pageSize: 30 }) });
  return (
    <>
      <Checkbox checked={subtree} onChange={(e) => { setSubtree(e.target.checked); setPage(1); }} style={{ marginBottom: 8 }}>با زیرواحدها</Checkbox>
      <Table size="small" rowKey="id" loading={list.isLoading} dataSource={list.data?.items ?? []}
        pagination={{ current: page, pageSize: 30, total: list.data?.total ?? 0, onChange: setPage, showSizeChanger: false }}
        columns={[
          { title: "نام", render: (_, u: any) => <>{u.displayName}{u.isManager && <Tag color="gold" style={{ marginInlineStart: 6 }}>مدیر</Tag>}</> },
          { title: "سمت", dataIndex: "title" },
          ...(subtree ? [{ title: "واحد", dataIndex: "orgUnitName" }] : []),
          { title: "وضعیت", dataIndex: "status", render: (s: string) => (s === "active" ? <Tag color="green">فعال</Tag> : <Tag color="red">غیرفعال</Tag>) },
        ]} />
    </>
  );
}

function UnitEditor({ value, onClose, onSaved }: { value: { parentId?: string; unit?: any } | null; onClose: () => void; onSaved: (id?: string) => void }) {
  const [form] = Form.useForm();
  const editing = value?.unit;
  useEffect(() => {
    if (!value) return;
    form.resetFields();
    if (editing)
      form.setFieldsValue({
        ...editing,
        manager: editing.managerId ? { type: "user", id: editing.managerId, name: editing.managerName } : null,
        province: matchProvince(editing.attributes?.province)?.code ?? editing.attributes?.province ?? null,
      });
    else form.setFieldsValue({ kind: "department", sort: 0 });
  }, [value]);
  const save = async (v: any) => {
    // «استان» is one of the unit's attributes (the reports group records by it, on the map of Iran): the others stay as they are
    const { province: _, ...others } = editing?.attributes ?? {};
    const attributes = v.province ? { ...others, province: v.province } : others;
    const body = {
      parentId: editing ? editing.parentId : value?.parentId, name: v.name, code: v.code, kind: v.kind, managerId: v.manager?.id ?? null, sort: v.sort,
      description: v.description, attributes,
    };
    const r = editing
      ? await run(() => api.put(`/admin/org/units/${editing.id}`, body), "ذخیره شد.")
      : await run(() => api.post<{ id: string }>("/admin/org/units", body), "واحد ساخته شد.");
    if (r) onSaved(editing ? editing.id : (r as any).id);
  };
  return (
    <Drawer title={editing ? `ویرایش «${editing.name}»` : "واحد جدید"} open={!!value} onClose={onClose} size={520} destroyOnHidden
      extra={<Button type="primary" onClick={() => form.submit()}>ذخیره</Button>}>
      <Form form={form} layout="vertical" onFinish={save}>
        <Form.Item name="name" label="نام واحد" rules={[{ required: true }]}><Input /></Form.Item>
        <Form.Item name="kind" label="نوع"><Select options={Object.entries(UNIT_KINDS).map(([v, l]) => ({ value: v, label: l }))} /></Form.Item>
        <Form.Item name="code" label="کد (یکتا، لاتین)" rules={[{ pattern: /^[A-Za-z0-9][A-Za-z0-9._-]{0,40}$/, message: "حرف و عدد لاتین و . _ -" }]}><Input className="ltr" /></Form.Item>
        <Form.Item name="manager" label="مدیر واحد"><PrincipalPicker types={["user"]} /></Form.Item>
        <Form.Item name="province" label="استان">
          <Select allowClear showSearch optionFilterProp="label" placeholder="استان واحد" options={PROVINCE_OPTIONS} />
        </Form.Item>
        <Form.Item name="sort" label="ترتیب نمایش"><InputNumber min={0} /></Form.Item>
        <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
      </Form>
    </Drawer>
  );
}

// ------------------------------------------------------------------------------------------ roles
function Holders({ unitId, roleId }: { unitId?: string; roleId?: string }) {
  const roles = useRoles();
  const [includeExpired, setIncludeExpired] = useState(false);
  const list = useQuery({ queryKey: ["admin-holders", unitId, roleId, includeExpired], queryFn: () => api.get<any[]>("/admin/org/holders", { unitId, roleId, includeExpired }) });
  const refresh = useRefresh();
  const [form] = Form.useForm();
  const after = () => refresh("admin-holders", "admin-roles", "admin-units");
  return (
    <>
      <Form form={form} layout="inline" style={{ marginBottom: 12, rowGap: 8 }} onFinish={async (v) => {
        const ok = await run(() => api.post("/admin/org/holders", { userId: (v.user as Principal).id, roleId: roleId ?? v.roleId, orgUnitId: unitId ?? v.orgUnitId ?? null, validTo: v.validTo ?? null, note: v.note }), "سمت داده شد.", after);
        if (ok) form.resetFields();
      }}>
        <Form.Item name="user" rules={[{ required: true, message: "شخص" }]}><PrincipalPicker types={["user"]} placeholder="شخص" style={{ minWidth: 200 }} /></Form.Item>
        {!roleId && (
          <Form.Item name="roleId" rules={[{ required: true, message: "سمت" }]}>
            <Select placeholder="سمت" style={{ minWidth: 160 }} showSearch optionFilterProp="label" options={(roles.data ?? []).map((r) => ({ value: r.id, label: r.name }))} />
          </Form.Item>
        )}
        {!unitId && <Form.Item name="orgUnitId"><OrgUnitSelect placeholder="در واحد (خالی = بدون واحد)" /></Form.Item>}
        <Form.Item name="validTo"><JalaliDateInput placeholder="تا (اختیاری)" /></Form.Item>
        <Form.Item name="note"><Input placeholder="یادداشت" /></Form.Item>
        <Button type="primary" htmlType="submit">افزودن</Button>
      </Form>
      <Checkbox checked={includeExpired} onChange={(e) => setIncludeExpired(e.target.checked)} style={{ marginBottom: 8 }}>نمایش سمت‌های پایان‌یافته</Checkbox>
      <Table size="small" rowKey="id" loading={list.isLoading} dataSource={list.data ?? []} pagination={{ pageSize: 30, hideOnSinglePage: true }}
        columns={[
          { title: "شخص", dataIndex: "displayName" },
          ...(!roleId ? [{ title: "سمت", dataIndex: "roleName" }] : []),
          ...(!unitId ? [{ title: "واحد", dataIndex: "orgUnitName", render: (v: string) => v ?? "بدون واحد" }] : []),
          { title: "تا", render: (_, h: any) => (h.validTo ? <Tag color={h.expired ? "red" : "default"}><When value={h.validTo} time={false} /></Tag> : "دائمی") },
          { title: "یادداشت", dataIndex: "note" },
          {
            title: "",
            width: 90,
            render: (_, h: any) => (
              <Popconfirm title="این سمت از شخص گرفته شود؟" onConfirm={() => run(() => api.del(`/admin/org/holders/${h.id}`), "برداشته شد.", after)}>
                <Button size="small" type="link" danger>برداشتن</Button>
              </Popconfirm>
            ),
          },
        ]} />
    </>
  );
}

function Roles() {
  const roles = useRoles();
  const refresh = useRefresh();
  const [editing, setEditing] = useState<any | null>(null);
  const [holders, setHolders] = useState<any | null>(null);
  const [form] = Form.useForm();
  useEffect(() => {
    if (editing) form.setFieldsValue(editing.id ? editing : { code: "", name: "", category: "", description: "" });
  }, [editing]);
  const after = () => refresh("admin-roles");
  return (
    <>
      <Button type="primary" icon={<PlusOutlined />} style={{ marginBottom: 12 }} onClick={() => setEditing({})}>سمت جدید</Button>
      <ErrorAlert error={roles.error} />
      <Table size="small" rowKey="id" loading={roles.isLoading} dataSource={roles.data ?? []} pagination={false}
        columns={[
          { title: "نام", dataIndex: "name" },
          { title: "کد", dataIndex: "code", render: (v) => <span className="ltr">{v}</span> },
          { title: "دسته", dataIndex: "category" },
          { title: "دارندگان", dataIndex: "holders", render: (v) => faNum(v) },
          { title: "دسترسی‌ها", dataIndex: "grants", render: (v) => faNum(v) },
          {
            title: "",
            width: 230,
            render: (_, r: any) => (
              <Space>
                <Button size="small" onClick={() => setHolders(r)}>دارندگان</Button>
                <Button size="small" onClick={() => setEditing(r)}>ویرایش</Button>
                <Popconfirm title="سمت حذف شود؟ دارندگان و دسترسی‌های آن هم حذف می‌شود." okButtonProps={{ danger: true }} onConfirm={() => run(() => api.del(`/admin/org/roles/${r.id}`), "حذف شد.", after)}>
                  <Button size="small" danger>حذف</Button>
                </Popconfirm>
              </Space>
            ),
          },
        ]} />
      <Modal title={editing?.id ? "ویرایش سمت" : "سمت جدید"} open={!!editing} onCancel={() => setEditing(null)} onOk={() => form.submit()} okText="ذخیره" destroyOnHidden>
        <Form form={form} layout="vertical" onFinish={async (v) => {
          const ok = editing?.id ? await run(() => api.put(`/admin/org/roles/${editing.id}`, v), "ذخیره شد.", after) : await run(() => api.post("/admin/org/roles", v), "سمت ساخته شد.", after);
          if (ok) setEditing(null);
        }}>
          <Form.Item name="name" label="نام سمت" rules={[{ required: true }]}><Input placeholder="رئیس شعبه" /></Form.Item>
          <Form.Item name="code" label="کد لاتین" rules={[{ required: true, pattern: /^[A-Za-z0-9][A-Za-z0-9._-]{0,40}$/, message: "حرف و عدد لاتین و . _ -" }]}><Input className="ltr" placeholder="branch_manager" /></Form.Item>
          <Form.Item name="category" label="دسته"><Input placeholder="شعب" /></Form.Item>
          <Form.Item name="description" label="توضیح"><Input.TextArea rows={2} /></Form.Item>
        </Form>
      </Modal>
      <Drawer title={holders ? `دارندگان «${holders.name}»` : ""} open={!!holders} onClose={() => setHolders(null)} size={860} destroyOnHidden>
        {holders && <Holders roleId={holders.id} />}
      </Drawer>
    </>
  );
}
