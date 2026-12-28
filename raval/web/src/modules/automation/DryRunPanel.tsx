import { useState } from "react";
import { Alert, Button, Card, Descriptions, Select, Space, Tag, Typography } from "antd";
import { ExperimentOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { errorMessage } from "@/app/api";
import { automationApi, type DryRunResult, type Rule } from "./api";
import { ActionLogView } from "./parts";

/** «آزمایش روی یک رکورد»: what the rule as edited would do on a chosen record now — nothing is written or sent. */
export function DryRunPanel({ rule, ruleId }: { rule: Rule; ruleId?: string }) {
  const [formId, setFormId] = useState<string | undefined>(rule.formId ?? undefined);
  const [q, setQ] = useState("");
  const [recordId, setRecordId] = useState<string>();
  const [result, setResult] = useState<DryRunResult>();
  const [error, setError] = useState<string>();
  const [running, setRunning] = useState(false);
  const form = rule.formId ?? formId;
  const forms = useQuery({ queryKey: ["automation-forms", rule.workspaceId], queryFn: () => automationApi.forms(rule.workspaceId), enabled: !rule.formId });
  const records = useQuery({ queryKey: ["automation-dry-records", form, q], queryFn: () => automationApi.records(form!, q), enabled: !!form });

  const run = async () => {
    if (!recordId) return;
    setRunning(true);
    setError(undefined);
    try {
      setResult(await automationApi.dryRun(rule, recordId, ruleId));
    } catch (e) {
      setResult(undefined);
      setError(errorMessage(e));
    } finally {
      setRunning(false);
    }
  };

  const flag = (v: boolean | null | undefined, yes: string, no: string) =>
    v === null || v === undefined ? <Tag>نامشخص</Tag> : v ? <Tag color="green">{yes}</Tag> : <Tag color="orange">{no}</Tag>;

  return (
    <Card size="small" title={<Space><ExperimentOutlined />آزمایش روی یک رکورد</Space>} style={{ position: "sticky", top: 12 }}>
      <Typography.Paragraph type="secondary" style={{ fontSize: 12 }}>
        قاعده همان‌طور که اکنون در ویرایشگر است، با هویت اجرا روی رکورد انتخابی آزموده می‌شود؛ هیچ تغییری ذخیره نمی‌شود، اعلانی نمی‌رود و وب‌هوکی فرستاده نمی‌شود.
      </Typography.Paragraph>
      <Space direction="vertical" style={{ width: "100%" }}>
        {!rule.formId && (
          <Select style={{ width: "100%" }} placeholder="فرم" value={formId} onChange={(v) => { setFormId(v); setRecordId(undefined); }}
            options={(forms.data ?? []).filter((f) => f.currentVersion).map((f) => ({ value: f.id, label: f.title }))} />
        )}
        <Select style={{ width: "100%" }} showSearch filterOption={false} onSearch={setQ} loading={records.isFetching} disabled={!form}
          placeholder="جستجوی رکورد با شماره یا عنوان" value={recordId} onChange={setRecordId}
          options={(records.data?.items ?? []).map((r) => ({ value: r.id, label: [r.number, r.title].filter(Boolean).join(" — ") || r.id }))} />
        <Button type="primary" block icon={<ExperimentOutlined />} disabled={!recordId} loading={running} onClick={run}>آزمایش</Button>
      </Space>
      {error && <Alert style={{ marginTop: 12 }} type="error" showIcon message={error} />}
      {result && !result.valid && (
        <Alert style={{ marginTop: 12 }} type="error" showIcon message="قاعده درست نیست"
          description={<ul style={{ margin: 0 }}>{Object.values(result.errors ?? {}).flat().map((e) => <li key={e}>{e}</li>)}</ul>} />
      )}
      {result?.valid && (
        <div style={{ marginTop: 12 }}>
          <Descriptions size="small" column={1} bordered>
            <Descriptions.Item label="رکورد">{[result.record?.number, result.record?.title].filter(Boolean).join(" — ")}</Descriptions.Item>
            <Descriptions.Item label="رویداد">{result.event}</Descriptions.Item>
            <Descriptions.Item label="محرک">{flag(result.triggerMatched, "جور است", "با رویداد جور نیست")}</Descriptions.Item>
            <Descriptions.Item label="شرط">{flag(result.conditionMet, "برقرار است", "برقرار نیست")}</Descriptions.Item>
          </Descriptions>
          {result.wouldRun ? (
            <Alert style={{ marginTop: 8 }} type="success" showIcon message="در اجرای واقعی این کارها انجام می‌شد:" />
          ) : (
            <Alert style={{ marginTop: 8 }} type="warning" showIcon message="در اجرای واقعی قاعده روی این رکورد کاری نمی‌کرد؛ اقدام‌ها فقط برای آزمایش نشان داده شده‌اند." />
          )}
          {result.error && <Alert style={{ marginTop: 8 }} type="error" showIcon message={result.error} />}
          <ActionLogView actions={result.actions ?? []} />
        </div>
      )}
    </Card>
  );
}
