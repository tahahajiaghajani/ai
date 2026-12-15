import type { Metadata, Viewport } from "next";
import type { ReactNode } from "react";
import { Document } from "@/components/site/document";
import { EN_FONTS } from "@/fonts/en";
import { siteMetadata, siteViewport } from "@/lib/seo";
import "../../globals.css";

export function generateMetadata(): Metadata {
  return siteMetadata("en");
}
export const viewport: Viewport = siteViewport;

export default function EnRoot({ children }: { children: ReactNode }) {
  return (
    <Document lang="en" fonts={EN_FONTS}>
      {children}
    </Document>
  );
}
