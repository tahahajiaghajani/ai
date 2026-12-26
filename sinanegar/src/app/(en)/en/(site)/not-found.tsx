import type { Metadata } from "next";
import { NotFoundPage } from "@/components/pages/not-found-page";
import { COPY } from "@/content/copy";

export const metadata: Metadata = { title: COPY.en.notFound.title, robots: { index: false, follow: true } };

/** notFound() inside the site (an unknown book, work or event); unmatched addresses get app/global-not-found.tsx. */
export default function NotFound() {
  return <NotFoundPage lang="en" />;
}
