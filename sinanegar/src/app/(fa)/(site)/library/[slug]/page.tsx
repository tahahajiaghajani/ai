import type { Metadata } from "next";
import { LibraryWorkPage } from "@/components/pages/library-work-page";
import { COPY } from "@/content/copy";
import { pageMeta } from "@/lib/seo";

type Props = { params: Promise<{ slug: string }> };

/** the title of a member's own work is not looked up here: the page is private and never indexed */
export async function generateMetadata({ params }: Props): Promise<Metadata> {
  const { slug } = await params;
  return { ...pageMeta("fa", `/library/${slug}`, COPY.fa.library.title), robots: { index: false } };
}

export default async function Page({ params }: Props) {
  return <LibraryWorkPage lang="fa" slug={(await params).slug} />;
}
