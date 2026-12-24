import type { Metadata } from "next";
import { CollaboratePage } from "@/components/pages/collaborate-page";
import { COPY } from "@/content/copy";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  return pageMeta("fa", "/collaborate", COPY.fa.collaborate.title, COPY.fa.collaborate.lede);
}

export default function Page() {
  return <CollaboratePage lang="fa" />;
}
