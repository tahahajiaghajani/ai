import type { Metadata } from "next";
import { ContactPage } from "@/components/pages/contact-page";
import { COPY } from "@/content/copy";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  return pageMeta("fa", "/contact", COPY.fa.contact.title, COPY.fa.contact.lede);
}

export default function Page() {
  return <ContactPage lang="fa" />;
}
