import Link from "next/link";
import type { ReactNode } from "react";
import { faNum } from "@/lib/i18n";
import type { OrderStatus, RequestStatus } from "@/lib/types";

/**
 * The plain building blocks of every panel page (no state, usable in server and client components alike).
 * Their look is in app/styles/admin.css; interactive pieces (toast, ConfirmButton, Switch, useAction) are in
 * components/admin/client.tsx and the upload fields in components/admin/upload.tsx.
 */

/**
 * The frame of a page: where it sits, its title, its actions, optional tabs, then the body.
 *   <Page group="فروشگاه" title="سفارش‌ها" actions={<Link className="ad-btn" …/>} tabs={<Tabs …/>}>…</Page>
 * `back` turns the group line into a way back to a list: back={{ href: "/admin/orders", label: "سفارش‌ها" }}.
 * `narrow` keeps a page of plain fields at a comfortable measure.
 */
export function Page({ title, group, back, actions, tabs, narrow = false, children }: { title: ReactNode; group?: string; back?: { href: string; label: string }; actions?: ReactNode; tabs?: ReactNode; narrow?: boolean; children: ReactNode }) {
  return (
    <div className="ad-page" data-narrow={narrow ? "" : undefined}>
      <header className="ad-head">
        <div className="ad-head-row">
          <div>
            {group || back ? (
              <p className="ad-crumb">
                {group ? <span>{group}</span> : null}
                {group && back ? <i aria-hidden="true">/</i> : null}
                {back ? <Link href={back.href}>{back.label}</Link> : null}
              </p>
            ) : null}
            <h1 className="ad-title">{title}</h1>
          </div>
          {actions ? <div className="ad-actions">{actions}</div> : null}
        </div>
        {tabs}
      </header>
      {children}
    </div>
  );
}

/**
 * Tabs that are links (they work without JavaScript and can be bookmarked):
 *   <Tabs label="وضعیت" items={[{ href: "/admin/orders", label: "همه", count: 12, current: true }, …]} />
 */
export type TabItem = { href: string; label: string; count?: number; current?: boolean };
export function Tabs({ items, label }: { items: TabItem[]; label: string }) {
  return (
    <nav aria-label={label}>
      <ul className="ad-tabs">
        {items.map((t) => (
          <li key={t.href}>
            <Link href={t.href} aria-current={t.current ? "true" : undefined} scroll={false}>
              {t.label}
              {t.count === undefined ? null : <small>{faNum(t.count)}</small>}
            </Link>
          </li>
        ))}
      </ul>
    </nav>
  );
}

/** A titled block under an ink rule: <Block title="تازه‌ترین سفارش‌ها" more={{ href: "/admin/orders", label: "همه" }}>…</Block> */
export function Block({ title, more, note, children }: { title: string; more?: { href: string; label: string }; note?: ReactNode; children: ReactNode }) {
  return (
    <section className="ad-block">
      <div className="ad-block-head">
        <h2>{title}</h2>
        {more ? <Link href={more.href}>{more.label}</Link> : note ? <span>{note}</span> : null}
      </div>
      {children}
    </section>
  );
}

/**
 * Label–value lines of a detail page (who ordered, a member's account, the state of the system); a line whose
 * value is empty is left out:
 *   <Details rows={[["نام", o.name], ["تلفن", <a className="ad-link ad-mono" href={`tel:${o.phone}`}>{o.phone}</a>], ["یادداشت", o.note]]} />
 */
export function Details({ rows }: { rows: [label: string, value: ReactNode][] }) {
  const shown = rows.filter(([, v]) => v !== null && v !== undefined && v !== "" && v !== false);
  if (!shown.length) return null;
  return (
    <dl className="ad-dl">
      {shown.map(([k, v]) => (
        <div key={k}>
          <dt>{k}</dt>
          <dd>{v}</dd>
        </div>
      ))}
    </dl>
  );
}

/** The state of a thing in a word. tone: "accent" (new, needs you) · "ink" (done, on) · "line" (in hand) · "muted" (off, closed) · default (neutral). */
export type Tone = "accent" | "ink" | "line" | "muted" | "plain";
export function Pill({ tone = "plain", children }: { tone?: Tone; children: ReactNode }) {
  return (
    <span className="ad-pill" data-tone={tone === "plain" ? undefined : tone}>
      {children}
    </span>
  );
}

/** the words and tones of an order's and a request's status, for every list that shows them */
export const ORDER_STATUS: Record<OrderStatus, { label: string; tone: Tone }> = {
  new: { label: "تازه", tone: "accent" },
  confirmed: { label: "تأییدشده", tone: "line" },
  processing: { label: "در دست انجام", tone: "line" },
  sent: { label: "فرستاده‌شده", tone: "ink" },
  done: { label: "پایان‌یافته", tone: "plain" },
  cancelled: { label: "لغوشده", tone: "muted" },
};
export const REQUEST_STATUS: Record<RequestStatus, { label: string; tone: Tone }> = {
  new: { label: "تازه", tone: "accent" },
  seen: { label: "دیده‌شده", tone: "line" },
  answered: { label: "پاسخ‌داده‌شده", tone: "ink" },
  closed: { label: "بسته", tone: "muted" },
};
export function OrderPill({ status }: { status: OrderStatus }) {
  const s = ORDER_STATUS[status] ?? { label: status, tone: "plain" as Tone };
  return <Pill tone={s.tone}>{s.label}</Pill>;
}
export function RequestPill({ status }: { status: RequestStatus }) {
  const s = REQUEST_STATUS[status] ?? { label: status, tone: "plain" as Tone };
  return <Pill tone={s.tone}>{s.label}</Pill>;
}

