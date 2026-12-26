import type { Metadata } from "next";
import { notFound } from "next/navigation";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { faNum } from "@/lib/i18n";
import { megabytes } from "@/lib/part-types";
import { adminRequest, KIND_LABELS } from "@/lib/requests";
import { RequestForm } from "@/components/admin/requests/request-form";
import { when } from "@/components/admin/orders/words";
import { Block, ClipIcon, Details, NoDb, Page, RequestPill } from "@/components/admin/ui";

export const metadata: Metadata = { title: "درخواست" };

type Props = { params: Promise<{ id: string }> };

/** One request or message: everything the visitor sent, the attachment, its status and the manager's note. */
export default async function RequestPage({ params }: Props) {
  await requireAdminPage();
  const { id } = await params;
  const back = { href: "/admin/requests", label: "درخواست‌ها و پیام‌ها" };
  if (!hasDb())
    return (
      <Page group="مخاطبان" back={back} title="درخواست">
        <NoDb />
      </Page>
    );
  // opening a new request marks it «دیده‌شده» (the library does)
  const found = await adminRequest(id);
  if (!found) notFound();
  const { request: r, file } = found;
  const message = r.kind === "message";
  // only an ordinary web address becomes a link; anything else is shown as it was typed
  const web = /^https?:\/\/[^\s]+$/i.test(r.link);

  return (
    <Page
      group="مخاطبان"
      back={back}
      title={
        <>
          {message ? "پیام" : "درخواست همکاری"} <span className="ad-mono">{r.code}</span>
        </>
      }
      actions={<RequestPill status={r.status} />}
    >
      <div className="ad-pp-split">
        <div className="ad-pp-main">
          <Block title={r.subject || (message ? "متن پیام" : "متن درخواست")} note={KIND_LABELS[r.kind] ?? r.kind}>
            {r.message ? (
              <p className="ad-pp-letter" dir="auto">
                {r.message}
              </p>
            ) : (
              <p className="ad-muted">متنی نوشته نشده است.</p>
            )}
            {file ? (
              <a className="ad-pp-attach" href={`/admin/files/${file.id}`} download>
                <ClipIcon />
                <span>
                  <b className="ad-mono">{file.name}</b>
                  <small>پروندۀ پیوست · {faNum(megabytes(file.size))} · دریافت</small>
                </span>
              </a>
            ) : r.file ? (
              <p className="ad-muted ad-pp-gone">پروندۀ پیوست این درخواست دیگر در دست نیست.</p>
            ) : null}
          </Block>
        </div>

        <aside className="ad-pp-side">
          <Block title="فرستنده">
            <Details
              rows={[
                ["نام", <span dir="auto">{r.name}</span>],
                ["سازمان", r.org ? <span dir="auto">{r.org}</span> : null],
                [
                  "تلفن",
                  r.phone ? (
                    <a className="ad-link ad-mono" href={`tel:${r.phone}`}>
                      {r.phone}
                    </a>
                  ) : null,
                ],
                [
                  "ایمیل",
                  r.email ? (
                    <a className="ad-link ad-mono" href={`mailto:${r.email}`}>
                      {r.email}
                    </a>
                  ) : null,
                ],
                [
                  "پیوند",
                  r.link ? (
                    web ? (
                      <a className="ad-link ad-mono" href={r.link} target="_blank" rel="noopener noreferrer nofollow">
                        {r.link}
                      </a>
                    ) : (
                      <span className="ad-mono">{r.link}</span>
                    )
                  ) : null,
                ],
                ["نوع", KIND_LABELS[r.kind] ?? r.kind],
                ["زبان", r.lang === "en" ? "انگلیسی" : null],
                ["رسید", when(r.createdAt)],
              ]}
            />
          </Block>
          <Block title="وضعیت و یادداشت">
            <RequestForm id={r.id} status={r.status} note={r.adminNote} hasFile={!!file} />
          </Block>
        </aside>
      </div>
    </Page>
  );
}
