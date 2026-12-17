import type { Metadata } from "next";
import { COPY } from "@/content/copy";
import { CartPage } from "@/components/pages/cart-page";
import { pageMeta } from "@/lib/seo";

export function generateMetadata(): Metadata {
  const c = COPY.en;
  return { ...pageMeta("en", "/cart", c.cart.title, c.cart.note), robots: { index: false } };
}

export default function Page() {
  return <CartPage lang="en" />;
}
