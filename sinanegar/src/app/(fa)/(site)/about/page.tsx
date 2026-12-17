import type { Metadata } from "next";
import { AboutPage } from "@/components/pages/about-page";
import { COPY } from "@/content/copy";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  return pageMeta("fa", "/about", COPY.fa.about.title, COPY.fa.about.lede);
}

export default function Page() {
  return <AboutPage lang="fa" />;
}
