"use client";

import Link from "next/link";
import { useActionState } from "react";
import { trackAction } from "@/app/actions/shop";
import { COPY } from "@/content/copy";
import { date, fellBack, href, money, num, tr, type L, type Lang } from "@/lib/i18n";
import { Field, FormError, Submit } from "@/components/ui/form";

/**
 * Following an order: its code and the mobile number it was registered with. The answer is the order's slip — its
 * state as a proof stamp, the day it was registered, its lines and sums — and never the address or anything else
 * a stranger with the code alone could use. A plain form: it also works before the page wakes up.
 */
const own = (lang: Lang, l: L): { lang?: "fa"; dir?: "rtl" } => (fellBack(lang, l) ? { lang: "fa", dir: "rtl" } : {});

export function TrackDesk({ lang, code }: { lang: Lang; code: string }) {
  const c = COPY[lang];
  const t = c.track;
  const [state, action] = useActionState(trackAction, null);
  const o = state?.trace;
  return (
    <div className="track">
      <form action={action} className="form track-form">
        <input type="hidden" name="lang" value={lang} />
        <Field label={t.code} required>
          <input className="input ltr track-code" name="code" defaultValue={state?.code ?? code} placeholder="SN-XXXXXX" autoComplete="off" autoCapitalize="characters" spellCheck={false} maxLength={20} required />
        </Field>
        <Field label={t.phone} required>
          <input className="input ltr" name="phone" type="tel" inputMode="tel" defaultValue={state?.phone ?? ""} autoComplete="tel" maxLength={30} required />
        </Field>
        <FormError message={state?.error} />
        <div className="form-foot">
          <Submit busy={c.common.sending}>{t.submit}</Submit>
        </div>
      </form>

      <div className="track-answer" aria-live="polite">
        {o ? (
          <section className="receipt track-slip" aria-labelledby="track-code">
            <div className="track-slip-head">
              <p>
                <span className="t-type muted">{t.code}</span>
                <strong id="track-code" className="code">
                  {o.code}
                </strong>
              </p>
              <span className="status stamp track-stamp" data-s={o.status}>
                {t.statuses[o.status]}
              </span>
            </div>
            <p className="t-type muted">
              {t.registered} {date(lang, o.createdAt)}
            </p>
            <ul className="cart-slip-lines">
              {o.lines.map((l, i) => (
                <li key={i}>
                  <span {...own(lang, l.title)}>{tr(lang, l.title)}</span>
                  {l.qty > 1 ? <span className="t-type muted">× {num(lang, l.qty)}</span> : null}
                  <i aria-hidden="true" />
                  <span className="t-type">{l.price == null ? c.shop.quote : l.price === 0 ? c.common.free : money(lang, l.price * l.qty)}</span>
                </li>
              ))}
            </ul>
            <div className="sum-row">
              <span>{c.cart.total}</span>
              <strong>{money(lang, o.total)}</strong>
            </div>
            {o.quoted ? (
              <p className="t-type muted">
                + {num(lang, o.quoted)} {c.cart.quoted}
              </p>
            ) : null}
            <p className="form-note">{c.cart.note}</p>
          </section>
        ) : (
          <div className="track-blank" aria-hidden="true">
            <span className="t-type">SN-······</span>
          </div>
        )}
        {o ? (
          <p className="track-more">
            <Link href={href(lang, "/shop")} className="link">
              {c.cart.toShop}
            </Link>
          </p>
        ) : null}
      </div>
    </div>
  );
}
