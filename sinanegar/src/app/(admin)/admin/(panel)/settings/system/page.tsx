import type { Metadata } from "next";
import { requireAdminPage } from "@/lib/admin-auth";
import { faNum } from "@/lib/i18n";
import { systemStatus, type Mark } from "@/components/admin/settings/status";
import { Notice, Page } from "@/components/admin/ui";

export const metadata: Metadata = { title: "وضعیت سامانه" };

const MARKS: Record<Mark, string> = { ok: "درست", warn: "نیازمند نگاه", off: "خاموش" };

/**
 * What the installation is standing on: the database, where pictures and digital works are kept, membership,
 * the keys and the address. Read-only: each of these is set by an environment variable at the host, named
 * beside its line. No value of a secret is ever printed.
 */
export default async function SystemStatus() {
  await requireAdminPage();
  const rows = await systemStatus();
  const warn = rows.filter((r) => r.mark === "warn").length;
  return (
    <Page group="تنظیمات" title="وضعیت سامانه" narrow>
      <p className="ad-st-sum" data-warn={warn ? "" : undefined}>
        {warn ? `${faNum(warn)} مورد نگاهی می‌خواهد.` : "همه‌چیز سر جای خود است."}
      </p>
      <ul className="ad-st-sys">
        {rows.map((r) => (
          <li key={r.key} data-mark={r.mark}>
            <span className="ad-st-mark" role="img" aria-label={MARKS[r.mark]} title={MARKS[r.mark]} />
            <div>
              <h2>
                {r.title}
                <b dir="auto">{r.state}</b>
              </h2>
              <p>{r.text}</p>
              <p className="ad-st-vars">
                <span>متغیر محیطی</span>
                {r.vars.map((v) => (
                  <code key={v} className="ad-code">
                    {v}
                  </code>
                ))}
              </p>
            </div>
          </li>
        ))}
      </ul>
      <Notice title="این صفحه تنها نشان می‌دهد.">
        هر یک از این‌ها با «متغیر محیطی» در تنظیمات میزبان (Environment Variables) گذاشته می‌شود و پس از استقرار دوبارۀ سایت به‌کار می‌افتد. مقدار هیچ کلید و گذرواژه‌ای این‌جا نشان داده نمی‌شود.
      </Notice>
    </Page>
  );
}
