import { useState } from "react";
import { Alert, Button, Checkbox, Drawer, Form, Input, Popconfirm, Radio, Select, Space, Table, Tabs, Tag, Typography, message } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { PrincipalPicker, PRINCIPAL_LABEL, type Principal } from "./PrincipalPicker";
import { JalaliDateInput } from "./JalaliDateInput";
import { ConditionBuilder, type FieldDef } from "./ConditionBuilder";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";

interface Level { id: string; code: string; name: string; scope: string; isBuiltin: boolean; permissions: string[] }

/** A change of the ACL: confirmed when it is saved, its Persian error shown when it is refused. */
async function change(fn: () => Promise<unknown>, done: string, after?: () => unknown): Promise<boolean> {
  try {
    await fn();
    message.success(done);
    await after?.();
    return true;
  } catch (e) {
    message.error(errorMessage(e));
    return false;
  }
}

/**
 * Permissions of any securable (workspace, form, process, library, document, record, report …), SharePoint style:
 * inheritance (break / restore), assignments with allow/deny, validity window, ABAC condition, item-level row filter,
 * and "check permissions" for a person. `rowFields` enables the row-filter editor (lists, libraries, processes).
 */
export function PermissionsPanel({ securableId, open, onClose, title, rowFields }: {
  securableId: string;
  open: boolean;
  onClose: () => void;
  title?: string;
  rowFields?: FieldDef[];
}) {
  const qc = useQueryClient();
  const perms = useQuery({ queryKey: ["perms", securableId], queryFn: () => api.get(`/securables/${securableId}/permissions`), enabled: open });
  const levels = useQuery({ queryKey: ["permission-levels"], queryFn: () => api.get<Level[]>("/permission-levels"), enabled: open });
  const [adding, setAdding] = useState(false);
  const refresh = () => qc.invalidateQueries({ queryKey: ["perms", securableId] });
  const d = perms.data;
  const isRoot = d?.securable?.type === "system";
  const objectLevels = (levels.data ?? []).filter((l) => (isRoot ? true : l.scope === "object"));

  return (
    <Drawer title={title ?? "دسترسی‌ها"} open={open} onClose={onClose} size="large" destroyOnHidden>
      {perms.error && <Alert type="error" title={errorMessage(perms.error)} />}
      {d && (
        <Tabs
          items={[
            {
              key: "acl",
              label: "دسترسی‌ها",
              children: (
                <>
                  {d.securable.inherits ? (
                    <Alert
                      type="info"
                      showIcon
                      style={{ marginBottom: 12 }}
                      title={<>دسترسی‌ها از «{d.inheritedFrom?.title ?? "والد"}» به ارث می‌رسد.</>}
                      action={d.canManage && (
                        <Popconfirm title="دسترسی‌های فعلی کپی و وراثت قطع شود؟"
                          onConfirm={() => change(() => api.post(`/securables/${securableId}/inheritance`, { action: "break", copy: true }), "وراثت قطع شد؛ دسترسی‌ها رونوشت شدند.", refresh)}>
                          <Button size="small">قطع وراثت</Button>
                        </Popconfirm>
                      )}
                    />
                  ) : !isRoot && d.canManage ? (
                    <Alert type="warning" showIcon style={{ marginBottom: 12 }} title="این مورد دسترسی‌های اختصاصی دارد."
                      action={<Popconfirm title="همهٔ دسترسی‌های اختصاصی حذف و از والد به ارث برده شود؟"
                        onConfirm={() => change(() => api.post(`/securables/${securableId}/inheritance`, { action: "restore" }), "وراثت بازگردانده شد.", refresh)}>
                        <Button size="small" danger>بازگرداندن وراثت</Button>
                      </Popconfirm>} />
                  ) : null}
                  {d.canManage && (
                    <Button type="primary" style={{ marginBottom: 12 }} onClick={() => setAdding(true)}>
                      افزودن دسترسی
                    </Button>
                  )}
                  <Table
                    size="small"
                    rowKey="id"
                    dataSource={d.assignments}
                    pagination={false}
                    columns={[
                      { title: "گیرنده", render: (_, a: any) => <PrincipalCell a={a} /> },
                      { title: "سطح", render: (_, a: any) => <Space>{a.effect === "deny" ? <Tag color="red">منع</Tag> : null}{a.levelName}</Space> },
                      { title: "شرط / محدوده", render: (_, a: any) => <>{a.condition && <Tag color="gold">شرط</Tag>}{a.rowFilter && <Tag color="cyan">فیلتر ردیف</Tag>}{a.validTo && <Tag>تا {formatJalali(a.validTo)}</Tag>}</> },
                      { title: "دهنده", render: (_, a: any) => <span className="muted">{a.grantedByName ?? "سامانه"} · {formatJalali(a.grantedAt)}</span> },
                      {
                        title: "",
                        render: (_, a: any) => d.canManage && (
                          <Popconfirm title="این دسترسی حذف شود؟" onConfirm={() => change(() => api.del(`/securables/${securableId}/permissions/${a.id}`), "دسترسی حذف شد.", refresh)}>
                            <Button size="small" type="link" danger>حذف</Button>
                          </Popconfirm>
                        ),
                      },
                    ]}
                  />
                  <Typography.Paragraph type="secondary" style={{ marginTop: 12 }}>
                    دسترسی‌های شما: {faNum((d.mine as string[]).length)} مورد
                  </Typography.Paragraph>
                </>
              ),
            },
            { key: "check", label: "بررسی دسترسی", children: <CheckPermissions securableId={securableId} /> },
          ]}
        />
      )}
      <AddAssignment open={adding} onClose={() => setAdding(false)} securableId={securableId} levels={objectLevels} rowFields={rowFields} onDone={() => { setAdding(false); refresh(); }} />
    </Drawer>
  );
}

