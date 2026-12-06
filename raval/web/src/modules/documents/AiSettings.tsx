// The AI part of a library's settings: its classification, the AI switch (turned on after an access review), automatic
// summaries and whom the AI is off for. Classification, switch and exclusions are for holders of «مدیریت دسترسی»
// (server: Modules/Documents/AiGovernance.cs).
import { useState } from "react";
import { Alert, Col, Form, Modal, Row, Select, Switch, Table, Tag, Typography, message } from "antd";
import { api, errorMessage } from "@/app/api";
import { PRINCIPAL_LABEL, PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { faNum } from "@/lib/persian";
import type { AiExclusion, AiReview, AiReviewGrant, LibrarySettings, Sensitivity } from "./types";

export const SENSITIVITY_LABEL: Record<Sensitivity, string> = { public: "عمومی", internal: "داخلی", confidential: "محرمانه", secret: "سری" };

/** Confidential or secret: never given to a model. */
export const isClosed = (s: Pick<LibrarySettings, "sensitivity">) => s.sensitivity === "confidential" || s.sensitivity === "secret";

/** The library's tags on its card: classification (other than «داخلی») and whether its AI is on. */
export function AiTags({ settings }: { settings: LibrarySettings }) {
  const closed = isClosed(settings);
  return (
    <>
      {settings.sensitivity && settings.sensitivity !== "internal" && (
        <Tag color={closed ? "red" : "green"}>{SENSITIVITY_LABEL[settings.sensitivity]}</Tag>
      )}
      {settings.aiEnabled && !closed ? <Tag color="blue">هوش مصنوعی</Tag> : <Tag>بدون هوش مصنوعی</Tag>}
    </>
  );
}

/**
 * Classification, AI switch, automatic summaries and exclusions. Without <c>libraryId</c> (a new library) only the
 * classification: the AI is turned on later in the library's settings, after the access review.
 */
export function AiSettings({ value, onChange, canGovern, libraryId }: {
  value: LibrarySettings;
  onChange: (v: LibrarySettings) => void;
  /** holds «مدیریت دسترسی» on the library (on the workspace for a new one) */
  canGovern: boolean;
  libraryId?: string;
}) {
  const set = (patch: Partial<LibrarySettings>) => onChange({ ...value, ...patch });
  const [review, setReview] = useState<AiReview | null>(null);
  const [checking, setChecking] = useState(false);
  const closed = isClosed(value);

  const openReview = async () => {
    setChecking(true);
    try {
      setReview(await api.get<AiReview>(`/libraries/${libraryId}/ai-review`));
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setChecking(false);
    }
  };

  return (
    <>
      <Row gutter={16}>
        <Col xs={24} md={12}>
          <Form.Item label="طبقه‌بندی" extra={closed ? "اسناد محرمانه و سری به هیچ مدل هوش مصنوعی داده نمی‌شوند." : undefined}>
            <Select<Sensitivity> value={value.sensitivity ?? "internal"} disabled={!canGovern} aria-label="طبقه‌بندی"
              onChange={(v) => set(isClosed({ sensitivity: v }) ? { sensitivity: v, aiEnabled: false, autoSummary: false } : { sensitivity: v })}
              options={(Object.keys(SENSITIVITY_LABEL) as Sensitivity[]).map((k) => ({ value: k, label: SENSITIVITY_LABEL[k] }))} />
          </Form.Item>
        </Col>
        {libraryId && (
          <>
            <Col xs={24} md={12}>
              <Form.Item label="هوش مصنوعی روی اسناد (جست‌وجوی معنایی، پاسخ و خلاصه)">
                <Switch checked={value.aiEnabled} loading={checking} disabled={!canGovern || closed} aria-label="هوش مصنوعی"
                  onChange={(on) => (on ? openReview() : set({ aiEnabled: false, autoSummary: false }))} />
              </Form.Item>
            </Col>
            <Col xs={24} md={12}>
              <Form.Item label="خلاصهٔ خودکار اسناد">
                <Switch checked={value.autoSummary} disabled={!value.aiEnabled || closed} aria-label="خلاصهٔ خودکار"
                  onChange={(v) => set({ autoSummary: v })} />
              </Form.Item>
            </Col>
            {value.aiEnabled && canGovern && (
              <Col xs={24}>
                <Form.Item label="هوش مصنوعی برای این افراد خاموش باشد">
                  <PrincipalPicker multiple types={["user", "group", "org_unit", "role"]} style={{ width: "100%" }}
                    value={(value.aiExcluded ?? []).map((x) => ({ type: x.type, id: x.id, name: x.name ?? "" }))}
                    onChange={(v: Principal[]) => set({ aiExcluded: v.map((p) => ({ type: p.type, id: p.id!, name: p.name }) as AiExclusion) })} />
                </Form.Item>
              </Col>
            )}
          </>
        )}
      </Row>
      <Modal title="روشن کردن هوش مصنوعی این کتابخانه" open={!!review} okText="روشن شود" cancelText="انصراف" width={760} destroyOnHidden
        onCancel={() => setReview(null)} onOk={() => { set({ aiEnabled: true }); setReview(null); }}>
        {review && <ReviewBody review={review} />}
      </Modal>
    </>
  );
}

/** What turning the AI on opens up: who reads the library (answers are drawn from what each person reads). */
function ReviewBody({ review }: { review: AiReview }) {
  return (
    <>
      <Typography.Paragraph>
        متن اسناد این کتابخانه به مدل‌های هوش مصنوعی داده می‌شود (جست‌وجوی معنایی، پاسخ و خلاصه) و هر کس آن‌ها را بخواند، در
        «پرسش از اسناد» پاسخ‌هایی ساخته‌شده از آن‌ها می‌گیرد. خوانندگان: {faNum(review.readers)} نفر.
      </Typography.Paragraph>
      {review.warnings.map((w) => <Alert key={w} type="warning" showIcon title={w} style={{ marginBottom: 8 }} />)}
      <Table<AiReviewGrant> size="small" pagination={false} dataSource={review.grants}
        rowKey={(g) => `${g.principalType}:${g.principalId ?? ""}:${g.level}`}
        columns={[
          { title: "دسترسی‌دار", key: "who", render: (_, g) => <><Tag>{PRINCIPAL_LABEL[g.principalType]}</Tag>{g.name}</> },
          { title: "سطح", dataIndex: "level", render: (v: string, g) => <>{v}{g.conditional && <Tag style={{ marginInlineStart: 6 }}>با شرط</Tag>}</> },
          {
            title: "نفر", dataIndex: "people", width: 120,
            render: (n: number, g) => <>{faNum(n)}{g.large && <Tag color="red" style={{ marginInlineStart: 6 }}>گسترده</Tag>}</>,
          },
          { title: "هوش مصنوعی", dataIndex: "ai", width: 110, render: (v: boolean) => (v ? "دارد" : "ندارد") },
        ]} />
      <Typography.Text type="secondary">
        پوشه‌ها و اسناد با دسترسی جداگانه: {faNum(review.uniqueFolders + review.uniqueDocuments)}
      </Typography.Text>
    </>
  );
}
