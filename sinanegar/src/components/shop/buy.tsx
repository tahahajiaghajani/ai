"use client";

import Link from "next/link";
import { useEffect, useState, useTransition } from "react";
import { claimFreeAction, myShelfAction } from "@/app/actions/member";
import { href, num, type Lang } from "@/lib/i18n";
import { isDigital, type ItemKind } from "@/lib/types";
import { cart, useCart } from "@/components/shop/cart-store";
import type { BuyLabels } from "@/components/shop/kit";
import { useSignedIn } from "@/components/site/header";

/**
 * The buying island of a product page (and, as `line`, the one button of a service in the shop's list). The page
 * around it is static and the same for everyone; what depends on the visitor — the basket, being signed in,
 * holding the work already — is asked here, in the browser.
 *  - a printed book: a quantity and «افزودن به سبد»;
 *  - a service: one line in the basket;
 *  - a digital work: «در کتابخانۀ شماست» for a member who holds it; a free one is taken into the library at once
 *    (signed out: the way to sign in and come back); otherwise one copy into the basket.
 */
type Thing = { id: string; slug: string; kind: ItemKind; price: number | null; available: boolean; demo?: boolean };

/** a quiet slip at the foot of the window: what was done, and the way to the basket */
function Toast({ text, link, to }: { text: string; link?: string; to?: string }) {
  return (
    <div className="toast shop-toast" role="status" aria-live="polite">
      {text ? (
        <div>
          <span>{text}</span>
          {link && to ? <Link href={to}>{link}</Link> : null}
        </div>
      ) : null}
    </div>
  );
}

export function Buy({ lang, item, open, labels, line = false }: { lang: Lang; item: Thing; open: boolean; labels: BuyLabels; line?: boolean }) {
  const { lines, ready } = useCart();
  const signedIn = useSignedIn();
  const digital = isDigital(item.kind);
  const free = digital && item.price === 0;
  const [qty, setQty] = useState(1);
  const [toast, setToast] = useState("");
  const [owned, setOwned] = useState(false);
  const [error, setError] = useState("");
  const [pending, start] = useTransition();
  const inCart = ready && lines.some((l) => l.id === item.id);
  const cartHref = href(lang, "/cart");

  // only a signed-in visitor is asked what their library holds (nobody else has one)
  useEffect(() => {
    if (!digital || !signedIn || item.demo) return;
    let live = true;
    myShelfAction().then((ids) => live && setOwned(ids.includes(item.id)), () => {});
    return () => {
      live = false;
    };
  }, [digital, signedIn, item.id, item.demo]);

  useEffect(() => {
    if (!toast) return;
    const t = setTimeout(() => setToast(""), 5000);
    return () => clearTimeout(t);
  }, [toast]);

  const add = (n: number) => {
    // a service or a digital work is one line, once; a book adds to what is already there
    if (item.kind === "book") cart.add(item.id, n);
    else if (!lines.some((l) => l.id === item.id)) cart.add(item.id, 1);
    setToast(labels.added);
  };
  const claim = () =>
    start(async () => {
      setError("");
      const r = await claimFreeAction(item.id, lang).catch(() => null);
      if (r?.ok) {
        setOwned(true);
        setToast(r.message || labels.owned);
      } else setError(r?.error || labels.needLogin);
    });

  const toast_ = <Toast text={toast} link={toast === labels.added ? labels.goCart : undefined} to={cartHref} />;
  const inBasket = (
    <p className="buy-state">
      <span className="t-type">{labels.inCart}</span>
      <Link href={cartHref} className="link">
        {labels.goCart}
      </Link>
    </p>
  );

  // the sample catalogue of a site with no database: nothing to order yet
  if (item.demo) return line ? null : <p className="buy-note">{labels.demo}</p>;

  if (line) {
    if (!open) return null;
    return (
      <>
        {inCart ? (
          inBasket
        ) : (
          <button type="button" className="btn btn-small" onClick={() => add(1)}>
            {labels.order}
          </button>
        )}
        {toast_}
      </>
    );
  }

  let body;
  if (digital && owned) {
    body = (
      <>
        <p className="buy-state">
          <span className="t-type accent">{labels.owned}</span>
        </p>
        <Link href={href(lang, `/library/${item.slug}`)} className="btn">
          {labels.openLibrary}
        </Link>
      </>
    );
  } else if (free) {
    body = signedIn ? (
      <>
        <button type="button" className="btn" onClick={claim} disabled={pending} aria-busy={pending || undefined}>
          {pending ? labels.wait : labels.addFree}
        </button>
        {error ? (
          <p className="form-error" role="alert">
            {error}
          </p>
        ) : null}
      </>
    ) : (
      <>
        <Link href={`${href(lang, "/account/login")}?next=${encodeURIComponent(href(lang, `/shop/${item.slug}`))}`} className="btn">
          {labels.signIn}
        </Link>
        <p className="buy-note">{labels.needLogin}</p>
      </>
    );
  } else if (!open) {
    body = <p className="buy-note">{labels.closed}</p>;
  } else if (!item.available) {
    body = (
      <button type="button" className="btn" disabled>
        {labels.out}
      </button>
    );
  } else if (inCart && item.kind !== "book") {
    body = (
      <>
        {inBasket}
        {digital ? <p className="buy-note">{labels.digitalNote}</p> : null}
      </>
    );
  } else {
    body = (
      <>
        <div className="buy-row">
          {item.kind === "book" ? (
            <span className="qty" role="group" aria-label={labels.qty}>
              <button type="button" onClick={() => setQty((q) => Math.max(1, q - 1))} aria-label={labels.less} disabled={qty <= 1}>
                −
              </button>
              <output aria-live="polite">{num(lang, qty)}</output>
              <button type="button" onClick={() => setQty((q) => Math.min(99, q + 1))} aria-label={labels.more} disabled={qty >= 99}>
                +
              </button>
            </span>
          ) : null}
          <button type="button" className="btn" onClick={() => add(qty)}>
            {item.kind === "service" ? labels.order : labels.add}
          </button>
        </div>
        {item.kind === "book" && inCart ? inBasket : null}
        {digital ? <p className="buy-note">{labels.digitalNote}</p> : null}
      </>
    );
  }
  return (
    <div className="buy">
      {body}
      {toast_}
    </div>
  );
}
