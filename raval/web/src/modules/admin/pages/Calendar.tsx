import { useState } from "react";
import { Alert, Button, Card, Checkbox, Col, Form, Input, InputNumber, Popconfirm, Row, Select, Space, Table, Tag, Typography } from "antd";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { DateInput as JalaliDateInput } from "../components/DateInput";
import { faDigits, faNum } from "@/lib/persian";
import { toJalaali } from "@/lib/jalali";
import { ErrorAlert, SettingsForm, TimeInput, run, timeRule, useRefresh } from "../shared";

// 0 = Saturday … 6 = Friday (CalendarSettings.WorkDays)
const DAYS = ["شنبه", "یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه"];
const KINDS: Record<string, { label: string; color: string }> = {
  official: { label: "رسمی", color: "red" },
  religious: { label: "مذهبی (قمری)", color: "green" },
  organizational: { label: "سازمانی", color: "blue" },
};

function currentJalaliYear() {
  const d = new Date(Date.now() + 210 * 60_000);
  return toJalaali(d.getUTCFullYear(), d.getUTCMonth() + 1, d.getUTCDate()).jy;
}

export default function CalendarPage() {
  return (
    <div className="page">
      <PageHeader title="تقویم کاری" />
      <Row gutter={16}>
        <Col xs={24} xl={9}>
          <SettingsForm section="calendar" title="روزها و ساعت کاری">
            <Form.Item name="workDays" label="روزهای کاری">
              <Checkbox.Group options={DAYS.map((d, i) => ({ value: i, label: d }))} />
            </Form.Item>
            <Space wrap>
              <Form.Item name="workStart" label="آغاز ساعت کاری" rules={[timeRule]}><TimeInput /></Form.Item>
              <Form.Item name="workEnd" label="پایان ساعت کاری" rules={[timeRule]}><TimeInput /></Form.Item>
            </Space>
            <Typography.Paragraph type="secondary">مهلت کارها و سطح خدمت (SLA) فرایندها با این روزها، ساعت‌ها و تعطیلات حساب می‌شود.</Typography.Paragraph>
          </SettingsForm>
        </Col>
        <Col xs={24} xl={15}>
          <Holidays />
        </Col>
      </Row>
    </div>
  );
}

function Holidays() {
  const [year, setYear] = useState(currentJalaliYear());
  const q = useQuery({ queryKey: ["holidays", year], queryFn: () => api.get<any>("/admin/holidays", { year }) });
  const refresh = useRefresh();
  const [form] = Form.useForm();
  const [text, setText] = useState("");
  const [replace, setReplace] = useState(false);
  const [importResult, setImportResult] = useState<any>(null);
  const after = () => refresh("holidays");
  return (
    <Card size="small" title="تعطیلات"
      extra={
        <Space>
          <span>سال</span>
          <InputNumber min={1390} max={1500} value={year} onChange={(v) => v && setYear(v)} />
          <Popconfirm title={`تعطیلات ثابت خورشیدی سال ${faDigits(year)} افزوده شود؟`} onConfirm={() => run(() => api.post(`/admin/holidays/fixed/${year}`), "تعطیلات ثابت افزوده شد.", after)}>
            <Button>تعطیلات ثابت سال</Button>
          </Popconfirm>
        </Space>
      }>
      <ErrorAlert error={q.error} />
      <Form form={form} layout="inline" style={{ marginBottom: 12, rowGap: 8 }} initialValues={{ kind: "official" }}
        onFinish={async (v) => { if (await run(() => api.post("/admin/holidays", { day: v.day, title: v.title, kind: v.kind }), "تعطیلی ثبت شد.", after)) form.resetFields(); }}>
        <Form.Item name="day" rules={[{ required: true, message: "تاریخ" }]}><JalaliDateInput placeholder="تاریخ" /></Form.Item>
        <Form.Item name="title" rules={[{ required: true, message: "عنوان" }]}><Input placeholder="عنوان" /></Form.Item>
        <Form.Item name="kind"><Select style={{ width: 150 }} options={Object.entries(KINDS).map(([v, k]) => ({ value: v, label: k.label }))} /></Form.Item>
        <Button type="primary" htmlType="submit">افزودن</Button>
      </Form>
      <Table size="small" rowKey="day" loading={q.isLoading} dataSource={q.data?.items ?? []} pagination={false} locale={{ emptyText: "تعطیلی‌ای برای این سال ثبت نشده است" }}
        columns={[
          { title: "تاریخ", render: (_, h: any) => <span className="num">{faDigits(h.jalali)}</span> },
          { title: "روز", dataIndex: "weekday" },
          { title: "عنوان", dataIndex: "title" },
          { title: "نوع", dataIndex: "kind", render: (k) => <Tag color={KINDS[k]?.color}>{KINDS[k]?.label ?? k}</Tag> },
          { title: "", width: 70, render: (_, h: any) => <Popconfirm title="حذف شود؟" onConfirm={() => run(() => api.del(`/admin/holidays/${h.day}`), "حذف شد.", after)}><Button size="small" type="link" danger>حذف</Button></Popconfirm> },
        ]} />
      <Card size="small" type="inner" title="ورود فهرست سالانه (تعطیلات قمری و سازمانی)" style={{ marginTop: 16 }}>
        <Input.TextArea rows={5} value={text} onChange={(e) => setText(e.target.value)} placeholder={"هر سطر یک تعطیلی:\n۱۴۰۵/۰۱/۰۱ نوروز\n1405/12/19 عید فطر (قمری)"} />
        <Space style={{ marginTop: 8 }}>
          <Checkbox checked={replace} onChange={(e) => setReplace(e.target.checked)}>جایگزینی تعطیلات بازهٔ همین فهرست</Checkbox>
          <Button disabled={!text.trim()} onClick={async () => {
            const r = await run(() => api.post<any>("/admin/holidays/import", { text, replace }), undefined, after);
            if (r) { setImportResult(r); if (r.errors.length === 0) setText(""); }
          }}>ثبت فهرست</Button>
        </Space>
        {importResult && (
          <Alert style={{ marginTop: 8 }} type={importResult.errors.length ? "warning" : "success"} showIcon
            title={`${faNum(importResult.saved)} تعطیلی ثبت شد${importResult.errors.length ? `؛ ${faNum(importResult.errors.length)} سطر خوانده نشد` : ""}`}
            description={(importResult.errors as any[]).map((e) => `سطر ${faNum(e.line)}: ${e.text}`).join("\n")} />
        )}
      </Card>
    </Card>
  );
}

