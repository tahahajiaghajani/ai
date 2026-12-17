import type { Metadata } from "next";
import { COPY } from "@/content/copy";
import { ShopPage } from "@/components/pages/shop-page";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  const c = COPY.en;
  return pageMeta("en", "/shop", c.shop.title, c.shop.lede);
}

export default function Page() {
  return <ShopPage lang="en" />;
}
