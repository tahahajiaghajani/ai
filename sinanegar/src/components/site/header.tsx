"use client";

import Link from "next/link";
import { usePathname } from "next/navigation";
import { useEffect, useRef, useState, useSyncExternalStore, type MouseEvent } from "react";
import { href, num, twin, type Lang } from "@/lib/i18n";
import { BasketIcon, CloseIcon, MenuIcon, ReaderIcon } from "@/components/site/icons";
import { useCart } from "@/components/shop/cart-store";

type Item = { key: string; path: string; label: string };
type Labels = { brand: string; menu: string; close: string; cart: string; other: string; track: string; login: string; library: string };

/**
 * Whether a member is signed in, as far as this browser knows: a plain marker cookie set beside the real
 * (unreadable) session cookie. It only chooses a label — the pages stay static and the server decides everything.
 */
const AUTH_EVENT = "sn:auth";
const signedIn = () => /(?:^|;\s*)sn_in=1(?:;|$)/.test(document.cookie);
function watchAuth(fn: () => void) {
  window.addEventListener(AUTH_EVENT, fn);
  window.addEventListener("focus", fn);
  return () => {
    window.removeEventListener(AUTH_EVENT, fn);
    window.removeEventListener("focus", fn);
  };
}
export const useSignedIn = () => useSyncExternalStore(watchAuth, signedIn, () => false);
/** call after signing in or out so the header follows at once */
export const authChanged = () => window.dispatchEvent(new Event(AUTH_EVENT));

export function Header({ lang, items, labels }: { lang: Lang; items: Item[]; labels: Labels }) {
  const pathname = usePathname() || "/";
  const here = lang === "en" ? pathname.replace(/^\/en(?=\/|$)/, "") || "/" : pathname;
  const [open, setOpen] = useState(false);
  const [stuck, setStuck] = useState(false);
  const { count } = useCart();
  const member = useSignedIn();
  const account = member ? { path: "/library", label: labels.library } : { path: "/account/login", label: labels.login };

  useEffect(() => {
    const on = () => setStuck(window.scrollY > 6);
    on();
    window.addEventListener("scroll", on, { passive: true });
    return () => window.removeEventListener("scroll", on);
  }, []);

  useEffect(() => setOpen(false), [pathname]);

  // The phone menu is a dialog: the cursor goes into it when it opens, Tab stays inside it while it is open,
  // and Escape or «بستن» hands the cursor back to the button that opened it.
  const menu = useRef<HTMLDivElement>(null);
  const opener = useRef<HTMLButtonElement>(null);
  const wasOpen = useRef(false);
  useEffect(() => {
    document.documentElement.style.overflow = open ? "hidden" : "";
    if (open) menu.current?.querySelector<HTMLElement>("button")?.focus();
    else if (wasOpen.current) opener.current?.focus();
    wasOpen.current = open;
    const key = (e: KeyboardEvent) => {
      if (e.key === "Escape") return setOpen(false);
      const box = menu.current;
      if (e.key !== "Tab" || !box) return;
      const stops = box.querySelectorAll<HTMLElement>("a[href], button");
      const first = stops[0];
      const last = stops[stops.length - 1];
      const at = document.activeElement;
      const to = !box.contains(at) ? first : e.shiftKey && at === first ? last : !e.shiftKey && at === last ? first : null;
      if (!to) return;
      e.preventDefault();
      to.focus();
    };
    if (open) window.addEventListener("keydown", key);
    return () => {
      document.documentElement.style.overflow = "";
      window.removeEventListener("keydown", key);
    };
  }, [open]);

  const active = (path: string) => (path === "/" ? here === "/" : here === path || here.startsWith(`${path}/`));
  const cta = items.find((i) => i.key === "collaborate");
  const other = twin(lang, pathname);
  // the page is static, so the query (an order's code, the way back after signing in, the chosen kind of
  // collaboration) is only known in the browser: it joins the other language's address at the click
  const withQuery = (e: MouseEvent<HTMLAnchorElement>) => {
    e.currentTarget.href = other + window.location.search;
  };

  return (
    <>
      <header className="site-head" data-stuck={stuck ? "" : undefined}>
        <div className="wrap row">
          <Link href={href(lang, "/")} className="brand" aria-label={labels.brand}>
            <img src="/brand/logo.svg" alt="" width={100} height={97} />
            <span>{labels.brand}</span>
          </Link>
          <nav className="nav" aria-label={labels.menu}>
            {items
              .filter((i) => i.key !== "collaborate")
              .map((i) => (
                <Link key={i.key} href={href(lang, i.path)} aria-current={active(i.path) ? "page" : undefined}>
                  {i.label}
                </Link>
              ))}
          </nav>
          <div className="head-tools">
            <a href={other} onClick={withQuery} className="icon-btn" lang={lang === "fa" ? "en" : "fa"} aria-label={labels.other} title={labels.other}>
              {lang === "fa" ? "EN" : "فا"}
            </a>
            <Link href={href(lang, account.path)} className="icon-btn" aria-label={account.label} title={account.label} data-on={member ? "" : undefined}>
              <ReaderIcon />
            </Link>
            <Link href={href(lang, "/cart")} className="icon-btn" aria-label={labels.cart} title={labels.cart}>
              <BasketIcon />
              <span className="cart-count" aria-hidden="true">
                {count > 0 ? num(lang, count) : ""}
              </span>
            </Link>
            {cta ? (
              <Link href={href(lang, cta.path)} className="btn btn-small head-cta">
                {cta.label}
              </Link>
            ) : null}
            <button ref={opener} type="button" className="icon-btn menu-btn" aria-expanded={open} aria-controls="toc-menu" aria-label={labels.menu} onClick={() => setOpen(true)}>
              <MenuIcon />
            </button>
            {/* without JavaScript the drawer cannot open: the same sign then leads to the contents at the foot */}
            <a href="#contents" className="icon-btn menu-btn menu-link" aria-label={labels.menu}>
              <MenuIcon />
            </a>
          </div>
        </div>
      </header>

      <div ref={menu} id="toc-menu" className="toc-menu" data-open={open ? "" : undefined} data-lenis-prevent role="dialog" aria-modal="true" aria-label={labels.menu} inert={!open}>
        <div className="flex items-center justify-between" style={{ height: "calc(var(--head) - 1rem)" }}>
          <span className="t-type muted">{labels.menu}</span>
          <button type="button" className="icon-btn" aria-label={labels.close} onClick={() => setOpen(false)}>
            <CloseIcon />
          </button>
        </div>
        <ol className="toc mt-4">
          {items.map((i, n) => (
            <li key={i.key}>
              <Link href={href(lang, i.path)} aria-current={active(i.path) ? "page" : undefined} onClick={() => setOpen(false)}>
                <span>{i.label}</span>
                <i>{num(lang, n + 1)}</i>
              </Link>
            </li>
          ))}
        </ol>
        <div className="mt-auto pt-8 flex flex-wrap items-center gap-x-6 gap-y-2 t-type muted">
          <Link href={href(lang, account.path)} onClick={() => setOpen(false)}>
            {account.label}
          </Link>
          <Link href={href(lang, "/cart")} onClick={() => setOpen(false)}>
            {labels.cart}
            {count > 0 ? ` (${num(lang, count)})` : ""}
          </Link>
          <Link href={href(lang, "/track")} onClick={() => setOpen(false)}>
            {labels.track}
          </Link>
          <a href={other} onClick={withQuery} lang={lang === "fa" ? "en" : "fa"}>
            {labels.other}
          </a>
        </div>
      </div>
    </>
  );
}
