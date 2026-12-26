import type { Metadata } from "next";
import { COPY } from "@/content/copy";
import { WorksPage } from "@/components/pages/works-page";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  const c = COPY.en;
  return pageMeta("en", "/works", c.works.title, c.works.lede);
}

export default function Page() {
  return <WorksPage lang="en" />;
}
