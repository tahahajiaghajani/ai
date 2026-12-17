import type { Metadata } from "next";
import { WorkPage, workMeta, workParams } from "@/components/pages/works-item-page";

type Props = { params: Promise<{ slug: string }> };

export const generateStaticParams = workParams;

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return workMeta("en", (await params).slug);
}

export default async function Page({ params }: Props) {
  return <WorkPage lang="en" slug={(await params).slug} />;
}
