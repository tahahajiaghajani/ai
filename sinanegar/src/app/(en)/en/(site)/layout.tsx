import type { ReactNode } from "react";
import { SiteChrome } from "@/components/site/chrome";

export default function Site({ children }: { children: ReactNode }) {
  return <SiteChrome lang="en">{children}</SiteChrome>;
}
