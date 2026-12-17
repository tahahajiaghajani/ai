import type { Metadata } from "next";
import { AccountDoorPage } from "@/components/pages/account-login-page";
import { COPY } from "@/content/copy";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  const t = COPY.en.account;
  return { ...pageMeta("en", "/account/login", t.loginTitle, t.loginLede), robots: { index: false } };
}

export default async function Page({ searchParams }: { searchParams: Promise<{ next?: string | string[] }> }) {
  return <AccountDoorPage lang="en" door="login" next={(await searchParams).next} />;
}
