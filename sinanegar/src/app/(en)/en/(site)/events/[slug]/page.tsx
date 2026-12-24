import type { Metadata } from "next";
import { EventPage, eventMeta, eventParams } from "@/components/pages/events-item-page";

type Props = { params: Promise<{ slug: string }> };

export const generateStaticParams = eventParams;

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return eventMeta("en", (await params).slug);
}

export default async function Page({ params }: Props) {
  return <EventPage lang="en" slug={(await params).slug} />;
}
