import type { Metadata } from "next";
import { ShopItemPage, shopItemMeta, shopItemParams } from "@/components/pages/shop-item-page";

type Props = { params: Promise<{ slug: string }> };

export const generateStaticParams = shopItemParams;

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return shopItemMeta("en", (await params).slug);
}

export default async function Page({ params }: Props) {
  return <ShopItemPage lang="en" slug={(await params).slug} />;
}
