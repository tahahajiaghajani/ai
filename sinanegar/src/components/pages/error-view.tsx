"use client";

import { COPY } from "@/content/copy";
import { href, type Lang } from "@/lib/i18n";

export function ErrorView({ lang, error, retry }: { lang: Lang; error: Error & { digest?: string }; retry: () => void }) {
  const c = COPY[lang];
  return (
    <section className="section">
      <div className="wrap-text text-center">
        <p className="t-type accent">×</p>
        <h1 className="t-title mt-3">{c.error.title}</h1>
        <p className="t-lede mt-5">{c.error.text}</p>
        <div className="mt-9 flex flex-wrap justify-center gap-3">
          <button type="button" className="btn" onClick={() => retry()}>
            {c.error.retry}
          </button>
          <a href={href(lang, "/")} className="btn btn-line">
            {c.error.home}
          </a>
        </div>
        {error.digest ? (
          <p className="t-type muted mt-10">
            {c.error.ref}: <span className="ltr">{error.digest}</span>
          </p>
        ) : null}
      </div>
    </section>
  );
}
