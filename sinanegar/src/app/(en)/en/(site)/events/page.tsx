import type { Metadata } from "next";
import { COPY } from "@/content/copy";
import { EventsPage } from "@/components/pages/events-page";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  const c = COPY.en;
  return pageMeta("en", "/events", c.events.title, c.events.lede);
}

export default function Page() {
  return <EventsPage lang="en" />;
}
