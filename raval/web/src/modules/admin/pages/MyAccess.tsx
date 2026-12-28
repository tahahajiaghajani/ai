import { useEffect, useState } from "react";
import { Alert, Badge, Button, Card, Col, Empty, Popconfirm, Row, Switch, Table, Tabs, Tag, Typography } from "antd";
import { PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useNavigate, useSearchParams } from "react-router";
import { api, type Paged } from "@/app/api";
import { useAuth } from "@/app/auth";
import { PageHeader } from "@/components/PageHeader";
import { PrincipalCell } from "@/components/PermissionsPanel";
import { DelegationForm, DelegationList, RequestsTable, ReviewDrawer, ReviewsTable } from "../components/Workflows";
import { GroupMembers } from "./Groups";
import { TokensTable } from "./Security";
import { ErrorAlert, When, run, useRefresh } from "../shared";

/** A person's own access: out-of-office delegations, access requests (mine and to decide), reviews, notification channels, API tokens, groups they own. */
export default function MyAccessPage() {
  const { can, me } = useAuth();
  const [params, setParams] = useSearchParams();
  const nav = useNavigate();
  const approvals = useQuery({ queryKey: ["access-requests", "approvals"], queryFn: () => api.get<any[]>("/access-requests", { box: "approvals" }) });
  const reviews = useQuery({ queryKey: ["access-reviews"], queryFn: () => api.get<any[]>("/access-reviews") });
  const owned = useQuery({ queryKey: ["owned-groups"], queryFn: () => api.get<Paged<any>>("/admin/groups", { owned: true, pageSize: 100 }) });
  const openReviews = (reviews.data ?? []).filter((r) => r.status === "open").length;
  const tab = params.get("tab") ?? "delegations";
  const items = [
    { key: "delegations", label: "جانشینی", children: <MyDelegations me={me.user.id} /> },
    { key: "requests", label: "درخواست‌های من", children: <MyRequests onNew={() => nav("/access/request")} /> },
    { key: "shares", label: "اشتراک‌های من", children: <MyShares /> },
    { key: "approvals", label: <Badge count={approvals.data?.length ?? 0} size="small" offset={[-6, 0]}>در انتظار تصمیم من&nbsp;&nbsp;</Badge>, children: <Approvals /> },
    { key: "reviews", label: <Badge count={openReviews} size="small" offset={[-6, 0]}>بازبینی‌ها&nbsp;&nbsp;</Badge>, children: <MyReviews initial={params.get("review")} /> },
    { key: "notifications", label: "اعلان‌ها", children: <Preferences /> },
    ...(can("integrations") ? [{ key: "tokens", label: "توکن‌های API من", children: <MyTokens /> }] : []),
    ...((owned.data?.items ?? []).length > 0 ? [{ key: "groups", label: "گروه‌های من", children: <OwnedGroups groups={owned.data!.items} /> }] : []),
  ];
  return (
    <div className="page">
      <PageHeader title="دسترسی و جانشینی" />
      <Tabs activeKey={tab} onChange={(k) => setParams({ tab: k }, { replace: true })} destroyOnHidden items={items} />
    </div>
  );
}

function MyDelegations({ me }: { me: string }) {
  const q = useQuery({ queryKey: ["my-delegations"], queryFn: () => api.get<any[]>("/me/delegations") });
  const refresh = useRefresh();
  const [adding, setAdding] = useState(false);
  const active = (q.data ?? []).filter((d) => d.fromUser === me && (d.state === "active" || d.state === "scheduled"));
  const forMe = (q.data ?? []).filter((d) => d.toUser === me && d.state === "active");
  return (
    <>
      {forMe.length > 0 && (
        <Alert type="info" showIcon style={{ marginBottom: 12 }}
          title={`اکنون جانشین ${forMe.map((d) => `«${d.fromName}»`).join("، ")} هستید؛ کارهای آن‌ها در کارتابل شما هم می‌آید.`} />
      )}
      {active.length === 0 && !adding && (
        <Alert type="warning" showIcon style={{ marginBottom: 12 }} title="برای مرخصی یا مأموریت، جانشین تعیین کنید تا کارهای شما معطل نماند."
          action={<Button size="small" type="primary" icon={<PlusOutlined />} onClick={() => setAdding(true)}>تعیین جانشین</Button>} />
      )}
      {(adding || active.length > 0) && (
        <Card size="small" title="جانشین تازه" style={{ marginBottom: 16 }}>
          <DelegationForm onSaved={() => { setAdding(false); refresh("my-delegations"); }} />
        </Card>
      )}
      <ErrorAlert error={q.error} />
      <DelegationList rows={q.data ?? []} loading={q.isLoading} me={me} onRevoke={(id) => run(() => api.del(`/me/delegations/${id}`), "جانشینی لغو شد.", () => refresh("my-delegations"))} />
    </>
  );
}

