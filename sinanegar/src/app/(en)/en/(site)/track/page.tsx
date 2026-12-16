import type { Metadata } from "next";
import { COPY } from "@/content/copy";
import { TrackPage } from "@/components/pages/track-page";
import { pageMeta } from "@/lib/seo";

type Props = { searchParams: Promise<{ code?: string | string[] }> };

export function generateMetadata(): Metadata {
  const c = COPY.en;
  return { ...pageMeta("en", "/track", c.track.title, c.track.lede), robots: { index: false } };
}

export default async function Page({ searchParams }: Props) {
  // per visitor: the request is read before anything else
  const { code } = await searchParams;
  return <TrackPage lang="en" code={typeof code === "string" ? code : ""} />;
}
