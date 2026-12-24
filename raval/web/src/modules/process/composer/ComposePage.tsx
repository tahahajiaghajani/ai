// «ساخت فرایند با هوش مصنوعی» (docs/spec/COMPOSER.md §7): the description of a whole process, then the person's recent
// compositions. Nothing is created here: the composition is a preview until «ساخت فرایند و فرم‌ها» on its page.
import { useState } from "react";
import { Link, useNavigate, useSearchParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { Alert, Button, Card, Form, Input, Select, Table, Tag, message } from "antd";
import { api, errorMessage } from "@/app/api";
import type { Workspace } from "@/app/modules";
import { PageHeader } from "@/components/PageHeader";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { composerApi, STATUS_LABELS, type CompositionItem } from "./api";

export const MIN_DESCRIPTION = 20;
export const MAX_DESCRIPTION = 8000;

/** Workspaces where the person may design both processes and forms (the composer creates both). */
export const composable = (list: Workspace[]) =>
  list.filter((w) => !w.archivedAt && w.permissions.includes("design_process") && w.permissions.includes("manage_lists"));

export function ComposePage() {
  const nav = useNavigate();
  const [params] = useSearchParams();
  const fixed = params.get("workspaceId") ?? undefined;
  const [form] = Form.useForm();
  const [busy, setBusy] = useState(false);
  const workspaces = useQuery({ queryKey: ["workspaces"], queryFn: () => api.get<Workspace[]>("/workspaces"), staleTime: 60_000, enabled: !fixed });
  const recent = useQuery({ queryKey: ["composer", "list"], queryFn: composerApi.list });
  const choices = composable(workspaces.data ?? []);
  const description = Form.useWatch("description", form) ?? "";

  const submit = async (v: { workspaceId?: string; name?: string; description: string }) => {
    const workspaceId = fixed ?? v.workspaceId;
    if (!workspaceId) return;
    setBusy(true);
    try {
      const r = await composerApi.start({ workspaceId, description: v.description.trim(), name: v.name?.trim() || undefined });
      nav(`/processes/compose/${r.id}`);
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="page">
      <PageHeader title="ساخت فرایند با هوش مصنوعی" subtitle="فرایند، فرم‌ها و مسئول هر مرحله را به فارسی شرح دهید؛ پیش از ساخت، پیش‌نمایش آن را می‌بینید." />
      <Card style={{ marginBottom: 16 }}>
        <Form form={form} layout="vertical" onFinish={submit} initialValues={{ name: params.get("name") ?? "" }}>
          {!fixed && (
            <Form.Item name="workspaceId" label="فضای کاری" rules={[{ required: true, message: "فضای کاری را انتخاب کنید" }]}
              extra={workspaces.isSuccess && choices.length === 0 ? "در هیچ فضای کاری دسترسی طراحی فرایند و فرم را با هم ندارید." : undefined}>
              <Select loading={workspaces.isLoading} options={choices.map((w) => ({ value: w.id, label: w.name }))} placeholder="انتخاب فضای کاری" />
            </Form.Item>
          )}
          <Form.Item name="name" label="نام فرایند (اختیاری)"><Input maxLength={200} /></Form.Item>
          <Form.Item
            name="description" label="شرح فرایند"
            rules={[
              { required: true, message: "شرح فرایند لازم است" },
              { min: MIN_DESCRIPTION, message: `شرح دست‌کم ${faNum(MIN_DESCRIPTION)} نویسه باشد` },
              { max: MAX_DESCRIPTION, message: `شرح حداکثر ${faNum(MAX_DESCRIPTION)} نویسه باشد` },
            ]}
            extra={`${faNum(description.length)} از ${faNum(MAX_DESCRIPTION)} نویسه — مثلاً: «متقاضی فرم درخواست وام را با مبلغ و کد ملی پر می‌کند، کارشناس اعتبارات شعبه بررسی می‌کند و اگر مبلغ بیش از ۵۰۰ میلیون ریال بود رئیس شعبه تأیید می‌کند.»`}
          >
            <Input.TextArea rows={10} placeholder="چه کسی چه کاری می‌کند، چه اطلاعاتی در هر مرحله ثبت می‌شود، شرط‌ها، مهلت‌ها و اطلاع‌رسانی‌ها" />
          </Form.Item>
          <Button type="primary" htmlType="submit" loading={busy}>ساختن</Button>
        </Form>
      </Card>
      <RecentCompositions items={recent.data} loading={recent.isLoading} error={recent.error} />
    </div>
  );
}

function RecentCompositions({ items, loading, error }: { items?: CompositionItem[]; loading: boolean; error: unknown }) {
  if (error) return <Alert type="error" title={errorMessage(error)} />;
  return (
    <Card size="small" title="ساخته‌های اخیر شما">
      <Table<CompositionItem>
        size="small" rowKey="id" loading={loading} dataSource={items ?? []} pagination={false}
        locale={{ emptyText: "هنوز فرایندی با هوش مصنوعی نساخته‌اید." }}
        columns={[
          { title: "نام", render: (_, r) => <Link to={`/processes/compose/${r.id}`}>{r.name || "بی‌نام"}</Link> },
          { title: "وضعیت", width: 150, render: (_, r) => <Tag color={STATUS_LABELS[r.status]?.color}>{STATUS_LABELS[r.status]?.label ?? r.status}</Tag> },
          { title: "زمان", width: 170, render: (_, r) => formatJalali(r.updatedAt, true) },
        ]}
      />
    </Card>
  );
}
