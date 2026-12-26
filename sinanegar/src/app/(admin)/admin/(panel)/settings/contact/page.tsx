import type { Metadata } from "next";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { readSetting } from "@/lib/settings";
import { ContactForm } from "@/components/admin/settings/contact-form";
import { NoDb, OutIcon, Page } from "@/components/admin/ui";

export const metadata: Metadata = { title: "تماس با ما" };

/** The contact details of the site: the contact page and the foot of every page draw only what is filled in here. */
export default async function ContactSettings() {
  await requireAdminPage();
  if (!hasDb())
    return (
      <Page group="تنظیمات" title="تماس با ما">
        <NoDb />
      </Page>
    );
  const contact = await readSetting("contact");
  return (
    <Page
      group="تنظیمات"
      title="تماس با ما"
      actions={
        <a className="ad-btn ad-btn-line" href="/contact" target="_blank" rel="noopener">
          <OutIcon />
          صفحۀ تماس در سایت
        </a>
      }
    >
      <ContactForm initial={contact} />
    </Page>
  );
}
