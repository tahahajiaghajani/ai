import type { Metadata } from "next";
import { AboutPage } from "@/components/pages/about-page";
import { COPY } from "@/content/copy";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  return pageMeta("en", "/about", COPY.en.about.title, COPY.en.about.lede);
}

export default function Page() {
  return <AboutPage lang="en" />;
}