const ITEM_TYPE: Record<string, string> = { record: "رکورد", document: "سند", folder: "پوشه", instance: "پرونده" };

/** The items a person shared (SharePoint «Share»): with whom, at what level, until when — and taking a share back. */
export function MyShares() {
  const q = useQuery({ queryKey: ["my-shares"], queryFn: () => api.get<any[]>("/sharing/mine") });
  const refresh = useRefresh();
  return (
    <>
      <ErrorAlert error={q.error} />
      <Table size="small" rowKey="id" loading={q.isLoading} dataSource={q.data ?? []} pagination={{ pageSize: 30, hideOnSinglePage: true }}
        locale={{ emptyText: "چیزی را به اشتراک نگذاشته‌اید" }}
        columns={[
          { title: "مورد", render: (_, s: any) => <><Tag>{ITEM_TYPE[s.type] ?? s.type}</Tag>{s.title ?? <Typography.Text type="secondary">موردی که اکنون به آن دسترسی ندارید</Typography.Text>}</> },
          { title: "با", render: (_, s: any) => <PrincipalCell a={s} /> },
          { title: "سطح", dataIndex: "levelName" },
          { title: "تا", render: (_, s: any) => (s.validTo ? <When value={s.validTo} time={false} /> : "بی‌پایان") },
          { title: "از", render: (_, s: any) => <When value={s.grantedAt} time={false} /> },
          {
            title: "",
            width: 110,
            render: (_, s: any) => (
              <Popconfirm title="این اشتراک لغو شود؟" onConfirm={() => run(() => api.del(`/securables/${s.securableId}/permissions/${s.id}`), "اشتراک لغو شد.", () => refresh("my-shares"))}>
                <Button size="small" type="link" danger>لغو اشتراک</Button>
              </Popconfirm>
            ),
          },
        ]} />
    </>
  );
}

function MyRequests({ onNew }: { onNew: () => void }) {
  const q = useQuery({ queryKey: ["access-requests", "mine"], queryFn: () => api.get<any[]>("/access-requests", { box: "mine" }) });
  const refresh = useRefresh();
  return (
    <>
      <Button type="primary" icon={<PlusOutlined />} onClick={onNew} style={{ marginBottom: 12 }}>درخواست دسترسی</Button>
      <ErrorAlert error={q.error} />
      <RequestsTable rows={q.data ?? []} loading={q.isLoading} mode="mine" onChanged={() => refresh("access-requests")} />
    </>
  );
}

function Approvals() {
  const q = useQuery({ queryKey: ["access-requests", "approvals"], queryFn: () => api.get<any[]>("/access-requests", { box: "approvals" }) });
  const refresh = useRefresh();
  return (
    <>
      <Typography.Paragraph type="secondary">درخواست‌هایی که شما مدیر دسترسی‌های مورد آن‌ها هستید.</Typography.Paragraph>
      <ErrorAlert error={q.error} />
      <RequestsTable rows={q.data ?? []} loading={q.isLoading} mode="approvals" onChanged={() => refresh("access-requests")} />
    </>
  );
}

function MyReviews({ initial }: { initial: string | null }) {
  const q = useQuery({ queryKey: ["access-reviews"], queryFn: () => api.get<any[]>("/access-reviews") });
  const [open, setOpen] = useState<string | null>(initial);
  useEffect(() => setOpen(initial), [initial]);
  return (
    <>
      <Typography.Paragraph type="secondary">بازبینی‌هایی که به شما سپرده شده است: برای هر دسترسی یا عضویت «نگه‌داشتن» یا «حذف» را بزنید و در پایان اعمال کنید.</Typography.Paragraph>
      <ErrorAlert error={q.error} />
      <ReviewsTable rows={q.data ?? []} loading={q.isLoading} onOpen={setOpen} />
      <ReviewDrawer id={open} onClose={() => setOpen(null)} />
    </>
  );
}

