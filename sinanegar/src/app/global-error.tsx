"use client";

import { COPY } from "@/content/copy";
import { FA_FONTS } from "@/fonts/fa";
import "./globals.css";

/**
 * The last resort when even the frame of the site fails: its own document (no layout runs), both languages,
 * «try again» and home. Free of effects, so it always renders.
 */
export default function GlobalError({ error, retry }: { error: Error & { digest?: string }; retry: () => void }) {
  const fa = COPY.fa;
  const en = COPY.en;
  return (
    <html lang="fa" dir="rtl" className={FA_FONTS}>
      <body>
        <title>{`${fa.error.title} — ${fa.brandShort}`}</title>
        <main className="grid min-h-[100svh] place-items-center py-16">
          <div className="wrap-text text-center">
            <img src="/brand/logo.svg" alt={fa.brand} width={100} height={97} className="mx-auto w-24" />
            <h1 className="t-title mt-10">{fa.error.title}</h1>
            <p className="t-lede mt-5">{fa.error.text}</p>
            <div className="mt-8 flex flex-wrap justify-center gap-3">
              <button type="button" className="btn" onClick={() => retry()}>
                {fa.error.retry}
              </button>
              <a href="/" className="btn btn-line">
                {fa.error.home}
              </a>
            </div>
            <div lang="en" dir="ltr" className="mt-12 border-t border-line pt-8" style={{ fontFamily: "var(--font-courier), monospace" }}>
              <p className="text-base">{en.error.title}</p>
              <p className="muted mt-2 text-sm">{en.error.text}</p>
              <p className="mt-4 flex justify-center gap-6 text-sm">
                <button type="button" className="foot-btn" onClick={() => retry()}>
                  {en.error.retry}
                </button>
                <a href="/en" className="link">
                  {en.error.home}
                </a>
              </p>
            </div>
            {error.digest ? (
              <p className="t-type muted mt-10">
                {fa.error.ref} · {en.error.ref}: <span className="ltr">{error.digest}</span>
              </p>
            ) : null}
          </div>
        </main>
      </body>
    </html>
  );
}
