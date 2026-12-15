import type { Metadata, Viewport } from "next";
import Link from "next/link";
import { Document } from "@/components/site/document";
import { COPY } from "@/content/copy";
import { FA_FONTS } from "@/fonts/fa";
import { siteViewport } from "@/lib/seo";
import "./globals.css";

export const metadata: Metadata = {
  title: `${COPY.fa.notFound.title} — ${COPY.fa.brandShort} · ${COPY.en.notFound.title} — ${COPY.en.brandShort}`,
  robots: { index: false, follow: true },
};
export const viewport: Viewport = siteViewport;

/**
 * Any address that matches no route, in either language: Next skips the layouts and renders this document, so
 * it brings its own styles and fonts. Persian first, English beneath.
 */
export default function GlobalNotFound() {
  const fa = COPY.fa;
  const en = COPY.en;
  return (
    <Document lang="fa" fonts={FA_FONTS}>
      <main className="grid min-h-[100svh] place-items-center py-16">
        <div className="wrap-text text-center">
          <Link href="/" aria-label={fa.brand} className="inline-block">
            <img src="/brand/logo.svg" alt="" width={100} height={97} className="mx-auto w-24" />
          </Link>
          <p className="t-type accent mt-10">۴۰۴</p>
          <h1 className="t-title mt-3">{fa.notFound.title}</h1>
          <p className="t-lede mt-5">{fa.notFound.text}</p>
          <div className="mt-8 flex flex-wrap justify-center gap-3">
            <Link href="/" className="btn">
              {fa.notFound.home}
            </Link>
            <Link href="/works" className="btn btn-line">
              {fa.nav.works}
            </Link>
          </div>
          <div lang="en" dir="ltr" className="mt-12 border-t border-line pt-8" style={{ fontFamily: "var(--font-courier), monospace" }}>
            <p className="text-base">{en.notFound.title}</p>
            <p className="muted mt-2 text-sm">{en.notFound.text}</p>
            <p className="mt-4 text-sm">
              <Link href="/en" className="link">
                {en.notFound.home}
              </Link>
            </p>
          </div>
        </div>
      </main>
    </Document>
  );
}
