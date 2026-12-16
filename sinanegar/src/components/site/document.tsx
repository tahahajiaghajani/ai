import type { ReactNode } from "react";
import type { Lang } from "@/lib/i18n";
import { BootScript } from "@/components/site/boot-script";
import { FontPreload } from "@/components/site/font-preload";

export function Document({ lang, children }: { lang: Lang; children: ReactNode }) {
  return (
    <html lang={lang} dir={lang === "fa" ? "rtl" : "ltr"} suppressHydrationWarning>
      <head>
        <BootScript />
      </head>
      <body>
        <FontPreload set={lang} />
        {children}
      </body>
    </html>
  );
}