function Preferences() {
  const q = useQuery({ queryKey: ["my-notification-prefs"], queryFn: () => api.get<any>("/me/notification-preferences") });
  const refresh = useRefresh();
  const d = q.data;
  const save = (items: { kind: string; email: boolean; sms: boolean }[]) =>
    run(() => api.put("/me/notification-preferences", { items }), "ذخیره شد.", () => refresh("my-notification-prefs"));
  if (q.error) return <ErrorAlert error={q.error} />;
  if (!d) return null;
  return (
    <>
      {!d.channels.email && !d.channels.sms && <Alert type="info" showIcon style={{ marginBottom: 12 }} title="ارسال ایمیل و پیامک هنوز در سامانه راه‌اندازی نشده است؛ اعلان‌ها فقط درون روال نمایش داده می‌شوند." />}
      <Row gutter={16} style={{ marginBottom: 12 }}>
        <Col><Typography.Text type="secondary">ایمیل: </Typography.Text>{d.channels.emailAddress ? <span className="ltr">{d.channels.emailAddress}</span> : <Tag>ثبت نشده</Tag>}</Col>
        <Col><Typography.Text type="secondary">همراه: </Typography.Text>{d.channels.mobile ? <span className="ltr">{d.channels.mobile}</span> : <Tag>ثبت نشده</Tag>}</Col>
      </Row>
      <Table size="small" rowKey="kind" pagination={false}
        dataSource={[{ kind: "*", name: "پیش‌فرض همهٔ اعلان‌ها", email: d.defaults.email, sms: d.defaults.sms, mandatoryEmail: false, mandatorySms: false }, ...d.kinds]}
        columns={[
          { title: "نوع اعلان", render: (_, k: any) => (k.kind === "*" ? <b>{k.name}</b> : k.name) },
          {
            title: "ایمیل",
            width: 110,
            render: (_, k: any) => <Switch size="small" checked={k.email} disabled={!d.channels.email || !d.channels.emailAddress || k.mandatoryEmail} onChange={(v) => save([{ kind: k.kind, email: v, sms: k.sms }])} />,
          },
          {
            title: "پیامک",
            width: 110,
            render: (_, k: any) => <Switch size="small" checked={k.sms} disabled={!d.channels.sms || !d.channels.mobile || k.mandatorySms} onChange={(v) => save([{ kind: k.kind, email: k.email, sms: v }])} />,
          },
          { title: "", render: (_, k: any) => (k.mandatoryEmail || k.mandatorySms ? <Tag color="red">اجباری</Tag> : null) },
        ]} />
      <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>اعلان‌ها همیشه درون روال (زنگوله) نمایش داده می‌شوند؛ اینجا ارسال آن‌ها به ایمیل و پیامک را تعیین می‌کنید.</Typography.Paragraph>
    </>
  );
}

/** A person's own tokens, made before tokens became service accounts': they work until they expire and can be revoked,
 * but are neither made nor renewed any more. */
function MyTokens() {
  const q = useQuery({ queryKey: ["my-tokens"], queryFn: () => api.get<any[]>("/me/api-tokens") });
  const refresh = useRefresh();
  return (
    <>
      <Alert type="info" showIcon style={{ marginBottom: 16 }}
        message="توکن API فقط برای حساب سرویس ساخته می‌شود (امنیت و ورود ← توکن‌های API)؛ توکن‌های شخصی پیشین تا پایان عمرشان کار می‌کنند و تازه نمی‌شوند." />
      <TokensTable rows={q.data ?? []} loading={q.isLoading} onRevoke={(id) => run(() => api.del(`/me/api-tokens/${id}`), "توکن باطل شد.", () => refresh("my-tokens"))} />
    </>
  );
}

export function OwnedGroups({ groups }: { groups: any[] }) {
  const [selected, setSelected] = useState<string>(groups[0]?.id);
  const g = groups.find((x) => x.id === selected);
  if (!g) return <Empty />;
  return (
    <>
      <Tabs size="small" activeKey={selected} onChange={setSelected} items={groups.map((x) => ({ key: x.id, label: x.name }))} />
      {/* each group's own list (its search, its page and its members' fields): a person in two of the groups keeps no
          field from one tab to the next, so a date chosen for one group is saved to it, not to the other */}
      <GroupMembers key={g.id} group={g} />
    </>
  );
}
