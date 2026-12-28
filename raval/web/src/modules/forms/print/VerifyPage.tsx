import { useParams } from "react-router";
import { Alert, Card, Descriptions, Result, Spin } from "antd";
import { useQuery } from "@tanstack/react-query";
import { errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { printApi, type Verification } from "./api";

/**
 * The page a printed record's QR opens (/verify/{token}), for anyone holding the paper, signed in or not: whether this
 * server made the print, of which form and record number and when, and whether the record is still the version printed.
 * It shows no value of the record.
 */
export function VerifyPage() {
  const { token } = useParams();
  const check = useQuery({ queryKey: ["print-verify", token], queryFn: () => printApi.verify(token ?? ""), retry: false });
  return (
    <div className="page" style={{ maxWidth: 720, margin: "0 auto" }}>
      <PageHeader title="صحت‌سنجی سند چاپی" />
      {check.isLoading ? <Spin /> : check.error ? <Alert type="error" title={errorMessage(check.error)} /> : check.data?.valid ? <Genuine v={check.data} /> : (
        <Result status="error" title="این سند را این سامانه چاپ نکرده است"
          subTitle="کد صحت‌سنجی معتبر نیست: سند ساختگی است یا نشانی آن کامل خوانده نشده است." />
      )}
    </div>
  );
}

function Genuine({ v }: { v: Verification }) {
  const state = v.deleted
    ? <Alert type="error" showIcon title="رکورد این سند پس از چاپ حذف شده است." />
    : v.unchanged === false
      ? <Alert type="warning" showIcon title="رکورد پس از چاپ تغییر کرده است؛ این سند نسخهٔ پیشین آن را نشان می‌دهد." />
      : v.unchanged == null
        ? <Alert type="info" showIcon title="این سند پیش از تغییر کلید سامانه چاپ شده است؛ یکی بودن آن با رکورد کنونی را نمی‌توان سنجید." />
        : <Alert type="success" showIcon title="رکورد از زمان چاپ تغییر نکرده است." />;
  return (
    <Card>
      <Result status="success" title="این سند را این سامانه چاپ کرده است" style={{ paddingBottom: 8 }} />
      <div style={{ marginBottom: 16 }}>{state}</div>
      <Descriptions column={1} bordered size="small" items={[
        { key: "org", label: "سازمان", children: v.organization },
        { key: "form", label: "فرم", children: v.form },
        { key: "number", label: "شمارهٔ رکورد", children: v.number ? <span className="ltr">{v.number}</span> : "—" },
        { key: "printed", label: "زمان چاپ", children: formatJalali(v.printedAt, true) },
        { key: "version", label: "نسخهٔ چاپ‌شده", children: faNum(v.recordVersion ?? 0) },
      ]} />
    </Card>
  );
}