/** Who an assignment is for: a business role with its unit scope («در منطقهٔ فارس»), a unit or role with its sub-units. */
export function PrincipalCell({ a }: { a: any }) {
  return (
    <Space wrap size={4}>
      <Tag>{PRINCIPAL_LABEL[a.principal.type]}</Tag>
      {a.principal.name}
      {a.scopeUnitId && <Tag color="orange">در {a.scopeUnitName ?? "واحدی که حذف شده"}</Tag>}
      {a.includeDescendants && <Tag color="green">با زیرمجموعه</Tag>}
    </Space>
  );
}

/**
 * What the add form sends for its principal: a business role may be scoped to a unit (only its holders there, and with
 * «and sub-units» those in units under it); «and sub-units» means the subtree of a unit or of a role's scope unit only.
 */
export function principalOf(v: { principal?: Principal | null; scope?: Principal | null; includeDescendants?: boolean }) {
  const type = v.principal?.type ?? "everyone";
  const scopeUnitId = type === "role" ? v.scope?.id ?? null : null;
  return {
    principalType: type,
    principalId: v.principal?.id ?? null,
    scopeUnitId,
    includeDescendants: (type === "org_unit" || scopeUnitId !== null) && !!v.includeDescendants,
  };
}

function AddAssignment({ open, onClose, securableId, levels, rowFields, onDone }: {
  open: boolean; onClose: () => void; securableId: string; levels: Level[]; rowFields?: FieldDef[]; onDone: () => void;
}) {
  const [form] = Form.useForm();
  const [saving, setSaving] = useState(false);
  const principal: Principal | undefined = Form.useWatch("principal", form);
  const scope: Principal | undefined = Form.useWatch("scope", form);
  const submit = async (v: any) => {
    setSaving(true);
    const saved = await change(() => api.post(`/securables/${securableId}/permissions`, {
      ...principalOf(v),
      permissionLevelId: v.level,
      effect: v.effect ?? "allow",
      validTo: v.validTo ?? null,
      reason: v.reason,
      rowFilter: v.rowFilter ?? null,
      breakInheritance: true,
    }), v.effect === "deny" ? "منع ثبت شد." : "دسترسی داده شد.");
    setSaving(false);
    if (saved) {
      form.resetFields();
      onDone();
    }
  };
  return (
    <Drawer title="افزودن دسترسی" open={open} onClose={onClose} size="default" destroyOnHidden
      extra={<Button type="primary" loading={saving} onClick={() => form.submit()}>ذخیره</Button>}>
      <Form form={form} layout="vertical" onFinish={submit} initialValues={{ effect: "allow" }}>
        <Form.Item name="principal" label="گیرنده" rules={[{ required: true }]}>
          <PrincipalPicker types={["user", "group", "org_unit", "role", "everyone"]} />
        </Form.Item>
        {principal?.type === "role" && (
          <Form.Item name="scope" label="فقط دارندگان سمت در واحد">
            <PrincipalPicker types={["org_unit"]} placeholder="همهٔ دارندگان سمت (هر واحد)" />
          </Form.Item>
        )}
        {(principal?.type === "org_unit" || (principal?.type === "role" && !!scope)) && (
          <Form.Item name="includeDescendants" valuePropName="checked">
            <Checkbox>زیرمجموعه‌های واحد هم شامل شوند</Checkbox>
          </Form.Item>
        )}
        <Form.Item name="level" label="سطح دسترسی" rules={[{ required: true }]}>
          <Select options={levels.map((l) => ({ value: l.id, label: l.name }))} />
        </Form.Item>
        <Form.Item name="effect" label="نوع">
          <Radio.Group options={[{ value: "allow", label: "اجازه" }, { value: "deny", label: "منع (بر اجازه مقدم است)" }]} />
        </Form.Item>
        <Form.Item name="validTo" label="اعتبار تا (اختیاری)">
          <JalaliDateInput minDate={new Date()} />
        </Form.Item>
        {rowFields && (
          <Form.Item name="rowFilter" label="فقط ردیف‌هایی که… (اختیاری)">
            <ConditionBuilder fields={rowFields} allowUserRefs />
          </Form.Item>
        )}
        <Form.Item name="reason" label="دلیل">
          <Input.TextArea rows={2} />
        </Form.Item>
      </Form>
    </Drawer>
  );
}

