"use client";

import Link from "next/link";
import { useActionState, useEffect, useMemo, useRef, useState } from "react";
import { placeOrderAction, whoAmIAction, type Receipt } from "@/app/actions/shop";
import { COPY } from "@/content/copy";
import { fellBack, href, money, num, tr, type L, type Lang } from "@/lib/i18n";
import { isDigital } from "@/lib/types";
import { cart, useCart } from "@/components/shop/cart-store";
import type { Slim } from "@/components/shop/kit";
import { Price } from "@/components/shop/price";
import { useSignedIn } from "@/components/site/header";
import { Arrow } from "@/components/site/icons";
import { Cover } from "@/components/ui/cover";
import { Field, FormError, Guard, Submit, useRefusal } from "@/components/ui/form";

/**
 * The basket and its order sheet. The basket itself lives in this browser (item ids and quantities); the page
 * hands over a slim catalogue to draw it with, and the server decides prices, stock and who is ordering when the
 * sheet is sent. A printed book asks for an address; a digital work asks for a signed-in member, whose library it
 * will open in. A registered order turns the whole desk into its receipt.
 */
const own = (lang: Lang, l: L): { lang?: "fa"; dir?: "rtl" } => (fellBack(lang, l) ? { lang: "fa", dir: "rtl" } : {});

type Who = { name: string; phone: string; email: string };

