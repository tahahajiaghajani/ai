import type { ReactNode } from "react";
import type { Lang } from "@/lib/i18n";
import { COPY, navItems } from "@/content/copy";
import { Header } from "@/components/site/header";
import { Footer } from "@/components/site/footer";
import { RevealObserver } from "@/components/site/reveal";
import { SmoothScroll } from "@/components/fx/smooth-scroll";

/** Everything around a public page: the header, the footer and the two quiet helpers of the effects. */
export function SiteChrome({ lang, children }: { lang: Lang; children: ReactNode }) {
  const c = COPY[lang];
  return (
    <>
      <a href="#main" className="sr">
        {lang === "fa" ? "پرش به متن" : "Skip to content"}
      </a>
      <Header lang={lang} items={navItems(lang)} labels={{ brand: c.brand, menu: c.nav.menu, close: c.nav.close, cart: c.nav.cart, other: c.nav.other, track: c.nav.track, login: c.nav.login, library: c.nav.library }} />
      <main id="main">{children}</main>
      <Footer lang={lang} />
      <SmoothScroll />
      <RevealObserver />
    </>
  );
}
