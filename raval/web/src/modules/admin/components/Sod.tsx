// Separation of duties (دسترسی‌ها ← تفکیک وظایف): rules that keep two sides apart (two roles or groups, or two
// permission levels on one item), the people who hold both now, and the exceptions accepted for them until a date.
import { useMemo, useState } from "react";
import { Alert, Button, Drawer, Empty, Form, Input, Modal, Popconfirm, Radio, Select, Space, Table, Tag, Typography } from "antd";
import { PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { useAuth } from "@/app/auth";
import { tehranDay } from "@/components/PermissionsPanel";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { DateInput } from "./DateInput";
import { SecurablePicker } from "./SecurablePicker";
import { ErrorAlert, ExportButton, PRINCIPAL_TYPES, ROOT_SECURABLE, SECURABLE_TYPES, When, run, useRefresh } from "../shared";

/** GET /admin/sod/rules: a level rule pairs two permission levels on one securable; the others pair roles and groups. */
export interface SodRule {
  id: string;
  name: string;
  enforcement: "block" | "warn";
  description?: string | null;
  leftType: string;
  leftId: string;
  leftName?: string | null;
  rightType: string;
  rightId: string;
  rightName?: string | null;
  securableId?: string | null;
  securableTitle?: string | null;
  securableType?: string | null;
  updatedAt?: string | null;
  /** exceptions in force */
  exceptions: number;
}

interface SodException { id: string; reason: string; expiresAt: string; createdByName?: string | null }
interface Holder { id: string; username: string; displayName: string; status: string; foundAt?: string | null; exception?: SodException | null }
interface Violation { rule: SodRule; users: Holder[] }
interface Level { id: string; name: string; scope: "object" | "global"; permissions: string[] }
interface Row { key: string; rule: SodRule; user: Holder }

const side = (type: string, name?: string | null) => `${type === "level" ? "سطح" : PRINCIPAL_TYPES[type] ?? type} «${name ?? "—"}»`;
const where = (r: Pick<SodRule, "securableType" | "securableTitle">) => `${SECURABLE_TYPES[r.securableType ?? ""] ?? "مورد"} «${r.securableTitle ?? "—"}»`;

/** What a rule keeps apart, in words: «سمت «ثبت» × گروه «تأیید»»; levels with the item they are held on. */
export const ruleSides = (r: SodRule) => `${side(r.leftType, r.leftName)} × ${side(r.rightType, r.rightName)}${r.securableId ? ` روی ${where(r)}` : ""}`;

const Enforcement = ({ value }: { value: string }) => (value === "block" ? <Tag color="red">جلوگیری</Tag> : <Tag color="orange">هشدار</Tag>);

export function Sod() {
  const { can } = useAuth();
  const manage = can("manage_security");
  const rules = useQuery({ queryKey: ["sod-rules"], queryFn: () => api.get<SodRule[]>("/admin/sod/rules") });
  const violations = useQuery({ queryKey: ["sod-violations"], queryFn: () => api.get<Violation[]>("/admin/sod/violations") });
  const refresh = useRefresh();
  const [editing, setEditing] = useState<Partial<SodRule> | null>(null);
  const [accepting, setAccepting] = useState<Row | null>(null);
  // each opening gets a form of its own (a form reused keeps what the last one left in it)
  const [opened, setOpened] = useState(0);
  const edit = (r: Partial<SodRule>) => { setOpened((n) => n + 1); setEditing(r); };
  const accept = (v: Row) => { setOpened((n) => n + 1); setAccepting(v); };
  const after = () => refresh("sod-rules", "sod-violations");
  const rows: Row[] = (violations.data ?? []).flatMap((v) => v.users.map((user) => ({ key: `${v.rule.id}:${user.id}`, rule: v.rule, user })));
  return (
    <>
      {manage && <Button type="primary" icon={<PlusOutlined />} style={{ marginBottom: 12 }} onClick={() => edit({ enforcement: "block" })}>قاعدهٔ تازه</Button>}
      <ErrorAlert error={rules.error} />
      <Table<SodRule> size="small" rowKey="id" loading={rules.isLoading} dataSource={rules.data ?? []} pagination={false} locale={{ emptyText: "قاعده‌ای تعریف نشده است" }}
        columns={[
          { title: "قاعده", render: (_, r) => <>{r.name}{r.description && <div className="muted" style={{ fontSize: 12 }}>{r.description}</div>}</> },
          { title: "دو سو", render: (_, r) => ruleSides(r) },
          { title: "اجرا", render: (_, r) => <Enforcement value={r.enforcement} /> },
          { title: "استثنای جاری", render: (_, r) => (r.exceptions > 0 ? faNum(r.exceptions) : <span className="muted">—</span>) },
          ...(manage ? [{
            title: "", width: 130, render: (_: unknown, r: SodRule) => (
              <Space size={0}>
                <Button size="small" type="link" onClick={() => edit(r)}>ویرایش</Button>
                <Popconfirm title="قاعده و استثناهای آن حذف شوند؟" onConfirm={() => run(() => api.del(`/admin/sod/rules/${r.id}`), "حذف شد.", after)}>
                  <Button size="small" type="link" danger>حذف</Button>
                </Popconfirm>
              </Space>
            ),
          }] : []),
        ]} />
      <Space style={{ marginTop: 16, marginBottom: 8, width: "100%", justifyContent: "space-between" }}>
        <Typography.Title level={5} style={{ margin: 0 }}>نقض‌های کنونی</Typography.Title>
        <ExportButton path="/admin/sod/violations/export" />
      </Space>
      <ErrorAlert error={violations.error} />
      {rows.length === 0 && !violations.isLoading ? (
        <Empty description="کسی هم‌زمان هر دو سوی یک قاعده را ندارد" />
      ) : (
        <Table<Row> size="small" rowKey="key" loading={violations.isLoading} dataSource={rows} pagination={{ pageSize: 30, hideOnSinglePage: true }}
          columns={[
            { title: "قاعده", render: (_, v) => <Space size={4}><Enforcement value={v.rule.enforcement} />{v.rule.name}</Space> },
            {
              title: "شخص",
              render: (_, v) => (
                <>
                  {v.user.displayName} <span className="muted ltr">{v.user.username}</span>
                  {v.user.status !== "active" && <Tag color="red" style={{ marginInlineStart: 6 }}>غیرفعال</Tag>}
                </>
              ),
            },
            { title: "دیده‌شده از", render: (_, v) => <When value={v.user.foundAt} /> },
            {
              title: "استثنا",
              render: (_, v) => v.user.exception ? (
                <>
                  <Tag color="blue">استثنا تا {formatJalali(v.user.exception.expiresAt)}</Tag>
                  <div className="muted" style={{ fontSize: 12 }}>
                    {v.user.exception.reason}{v.user.exception.createdByName && ` · پذیرنده: ${v.user.exception.createdByName}`}
                  </div>
                </>
              ) : <span className="muted">—</span>,
            },
            ...(manage ? [{
              title: "", width: 170, render: (_: unknown, v: Row) => v.user.exception ? (
                <Popconfirm title="استثنا لغو شود؟" onConfirm={() => run(() => api.del(`/admin/sod/exceptions/${v.user.exception!.id}`), "استثنا لغو شد.", after)}>
                  <Button size="small" type="link" danger>لغو استثنا</Button>
                </Popconfirm>
              ) : (
                <Button size="small" type="link" onClick={() => accept(v)}>پذیرش به‌عنوان استثنا</Button>
              ),
            }] : []),
          ]} />
      )}
      <RuleForm key={`rule-${opened}`} rule={editing} onClose={() => setEditing(null)} onSaved={() => { setEditing(null); after(); }} />
      <ExceptionForm key={`exception-${opened}`} target={accepting} onClose={() => setAccepting(null)} onSaved={() => { setAccepting(null); after(); }} />
    </>
  );
}

/** The pair a rule keeps apart, in an order-free form: the same two sides swapped are the same rule. */
const pairOf = (kind: string, a?: string, b?: string, on?: string | null) => `${kind === "levels" ? on ?? "" : ""}/${[a ?? "", b ?? ""].sort().join("|")}`;
const ref = (p?: Principal | null) => (p?.id ? `${p.type}:${p.id}` : undefined);

function RuleForm({ rule, onClose, onSaved }: { rule: Partial<SodRule> | null; onClose: () => void; onSaved: () => void }) {
  const [form] = Form.useForm();
  const onLevels = rule?.leftType === "level";
  const initial = useMemo<Record<string, any>>(() => {
    if (!rule) return {};
    const principal = (type?: string, id?: string, name?: string | null): Principal | undefined =>
      type && id ? { type: type as Principal["type"], id, name: name ?? "" } : undefined;
    return {
      name: rule.name ?? "", description: rule.description ?? "", enforcement: rule.enforcement ?? "block", kind: onLevels ? "levels" : "principals",
      left: onLevels ? undefined : principal(rule.leftType, rule.leftId, rule.leftName),
      right: onLevels ? undefined : principal(rule.rightType, rule.rightId, rule.rightName),
      securableId: rule.securableId ?? undefined,
      leftLevel: onLevels ? rule.leftId : undefined,
      rightLevel: onLevels ? rule.rightId : undefined,
    };
  }, [rule]);
  const kind: string = Form.useWatch("kind", form) ?? initial.kind ?? "principals";
  const securableId: string | undefined = Form.useWatch("securableId", form);
  const leftLevel: string | undefined = Form.useWatch("leftLevel", form);
  const rightLevel: string | undefined = Form.useWatch("rightLevel", form);
  const left: Principal | undefined = Form.useWatch("left", form);
  const right: Principal | undefined = Form.useWatch("right", form);
  const levels = useQuery({ queryKey: ["permission-levels"], queryFn: () => api.get<Level[]>("/permission-levels"), enabled: !!rule });

  // a global level means something only on the system root
  const levelOptions = (levels.data ?? []).filter((l) => securableId === ROOT_SECURABLE || l.scope === "object").map((l) => ({ value: l.id, label: l.name }));
  const level = (id?: string) => levels.data?.find((l) => l.id === id);
  const covers = (a: Level, b: Level) => b.permissions.every((p) => a.permissions.includes(p));
  const [a, b] = [level(leftLevel), level(rightLevel)];
  const wider = a && b && a.id !== b.id ? (covers(a, b) ? [a, b] : covers(b, a) ? [b, a] : null) : null;

  // other sides make another rule: the exceptions accepted under this one end
  const was = rule?.id
    ? pairOf(onLevels ? "levels" : "principals", onLevels ? rule.leftId : `${rule.leftType}:${rule.leftId}`, onLevels ? rule.rightId : `${rule.rightType}:${rule.rightId}`, rule.securableId)
    : null;
  const now = kind === "levels" ? pairOf(kind, leftLevel, rightLevel, securableId) : pairOf(kind, ref(left), ref(right));
  const ending = was !== null && was !== now && (rule?.exceptions ?? 0) > 0 ? rule!.exceptions! : 0;

  const save = async (v: any) => {
    const sides = v.kind === "levels"
      ? { leftType: "level", leftId: v.leftLevel, rightType: "level", rightId: v.rightLevel, securableId: v.securableId }
      : { leftType: v.left?.type, leftId: v.left?.id, rightType: v.right?.type, rightId: v.right?.id };
    const body = { name: v.name, enforcement: v.enforcement, description: v.description || null, ...sides };
    const ok = rule?.id
      ? await run(() => api.put(`/admin/sod/rules/${rule.id}`, body), "قاعده ذخیره شد.")
      : await run(() => api.post("/admin/sod/rules", body), "قاعده ثبت شد.");
    if (ok) onSaved();
  };
  const required = (message: string) => [{ required: true, message }];
  return (
    <Drawer title={rule?.id ? `قاعدهٔ «${rule.name}»` : "قاعدهٔ تازهٔ تفکیک وظایف"} open={!!rule} onClose={onClose} size={640} destroyOnHidden
      extra={<Button type="primary" onClick={() => form.submit()}>ذخیره</Button>}>
      <Form form={form} layout="vertical" onFinish={save} initialValues={initial}>
        <Form.Item name="name" label="نام قاعده" rules={[{ required: true, whitespace: true, message: "نام قاعده لازم است." }]}>
          <Input placeholder="ثبت و تأیید پرداخت" />
        </Form.Item>
        <Form.Item name="kind" label="دو سو">
          <Radio.Group options={[{ value: "principals", label: "دو سمت یا گروه" }, { value: "levels", label: "دو سطح دسترسی روی یک مورد" }]} />
        </Form.Item>
        {kind === "levels" ? (
          <>
            <Form.Item name="securableId" label="مورد" extra="روی خود مورد و هر چه زیر آن است." rules={required("موردی را که دو سطح روی آن جدا می‌شوند انتخاب کنید.")}>
              <SecurablePicker label={rule?.securableId ? where(rule) : undefined} />
            </Form.Item>
            <Space wrap>
              <Form.Item name="leftLevel" label="سطح اول" rules={required("سطح اول را انتخاب کنید.")}>
                <Select showSearch optionFilterProp="label" style={{ minWidth: 220 }} loading={levels.isLoading} options={levelOptions} />
              </Form.Item>
              <Form.Item name="rightLevel" label="سطح دوم" rules={required("سطح دوم را انتخاب کنید.")}>
                <Select showSearch optionFilterProp="label" style={{ minWidth: 220 }} loading={levels.isLoading} options={levelOptions} />
              </Form.Item>
            </Space>
            {wider && (
              <Alert type="warning" showIcon style={{ marginBottom: 12 }}
                title={`«${wider[0].name}» همهٔ مجوزهای «${wider[1].name}» را دارد: هر کس «${wider[0].name}» را روی این مورد دارد، هر دو سو را دارد.`} />
            )}
          </>
        ) : (
          <Space wrap>
            <Form.Item name="left" label="سوی اول (سمت یا گروه)" rules={required("سوی اول را انتخاب کنید.")}><PrincipalPicker types={["role", "group"]} /></Form.Item>
            <Form.Item name="right" label="سوی دوم (سمت یا گروه)" rules={required("سوی دوم را انتخاب کنید.")}><PrincipalPicker types={["role", "group"]} /></Form.Item>
          </Space>
        )}
        <Form.Item name="enforcement" label="اجرا">
          <Radio.Group options={[{ value: "block", label: "جلوگیری" }, { value: "warn", label: "فقط هشدار (ثبت در رویدادنگار)" }]} />
        </Form.Item>
        <Form.Item name="description" label="توضیح"><Input /></Form.Item>
        {ending > 0 && <Alert type="warning" showIcon title={`با این دو سوی تازه، ${faNum(ending)} استثنای جاری این قاعده لغو می‌شود.`} />}
      </Form>
    </Drawer>
  );
}

/** How many Tehran calendar days after today an exception may run to (SodService.MaxExceptionDays: a year, leap day
 * included); the server takes the chosen day to its end. */
export const EXCEPTION_DAYS = 366;

/** The first and the last day the exception form offers, as the server reads them: Tehran days, not the browser's. */
export const exceptionDays = (now = Date.now()) => ({ first: tehranDay(0, now), last: tehranDay(EXCEPTION_DAYS, now) });

function ExceptionForm({ target, onClose, onSaved }: { target: Row | null; onClose: () => void; onSaved: () => void }) {
  const [form] = Form.useForm();
  const { first, last } = exceptionDays();
  const save = async (v: { reason: string; expiresAt: string }) => {
    if (!target) return;
    const ok = await run(
      () => api.post("/admin/sod/exceptions", { ruleId: target.rule.id, userId: target.user.id, reason: v.reason, expiresAt: v.expiresAt }),
      "استثنا پذیرفته شد.");
    if (ok) onSaved();
  };
  return (
    <Modal open={!!target} title="پذیرش به‌عنوان استثنا" okText="پذیرش استثنا" cancelText="انصراف" onOk={() => form.submit()} onCancel={onClose} destroyOnHidden>
      {target && <Typography.Paragraph>«{target.user.displayName}» هر دو سوی قاعدهٔ «{target.rule.name}» را دارد.</Typography.Paragraph>}
      <Form form={form} layout="vertical" onFinish={save}>
        <Form.Item name="reason" label="دلیل" rules={[{ required: true, whitespace: true, message: "دلیل پذیرش استثنا لازم است." }]}>
          <Input.TextArea rows={2} />
        </Form.Item>
        <Form.Item name="expiresAt" label="تا تاریخ" rules={[{ required: true, message: "تاریخ پایان استثنا لازم است." }]} extra="حداکثر یک سال">
          <DateInput minDate={first} maxDate={last} />
        </Form.Item>
      </Form>
    </Modal>
  );
}
