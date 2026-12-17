import type { Metadata } from "next";
import { ReadPage, readTitle } from "@/components/pages/read-page";
import { pageMeta } from "@/lib/seo";

type Props = { params: Promise<{ slug: string; part: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  const { slug, part } = await params;
  return { ...pageMeta("fa", `/read/${slug}/${part}`, await readTitle("fa", slug, part)), robots: { index: false } };
}

export default async function Page({ params }: Props) {
  const { slug, part } = await params;
  return <ReadPage lang="fa" slug={slug} part={part} />;
}
