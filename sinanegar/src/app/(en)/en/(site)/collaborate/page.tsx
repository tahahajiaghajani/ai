import type { Metadata } from "next";
import { CollaboratePage } from "@/components/pages/collaborate-page";
import { COPY } from "@/content/copy";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  return pageMeta("en", "/collaborate", COPY.en.collaborate.title, COPY.en.collaborate.lede);
}

export default function Page() {
  return <CollaboratePage lang="en" />;
}
