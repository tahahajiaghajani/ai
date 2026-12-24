import type { ReactNode } from "react";
import { COPY } from "@/content/copy";
import { num, type Lang } from "@/lib/i18n";

/**
 * The desk of the two doors (signing in, joining): the membership card — a bordered sheet with the house's name,
 * typed labels and a stamped corner — and beside it, in a few quiet lines, what the card is good for.
 */
export function MemberDesk({ lang, seal, children, foot }: { lang: Lang; seal: string; children: ReactNode; foot?: ReactNode }) {
  const c = COPY[lang];
  return (
    <section className="member-desk band-mist">
      <div className="wrap member-desk-grid">
        <div className="member-card">
          <span className="member-seal" aria-hidden="true">
            <i>{c.brandShort}</i>
            <b>{seal}</b>
            <i>{c.home.est}</i>
          </span>
          <div className="member-card-head">
            <img src="/brand/logo.svg" alt="" width={100} height={97} />
            <p>
              <strong>{c.brand}</strong>
              <span>{c.account.card}</span>
            </p>
          </div>
          {children}
          {foot ? <div className="member-card-foot">{foot}</div> : null}
        </div>
        <aside className="member-gives" aria-labelledby="member-gives">
          <h2 id="member-gives" className="kicker">
            {c.account.givesTitle}
          </h2>
          <ol className="index">
            {c.account.gives.map((line, i) => (
              <li key={i}>
                <div>
                  <span className="n">{num(lang, String(i + 1).padStart(2, "0"))}</span>
                  <p>{line}</p>
                </div>
              </li>
            ))}
          </ol>
        </aside>
      </div>
    </section>
  );
}
