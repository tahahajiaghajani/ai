"use client";

import Link from "next/link";
import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useEffect, useRef, useState, type ReactNode } from "react";
import { signOut } from "@/app/actions/admin";
import { CloseIcon, MenuIcon } from "@/components/site/icons";
import { Toaster, mayLeave, staying } from "@/components/admin/client";
import { NAV, NAV_HOME, isCurrent, type NavLink } from "@/components/admin/nav";
import { DoorIcon, OutIcon } from "@/components/admin/ui";
import { faNum } from "@/lib/i18n";

export type Counts = { orders: number; requests: number };

const COUNT_WORDS: Record<keyof Counts, string> = { orders: "سفارش تازه", requests: "درخواست یا پیام تازه" };

/**
 * Every link of the panel passes through here on its way: a form with unsaved work is asked first (mayLeave),
 * and while the next page is fetched — every page reads the database — a thin streak runs along the top edge.
 */
function Going() {
  const pathname = usePathname();
  const search = useSearchParams().toString();
  const [going, setGoing] = useState(false);
  // arrived
  useEffect(() => setGoing(false), [pathname, search]);
  useEffect(() => {
    const click = (ev: MouseEvent) => {
      const a = (ev.target as Element | null)?.closest?.("a[href]") as HTMLAnchorElement | null;
      if (!a || ev.defaultPrevented || ev.button !== 0 || ev.metaKey || ev.ctrlKey || ev.shiftKey || ev.altKey) return;
      // a link that opens elsewhere (the telephone, the mail, another tab, a download) takes nothing away from this page
      if (!/^https?:$/.test(a.protocol)) return staying();
      if ((a.target && a.target !== "_self") || a.hasAttribute("download")) return;
      const here = a.origin === window.location.origin;
      // another place on the same page (the skip link) leaves nothing behind and fetches nothing
      if (here && a.pathname + a.search === window.location.pathname + window.location.search) return;
      if (!mayLeave()) return ev.preventDefault();
      if (here) setGoing(true);
    };
    document.addEventListener("click", click, true);
    return () => document.removeEventListener("click", click, true);
  }, []);
  // a page that never arrives (the line dropped) must not leave the streak running for ever
  useEffect(() => {
    if (!going) return;
    const t = window.setTimeout(() => setGoing(false), 15000);
    return () => window.clearTimeout(t);
  }, [going]);
  return <span className="ad-going" data-on={going ? "" : undefined} aria-hidden="true" />;
}

/**
 * The frame around every page of the panel: the side navigation (a column on a desk, a drawer on a phone), the
 * counters of what is new, and the place where toasts appear. The layout of the (panel) group renders it once;
 * a page only renders its own <Page>.
 */
export function Shell({ counts, children }: { counts: Counts; children: ReactNode }) {
  const pathname = usePathname() || "/admin";
  const router = useRouter();
  const [open, setOpen] = useState(false);
  const menuBtn = useRef<HTMLButtonElement>(null);
  const closeBtn = useRef<HTMLButtonElement>(null);
  const total = counts.orders + counts.requests;

  // a page was chosen: the drawer has done its work
  useEffect(() => setOpen(false), [pathname]);

  useEffect(() => {
    if (!open) return;
    document.documentElement.style.overflow = "hidden";
    closeBtn.current?.focus();
    const esc = (e: KeyboardEvent) => e.key === "Escape" && setOpen(false);
    window.addEventListener("keydown", esc);
    // a window made wide (a phone turned, a tablet) shows the column itself: the drawer has nothing left to do
    const wide = window.matchMedia("(min-width: 64rem)");
    const widened = () => wide.matches && setOpen(false);
    wide.addEventListener("change", widened);
    const back = menuBtn.current;
    return () => {
      document.documentElement.style.overflow = "";
      window.removeEventListener("keydown", esc);
      wide.removeEventListener("change", widened);
      back?.focus();
    };
  }, [open]);

  // the counters are drawn by the layout, which a click inside the panel does not redraw: when the manager
  // comes back to this tab after a while, ask the server again
  useEffect(() => {
    let last = Date.now();
    const seen = () => {
      if (document.visibilityState !== "visible" || Date.now() - last < 60_000) return;
      last = Date.now();
      router.refresh();
    };
    document.addEventListener("visibilitychange", seen);
    return () => document.removeEventListener("visibilitychange", seen);
  }, [router]);

  const link = (l: NavLink) => {
    const n = l.count ? counts[l.count] : 0;
    return (
      <li key={l.href}>
        <Link href={l.href} aria-current={isCurrent(l, pathname) ? "page" : undefined} onClick={() => setOpen(false)}>
          <span>{l.label}</span>
          {l.count && n > 0 ? (
            <span className="ad-count" aria-label={`${faNum(n)} ${COUNT_WORDS[l.count]}`}>
              {faNum(n)}
            </span>
          ) : null}
        </Link>
      </li>
    );
  };

  return (
    <div className="ad-shell">
      <a href="#ad-main" className="ad-skip">
        پرش به متن صفحه
      </a>

      <div className="ad-bar">
        <button ref={menuBtn} type="button" className="ad-icon" aria-expanded={open} aria-controls="ad-side" aria-label="فهرست پنل" onClick={() => setOpen(true)}>
          <MenuIcon />
        </button>
        <strong>پنل سینانگار</strong>
        {total > 0 ? (
          <span className="ad-count" aria-label={`${faNum(total)} مورد تازه`}>
            {faNum(total)}
          </span>
        ) : null}
      </div>

      <button type="button" className="ad-scrim" data-open={open ? "" : undefined} aria-label="بستن فهرست" tabIndex={-1} onClick={() => setOpen(false)} />

      <aside id="ad-side" className="ad-side" data-open={open ? "" : undefined}>
        <div className="ad-brand">
          <img src="/brand/logo.svg" alt="" width={100} height={97} />
          <div>
            <strong>سینانگار</strong>
            <small>پنل مدیریت</small>
          </div>
          <button ref={closeBtn} type="button" className="ad-icon" aria-label="بستن فهرست" onClick={() => setOpen(false)}>
            <CloseIcon />
          </button>
        </div>
        <nav className="ad-nav" aria-label="بخش‌های پنل">
          <ul>{link(NAV_HOME)}</ul>
          {NAV.map((g) => (
            <div key={g.title} role="group" aria-label={g.title}>
              <h2>{g.title}</h2>
              <ul>{g.links.map(link)}</ul>
            </div>
          ))}
        </nav>
        <div className="ad-side-foot ad-nav">
          <ul>
            <li>
              <a href="/" target="_blank" rel="noopener">
                <span>دیدن سایت</span>
                <OutIcon />
              </a>
            </li>
            <li>
              {/* signing out leaves the page too: unsaved work is asked about first */}
              <form
                action={signOut}
                onSubmit={(ev) => {
                  if (!mayLeave()) ev.preventDefault();
                }}
              >
                <button type="submit">
                  <span>خروج</span>
                  <DoorIcon />
                </button>
              </form>
            </li>
          </ul>
        </div>
      </aside>

      {/* while the drawer is open the page behind it is out of reach of the keyboard and of a screen reader */}
      <main id="ad-main" className="ad-main" tabIndex={-1} inert={open}>
        {children}
      </main>
      <Toaster />
      <Suspense fallback={null}>
        <Going />
      </Suspense>
    </div>
  );
}
