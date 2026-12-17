import type { Metadata } from "next";
import { COPY } from "@/content/copy";
import { ServicesPage } from "@/components/pages/services-page";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  const c = COPY.en;
  return pageMeta("en", "/services", c.services.title, c.services.lede);
}

export default function Page() {
  return <ServicesPage lang="en" />;
}
