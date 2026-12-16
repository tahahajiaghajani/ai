import type { Metadata, Viewport } from "next";
import type { ReactNode } from "react";
import { FontPreload } from "@/components/site/font-preload";
import { siteViewport } from "@/lib/seo";
import "../../globals.css";
import "../../styles/admin.css";

export const metadata: Metadata = {
  title: { default: "پنل مدیریت سینانگار", template: "%s · پنل مدیریت سینانگار" },
  robots: { index: false, follow: false },
};
export const viewport: Viewport = siteViewport;

/**
 * The third root layout of the app: the manager's panel. Persian only, set in Vazirmatn, with none of the public
 * site's effects (no boot script, no smooth scroll) — a working tool. `.ad` on the body turns the shared
 * tokens of globals.css into the panel's own voice (see styles/admin.css).
 */
export default function AdminRoot({ children }: { children: ReactNode }) {
  return (
    <html lang="fa" dir="rtl">
      <body className="ad">
        <FontPreload set="admin" />
        {children}
      </body>
    </html>
  );
}
