import type { Metadata } from "next";
import { LibraryPage } from "@/components/pages/library-page";
import { COPY } from "@/content/copy";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  const t = COPY.en.library;
  return { ...pageMeta("en", "/library", t.title, t.lede), robots: { index: false } };
}

export default async function Page({ searchParams }: { searchParams: Promise<{ kind?: string | string[] }> }) {
  return <LibraryPage lang="en" kind={(await searchParams).kind} />;
}
