import type { Metadata } from "next";
import { LibraryWorkPage, libraryTitle } from "@/components/pages/library-work-page";
import { pageMeta } from "@/lib/seo";

type Props = { params: Promise<{ slug: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  const { slug } = await params;
  return { ...pageMeta("fa", `/library/${slug}`, await libraryTitle("fa", slug)), robots: { index: false } };
}

export default async function Page({ params }: Props) {
  return <LibraryWorkPage lang="fa" slug={(await params).slug} />;
}