function Slip({ lang, r }: { lang: Lang; r: Receipt }) {
  const c = COPY[lang];
  const box = useRef<HTMLElement>(null);
  useEffect(() => {
    box.current?.focus();
  }, []);
  return (
    <section ref={box} tabIndex={-1} className="receipt cart-slip" role="status" aria-labelledby="slip-title">
      <p className="kicker">
        {c.brandShort} · {c.cart.receipt}
      </p>
      <h2 id="slip-title" className="t-head">
        {c.cart.doneTitle}
      </h2>
      <p className="cart-slip-code">
        <span className="t-type muted">{c.cart.code}</span>
        <strong className="code">{r.code}</strong>
      </p>
      <ul className="cart-slip-lines">
        {r.lines.map((l, i) => (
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
        <strong>{money(lang, r.total)}</strong>
      </div>
      {r.quoted ? (
        <p className="t-type muted">
          + {num(lang, r.quoted)} {c.cart.quoted}
        </p>
      ) : null}
      <p className="cart-slip-text">{c.cart.doneText}</p>
      <p className="form-note">{c.cart.note}</p>
      {r.digital ? <p className="form-note">{c.cart.digitalHint}</p> : null}
      <div className="form-foot">
        <Link href={`${href(lang, "/track")}?code=${encodeURIComponent(r.code)}`} className="btn">
          {c.track.title}
          <Arrow />
        </Link>
        {r.member ? (
          <Link href={href(lang, "/account")} className="btn btn-line">
            {c.account.orders}
          </Link>
        ) : null}
        <Link href={href(lang, "/shop")} className="link">
          {c.cart.toShop}
        </Link>
      </div>
    </section>
  );
}

export function CartDesk({ lang, catalogue, open, closedNote }: { lang: Lang; catalogue: Slim[]; open: boolean; closedNote: string }) {
  const c = COPY[lang];
  const t = c.cart;
  const { lines, ready } = useCart();
  const signedIn = useSignedIn();
  const [state, action] = useActionState(placeOrderAction, null);
  const sheet = useRefusal(state);
  // undefined: a signed-in visitor whose details are still on their way
  const [who, setWho] = useState<Who | null | undefined>(undefined);
  const [v, setV] = useState({ name: "", phone: "", email: "", address: "", postal: "", note: "" });
  const set = (k: keyof typeof v) => (e: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => setV((old) => ({ ...old, [k]: e.target.value }));

  const byId = useMemo(() => new Map(catalogue.map((i) => [i.id, i])), [catalogue]);
  const rows = lines.flatMap((l) => {
    const item = byId.get(l.id);
    return item ? [{ item, qty: item.kind === "book" ? l.qty : 1 }] : [];
  });
  // a book that sold out after it was put in the basket is no part of the sum, and has to leave before sending
  const gone = rows.some((r) => !r.item.available);
  const total = rows.reduce((s, r) => s + (r.item.available ? (r.item.price ?? 0) * r.qty : 0), 0);
  const quoted = rows.filter((r) => r.item.available && r.item.price == null).length;
  const hasBook = rows.some((r) => r.item.kind === "book");
  const hasDigital = rows.some((r) => isDigital(r.item.kind));
  const demo = rows.some((r) => r.item.demo);

  // An item that has left the shop leaves the basket too (the header's counter follows) — but only when this
  // catalogue is the shop's own: the empty list of a moment without the database, or the sample one of a site
  // built before its database, says nothing about what the shop holds and must not empty anyone's basket.
  const live = catalogue.length > 0 && !catalogue.some((i) => i.demo);
  useEffect(() => {
    if (ready && live) for (const l of lines) if (!byId.has(l.id)) cart.remove(l.id);
  }, [ready, live, lines, byId]);

  // a member's own details fill the sheet in, without touching what has been typed already
  useEffect(() => {
    if (!signedIn) return setWho(null);
    let live = true;
    whoAmIAction().then(
      (m) => {
        if (!live) return;
        setWho(m);
        if (m) setV((old) => ({ ...old, name: old.name || m.name, phone: old.phone || m.phone, email: old.email || m.email }));
      },
      () => {},
    );
    return () => {
      live = false;
    };
  }, [signedIn]);

  const done = state?.done;
  useEffect(() => {
    if (done) cart.clear();
  }, [done]);

  if (done) return <Slip lang={lang} r={done} />;
  // nothing is known of the basket until the page wakes up; a browser without JavaScript reads why below
  if (!ready)
    return (
      <noscript>
        <p className="empty">{t.empty}</p>
      </noscript>
    );
  if (!rows.length)
    return (
      <div className="empty">
        <span className="mark" aria-hidden="true">
          ⁂
        </span>
        <p>{t.empty}</p>
        <p className="cart-empty-go">
          <Link href={href(lang, "/shop")} className="btn btn-line">
            {t.toShop}
            <Arrow />
          </Link>
        </p>
      </div>
    );

  const err = (k: string) => (state?.field === k ? state.error : null);
  const loginHref = `${href(lang, "/account/login")}?next=${encodeURIComponent(href(lang, "/cart"))}`;
  return (
    <div className="cart">
      <section className="cart-lines" aria-labelledby="cart-lines">
        <div className="runhead">
          <h2 id="cart-lines">{t.lines}</h2>
          <span className="folio">{num(lang, rows.reduce((s, r) => s + r.qty, 0))}</span>
        </div>
        <ul className="lines">
          {rows.map(({ item, qty }) => {
            const title = tr(lang, item.title);
            const to = href(lang, `/shop/${item.slug}`);
            return (
              <li key={item.id} className="cart-line" data-out={item.available ? undefined : ""}>
                <Link href={to} tabIndex={-1} aria-hidden="true">
                  <Cover pic={item.cover} title={title} lang={lang} paper={item.kind === "service"} sizes="5rem" />
                </Link>
                <div className="cart-line-body">
                  <div className="cart-line-text">
                    <span className="t-type muted">{c.shop.kinds[item.kind]}</span>
                    <h3 {...own(lang, item.title)}>
                      <Link href={to}>{title}</Link>
                    </h3>
                    <p className="price t-type">
                      <Price lang={lang} item={item} />
                    </p>
                  </div>
                  <div className="cart-line-acts">
                    {!item.available ? null : item.kind === "book" ? (
                      <span className="qty" role="group" aria-label={`${t.qty}: ${title}`}>
                        <button type="button" onClick={() => cart.set(item.id, qty - 1)} aria-label={t.less} disabled={qty <= 1}>
                          −
                        </button>
                        <output aria-live="polite">{num(lang, qty)}</output>
                        <button type="button" onClick={() => cart.set(item.id, qty + 1)} aria-label={t.more} disabled={qty >= 99}>
                          +
                        </button>
                      </span>
                    ) : (
                      <span className="t-type muted">{t.oneCopy}</span>
                    )}
                    {item.available && item.price && qty > 1 ? <span className="t-type cart-line-sum">{money(lang, item.price * qty)}</span> : null}
                    <button type="button" className="cart-remove" onClick={() => cart.remove(item.id)} aria-label={`${t.remove}: ${title}`}>
                      {t.remove}
                    </button>
                  </div>
                </div>
              </li>
            );
          })}
        </ul>
        <div className="cart-sums" aria-live="polite">
          <div className="sum-row">
            <span>{t.total}</span>
            <strong>{money(lang, total)}</strong>
          </div>
          {quoted ? (
            <p className="t-type muted">
              + {num(lang, quoted)} {t.quoted}
            </p>
          ) : null}
        </div>
        {hasDigital ? <p className="form-note">{t.digitalHint}</p> : null}
      </section>

      <section className="cart-sheet" aria-labelledby="cart-form">
        <h2 id="cart-form" className="t-sub">
          {t.form}
        </h2>
        {!open ? (
          <p className="shop-closed" role="note">
            <strong className="t-type">{c.shop.closed}</strong>
            {closedNote ? <span>{closedNote}</span> : null}
          </p>
        ) : demo ? (
          <p className="form-note">{c.common.noDb}</p>
        ) : (
          <form ref={sheet} action={action} className="form" noValidate>
            <Guard />
            <input type="hidden" name="lang" value={lang} />
            <input type="hidden" name="lines" value={JSON.stringify(rows.map((r) => ({ id: r.item.id, qty: r.qty })))} />
            {who ? (
              <p className="cart-as">
                <span className="t-type muted">{t.asMember}</span> <strong>{who.name}</strong>
              </p>
            ) : null}
            <Field label={t.name} required error={err("name")}>
              <input className="input" name="name" value={v.name} onChange={set("name")} autoComplete="name" maxLength={80} required aria-invalid={err("name") ? true : undefined} />
            </Field>
            <div className="form-row">
              <Field label={t.phone} required error={err("phone")}>
                <input className="input ltr" name="phone" type="tel" inputMode="tel" value={v.phone} onChange={set("phone")} autoComplete="tel" maxLength={30} required aria-invalid={err("phone") ? true : undefined} />
              </Field>
              <Field label={t.email} mark={c.common.optional} error={err("email")}>
                <input className="input ltr" name="email" type="email" value={v.email} onChange={set("email")} autoComplete="email" maxLength={254} aria-invalid={err("email") ? true : undefined} />
              </Field>
            </div>
            {hasBook ? (
              <>
                <Field label={t.address} required error={err("address")}>
                  <textarea className="input cart-address" name="address" rows={2} value={v.address} onChange={set("address")} autoComplete="street-address" maxLength={600} required aria-invalid={err("address") ? true : undefined} />
                </Field>
                <Field label={t.postal} mark={c.common.optional} error={err("postal")}>
                  <input className="input ltr" name="postal" inputMode="numeric" value={v.postal} onChange={set("postal")} autoComplete="postal-code" maxLength={20} />
                </Field>
              </>
            ) : null}
            <Field label={t.message} mark={c.common.optional}>
              <textarea className="input" name="note" rows={3} value={v.note} onChange={set("note")} maxLength={1000} />
            </Field>
            <FormError message={state?.error && !state.field ? state.error : null} />
            {gone ? (
              <p className="form-error" role="status">
                {t.outNote}
              </p>
            ) : null}
            {hasDigital && signedIn && who === undefined ? null : hasDigital && !who ? (
              <div className="cart-login">
                <p>{t.digitalLogin}</p>
                <Link href={loginHref} className="btn">
                  {c.shop.signIn}
                  <Arrow />
                </Link>
              </div>
            ) : (
              <div className="form-foot">
                <Submit busy={c.common.sending} disabled={gone}>
                  {t.submit}
                </Submit>
              </div>
            )}
            <p className="form-note">{t.note}</p>
          </form>
        )}
      </section>
    </div>
  );
}
