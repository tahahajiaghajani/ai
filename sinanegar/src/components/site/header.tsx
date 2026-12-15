"use client";

import Link from "next/link";
import { usePathname } from "next/navigation";
import { useEffect, useState } from "react";
import { href, num, twin, type Lang } from "@/lib/i18n";
import { BasketIcon, CloseIcon, MenuIcon } from "@/components/site/icons";
import { useCart } from "@/components/shop/cart-store";

type Item = { key: string; path: string; label: string };
type Labels = { brand: string; menu: string; close: string; cart: string; other: string; track: string };

export function Header({ lang, items, labels }: { lang: Lang; items: Item[]; labels: Labels }) {
  const pathname = usePathname() || "/";
  const here = lang === "en" ? pathname.replace(/^\/en(?=\/|$)/, "") || "/" : pathname;
  const [open, setOpen] = useState(false);
  const [stuck, setStuck] = useState(false);
  const { count } = useCart();

  useEffect(() => {
    const on = () => setStuck(window.scrollY > 6);
    on();
    window.addEventListener("scroll", on, { passive: true });
    return () => window.removeEventListener("scroll", on);
  }, []);

  useEffect(() => setOpen(false), [pathname]);

  useEffect(() => {
    document.documentElement.style.overflow = open ? "hidden" : "";
    const esc = (e: KeyboardEvent) => e.key === "Escape" && setOpen(false);
    if (open) window.addEventListener("keydown", esc);
    return () => {
      document.documentElement.style.overflow = "";
      window.removeEventListener("keydown", esc);
    };
  }, [open]);

  const active = (path: string) => (path === "/" ? here === "/" : here === path || here.startsWith(`${path}/`));
  const cta = items.find((i) => i.key === "collaborate");
  const other = twin(lang, pathname);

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
            <a href={other} className="icon-btn" lang={lang === "fa" ? "en" : "fa"} aria-label={labels.other} title={labels.other}>
              {lang === "fa" ? "EN" : "فا"}
            </a>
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
            <button type="button" className="icon-btn menu-btn" aria-expanded={open} aria-controls="toc-menu" aria-label={labels.menu} onClick={() => setOpen(true)}>
              <MenuIcon />
            </button>
          </div>
        </div>
      </header>

      <div id="toc-menu" className="toc-menu" data-open={open ? "" : undefined} data-lenis-prevent role="dialog" aria-modal="true" aria-label={labels.menu} inert={!open}>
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
          <Link href={href(lang, "/cart")} onClick={() => setOpen(false)}>
            {labels.cart}
            {count > 0 ? ` (${num(lang, count)})` : ""}
          </Link>
          <Link href={href(lang, "/track")} onClick={() => setOpen(false)}>
            {labels.track}
          </Link>
          <a href={other} lang={lang === "fa" ? "en" : "fa"}>
            {labels.other}
          </a>
        </div>
      </div>
    </>
  );
}
