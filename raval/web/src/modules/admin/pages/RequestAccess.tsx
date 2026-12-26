import { useState } from "react";
import { Alert, Button, Card, Form, Input, Result, Select, Space, Spin, Tag, Typography } from "antd";
import { useQuery } from "@tanstack/react-query";
import { useNavigate, useSearchParams } from "react-router";
import { api } from "@/app/api";
import type { Workspace } from "@/app/modules";
import { PageHeader } from "@/components/PageHeader";
import { DateInput as JalaliDateInput } from "../components/DateInput";
import { faNum } from "@/lib/persian";
import { ErrorAlert, SECURABLE_TYPES, run } from "../shared";

/**
 * "Request access" (SharePoint style): reached from an access-denied page with ?securable=<id>, or chosen from the
 * person's workspaces to ask for a higher level. The people who manage the item's permissions decide.
 */
export default function RequestAccessPage() {
  const [params] = useSearchParams();
  const nav = useNavigate();
  const [picked, setPicked] = useState<string | null>(params.get("securable"));
  const [done, setDone] = useState<"manager" | "owners" | null>(null);
  const workspaces = useQuery({ queryKey: ["workspaces"], queryFn: () => api.get<Workspace[]>("/workspaces"), enabled: !params.get("securable") });
  const target = useQuery({ queryKey: ["request-target", picked], queryFn: () => api.get<any>(`/access-requests/target/${picked}`), enabled: !!picked });
  const [form] = Form.useForm();
  const t = target.data;
  if (done)
    return (
      <div className="page">
        <Result status="success" title="درخواست شما فرستاده شد"
          subTitle={done === "manager"
            ? "نخست مدیرتان آن را تأیید می‌کند و سپس مدیران دسترسی این مورد تصمیم می‌گیرند؛ نتیجه را با اعلان دریافت می‌کنید."
            : "مدیران دسترسی این مورد باخبر شدند؛ نتیجه را با اعلان دریافت می‌کنید."}
          extra={<Button type="primary" onClick={() => nav("/my-access?tab=requests")}>درخواست‌های من</Button>} />
      </div>
    );
  return (
    <div className="page">
      <PageHeader title="درخواست دسترسی" />
      <Card size="small" style={{ maxWidth: 720 }}>
        {!params.get("securable") && (
          <Form.Item label="فضای کاری">
            <Select placeholder="فضای کاری که دسترسی بیشتری در آن لازم دارید" value={picked ?? undefined} onChange={setPicked}
              options={(workspaces.data ?? []).map((w) => ({ value: w.securableId, label: w.name }))} />
          </Form.Item>
        )}
        <ErrorAlert error={target.error} />
        {target.isLoading && <Spin />}
        {t && t.enabled === false && <Alert type="warning" showIcon title="درخواست دسترسی در این سامانه خاموش است؛ با مدیر دسترسی‌ها تماس بگیرید." />}
        {t && t.enabled !== false && (
          <>
            <Typography.Paragraph>
              <Tag>{SECURABLE_TYPES[t.securable.type] ?? t.securable.type}</Tag>
              {t.securable.title ?? <span className="muted">موردی که به آن دسترسی ندارید</span>}
            </Typography.Paragraph>
            {(t.mine as string[]).length > 0 && <Typography.Paragraph type="secondary">اکنون بخشی از دسترسی‌ها را دارید ({faNum((t.mine as string[]).length)} مجوز).</Typography.Paragraph>}
            {(t.pending as any[]).length > 0 && (
              <Alert type="info" showIcon style={{ marginBottom: 12 }}
                title={`درخواست «${t.pending[0].levelName}» شما در انتظار ${t.pending[0].status === "manager" ? "تأیید مدیرتان" : "تصمیم"} است.`} />
            )}
            <Form form={form} layout="vertical" onFinish={async (v) => {
              if (await run(() => api.post("/access-requests", { securableId: picked, permissionLevelId: v.level, reason: v.reason, validTo: v.validTo ?? null })))
                setDone(t.manager ? "manager" : "owners");
            }}>
              <Form.Item name="level" label="سطح دسترسی" rules={[{ required: true, message: "سطح را انتخاب کنید" }]}>
                <Select options={(t.levels as any[]).map((l) => ({ value: l.id, label: `${l.name}${l.description ? ` — ${l.description}` : ""}` }))} />
              </Form.Item>
              <Form.Item name="reason" label="دلیل" rules={[{ required: true, message: "دلیل را بنویسید" }]}><Input.TextArea rows={3} /></Form.Item>
              <Form.Item name="validTo" label="تا چه تاریخی لازم است؟ (اختیاری)"><JalaliDateInput /></Form.Item>
              {t.manager && <Typography.Paragraph type="secondary">نخست مدیرتان، {t.manager.name}، درخواست را تأیید می‌کند.</Typography.Paragraph>}
              <Space>
                <Button type="primary" htmlType="submit">فرستادن درخواست</Button>
                <Button onClick={() => nav(-1)}>انصراف</Button>
              </Space>
            </Form>
          </>
        )}
      </Card>
    </div>
  );
}

