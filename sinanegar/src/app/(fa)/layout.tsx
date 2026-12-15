import type { Metadata, Viewport } from "next";
import type { ReactNode } from "react";
import { Document } from "@/components/site/document";
import { FA_FONTS } from "@/fonts/fa";
import { siteMetadata, siteViewport } from "@/lib/seo";
import "../globals.css";

export function generateMetadata(): Metadata {
  return siteMetadata("fa");
}
export const viewport: Viewport = siteViewport;

/** Persian — the first language of the house — lives at the root of the site. */
export default function FaRoot({ children }: { children: ReactNode }) {
  return (
    <Document lang="fa" fonts={FA_FONTS}>
      {children}
    </Document>
  );
}
