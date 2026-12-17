import type { Metadata } from "next";
import { AccountPage } from "@/components/pages/account-page";
import { COPY } from "@/content/copy";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  return { ...pageMeta("en", "/account", COPY.en.account.title), robots: { index: false } };
}

export default function Page() {
  return <AccountPage lang="en" />;
}
