import type { Metadata } from "next";
import { HomePage } from "@/components/pages/home-page";
import { homeMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  return homeMeta("fa");
}

export default function Page() {
  return <HomePage lang="fa" />;
}