/**
 * A notice inside the page (for a passing confirmation use toast() instead).
 *   <Notice tone="warn" title="پرونده‌ها بزرگ‌اند">…</Notice>   tone: "info" | "warn" | "ok"
 * Pass `live` for a notice that appears after an action, so a screen reader hears it.
 */
export function Notice({ tone = "info", title, live = false, children }: { tone?: "info" | "warn" | "ok"; title?: string; live?: boolean; children?: ReactNode }) {
  return (
    <div className="ad-note" data-tone={tone} role={live ? (tone === "warn" ? "alert" : "status") : undefined}>
      {title ? <strong>{title}</strong> : null}
      {children ? <div>{children}</div> : null}
    </div>
  );
}

/** A list with nothing in it yet: <Empty title="هنوز سفارشی نرسیده است." action={<Link className="ad-btn" …/>}>…</Empty> */
export function Empty({ title, action, children }: { title: string; action?: ReactNode; children?: ReactNode }) {
  return (
    <div className="ad-empty">
      <strong>{title}</strong>
      {children ? <p>{children}</p> : null}
      {action}
    </div>
  );
}

/**
 * What a page shows instead of its data while no database is configured — the panel still opens:
 *   if (!hasDb()) return <Page title="سفارش‌ها"><NoDb /></Page>;
 */
export function NoDb() {
  return (
    <Notice tone="warn" title="پایگاه‌داده هنوز پیکربندی نشده است">
      برای کار با این بخش، متغیر <code>DATABASE_URL</code> را در تنظیمات میزبان (Environment Variables) بگذارید و سایت را دوباره مستقر کنید. تا آن زمان سایت با محتوای نمونه نمایش داده می‌شود و چیزی ذخیره نمی‌شود.
    </Notice>
  );
}

/**
 * A labelled control for the panel's own forms; `children` is the control (className="ad-input").
 *   <Field label="نام" required hint="…" error={state.field === "name" ? state.error : null} half>
 *     <input className="ad-input" name="name" defaultValue={…} />
 *   </Field>
 * Put fields in <div className="ad-fields"> (two columns on a desk; `half` takes one of them).
 */
export function Field({ label, required = false, hint, error, half = false, count, children }: { label: string; required?: boolean; hint?: ReactNode; error?: string | null; half?: boolean; count?: ReactNode; children: ReactNode }) {
  return (
    <label className={`ad-field${half ? " ad-half" : ""}`} data-bad={error ? "" : undefined}>
      <span className="ad-label">
        {label}
        {required ? <em aria-hidden="true">*</em> : null}
        {count}
      </span>
      {children}
      {error ? (
        <span className="ad-bad" role="alert">
          {error}
        </span>
      ) : hint ? (
        <span className="ad-hint">{hint}</span>
      ) : null}
    </label>
  );
}

// ───────── the few icons of the panel, in the stroke of components/site/icons.tsx ─────────

const svg = (children: ReactNode) => (
  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
    {children}
  </svg>
);
export const PlusIcon = () => svg(<path d="M12 5v14M5 12h14" />);
export const OutIcon = () => svg(<path d="M13 5h6v6M19 5l-8.5 8.5M10 6H6.500A1.500 1.500 0 0 0 5 7.500v10A1.500 1.500 0 0 0 6.500 19h10a1.500 1.500 0 0 0 1.500-1.500V14" />);
export const DoorIcon = () => svg(<path d="M14 4.500h3.500A1.500 1.500 0 0 1 19 6v12a1.500 1.500 0 0 1-1.500 1.500H14M10 8l-4 4 4 4M6 12h9" />);
export const SearchIcon = () => svg(<><circle cx="11" cy="11" r="6" /><path d="m19.500 19.500-4.200-4.200" /></>);
export const ChevronIcon = () => svg(<path d="m9 6 6 6-6 6" />);
export const TrashIcon = () => svg(<path d="M5 7h14M10 7V5h4v2M7 7l.800 11.500a1 1 0 0 0 1 .900h6.400a1 1 0 0 0 1-.900L17 7M10.500 11v5M13.500 11v5" />);
export const ClipIcon = () => svg(<path d="M19 11.500 12.200 18.300a4 4 0 0 1-5.700-5.700l7-7a2.700 2.700 0 0 1 3.800 3.800l-6.800 6.800a1.300 1.300 0 0 1-1.900-1.900l6.200-6.200" />);
