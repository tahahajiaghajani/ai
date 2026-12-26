import { Alert, Space } from "antd";
import type { FormSchema } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";

/** The form agent's answer (`POST /api/forms/ai/generate`, docs/spec/COMPOSER.md §9): nothing is saved. */
export interface GeneratedForm {
  title: string;
  schema: FormSchema;
  /** rules: the description named the fields itself (or no model was there). */
  source: "ai" | "rules";
  warnings: string[];
  /** Labels of the fields taken from the organisation's own forms. */
  reused: string[];
  /** Published forms like this one that the person may see, the likest first. */
  similar: { id: string; key: string; title: string; shared: number }[];
}

export const SOURCE_LABEL = { ai: "ساخته‌شده با هوش مصنوعی", rules: "خوانده‌شده از توصیف" } as const;

/** What the person should know before using it: a form like it that exists, the fields taken from the organisation's, and warnings. */
export function GeneratedNotes({ form }: { form: Pick<GeneratedForm, "warnings" | "reused" | "similar"> }) {
  const similar = form.similar ?? [];
  const reused = form.reused ?? [];
  return (
    <Space orientation="vertical" size={6} style={{ width: "100%", marginBottom: 8 }}>
      {similar.length > 0 && (
        <Alert type="info" showIcon title="فرمی مانند این هست؛ شاید همان کافی باشد"
          description={
            <ul style={{ margin: 0, paddingInlineStart: 18 }}>
              {similar.map((f) => (
                <li key={f.id}>
                  <a href={`/forms/${f.id}/records`} target="_blank" rel="noreferrer">{f.title}</a>
                  {f.shared > 0 && <span className="muted"> ({faNum(f.shared)} فیلد هم‌نام)</span>}
                </li>
              ))}
            </ul>
          } />
      )}
      {reused.length > 0 && <Alert type="success" showIcon title={`از فیلدهای موجود سازمان: ${reused.join("، ")}`} />}
      {form.warnings.map((w) => <Alert key={w} type="warning" showIcon title={w} />)}
    </Space>
  );
}