function CheckPermissions({ securableId }: { securableId: string }) {
  const [who, setWho] = useState<Principal | null>(null);
  const r = useQuery({
    queryKey: ["effective", securableId, who?.id],
    queryFn: () => api.get(`/securables/${securableId}/effective`, { userId: who?.id }),
    enabled: !!who?.id,
  });
  const catalog = useQuery({ queryKey: ["perm-catalog"], queryFn: () => api.get<any[]>("/permission-levels/catalog") });
  const name = (c: string) => catalog.data?.find((x) => x.code === c)?.name ?? c;
  return (
    <>
      <PrincipalPicker types={["user"]} value={who} onChange={setWho} placeholder="انتخاب کاربر" />
      {r.data && (
        <div style={{ marginTop: 16 }}>
          {r.data.systemAdmin && <Alert type="info" title="این کاربر مدیر سامانه است." style={{ marginBottom: 8 }} />}
          <Typography.Title level={5}>دسترسی مؤثر</Typography.Title>
          <Space wrap>{(r.data.effective as string[]).map((c) => <Tag key={c} color="green">{name(c)}</Tag>)}{r.data.effective.length === 0 && <Tag>بدون دسترسی</Tag>}</Space>
          {r.data.denied.length > 0 && (
            <>
              <Typography.Title level={5} style={{ marginTop: 12 }}>منع‌شده</Typography.Title>
              <Space wrap>{(r.data.denied as string[]).map((c) => <Tag key={c} color="red">{name(c)}</Tag>)}</Space>
            </>
          )}
          <Typography.Title level={5} style={{ marginTop: 12 }}>چرا؟</Typography.Title>
          <Table size="small" rowKey="id" pagination={false} dataSource={r.data.assignments}
            columns={[
              { title: "گیرنده", render: (_, a: any) => PRINCIPAL_LABEL[a.principalType] },
              { title: "سطح", dataIndex: "level" },
              { title: "نوع", render: (_, a: any) => (a.effect === "deny" ? <Tag color="red">منع</Tag> : <Tag>اجازه</Tag>) },
              { title: "وضعیت", render: (_, a: any) => <Tag color={a.matched ? "green" : "default"}>{a.why}</Tag> },
            ]} />
        </div>
      )}
    </>
  );
}
