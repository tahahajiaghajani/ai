import Link from "next/link";
import { COPY } from "@/content/copy";
import { date, href, money, num, tr, type Lang } from "@/lib/i18n";
import { requireMember } from "@/lib/members";
import { memberOrders } from "@/lib/orders";
import { signOutAction } from "@/app/actions/member";
import { AuthPing } from "@/components/member/auth-ping";
import { PasswordForm, ProfileForm } from "@/components/member/forms";
import { MemberRun } from "@/components/member/nav";
import { own } from "@/components/member/util";
import { Arrow } from "@/components/site/icons";

/**
 * «حساب من»: the member's own details, a new password, the orders placed while signed in (each a typed slip with
 * its code, its stamp and its lines) and the way out. The mobile number is the address of the account and is only
 * shown: the house changes it on request.
 */
export async function AccountPage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const t = c.account;
  const member = await requireMember(lang, href(lang, "/account"));
  const orders = await memberOrders(member.id);
  const words = { ...t, sending: c.common.sending, optional: c.common.optional, save: c.common.save };
  const shown = Date.now();
  return (
    <>
      <AuthPing />
      <MemberRun lang={lang} here="account" name={member.name} />
      <header className="page-head wrap">
        <p className="kicker">{t.card}</p>
        <h1 className="t-title">{t.title}</h1>
        <p className="t-lede">
          {t.hello} {member.name}
        </p>
      </header>
      <div className="wrap member-account">
        <section className="member-split" aria-labelledby="account-profile">
          <h2 id="account-profile" className="t-sub">
            {t.profile}
          </h2>
          <ProfileForm lang={lang} shown={shown} t={words} name={member.name} email={member.email} phone={num(lang, member.phone)} />
        </section>

        <section className="member-split" aria-labelledby="account-password">
          <h2 id="account-password" className="t-sub">
            {t.changePassword}
          </h2>
          <PasswordForm lang={lang} shown={shown} t={words} phone={member.phone} />
        </section>

        <section className="member-split member-split--wide" aria-labelledby="account-orders">
          <h2 id="account-orders" className="t-sub">
            {t.orders}
          </h2>
          {orders.length ? (
            <ol className="member-orders">
              {orders.map((o) => (
                <li key={o.code} className="member-order">
                  <header>
                    <span className="code ltr">{o.code}</span>
                    <span className="status" data-s={o.status}>
                      {c.track.statuses[o.status]}
                    </span>
                    <time dateTime={o.createdAt}>
                      {c.track.registered} {date(lang, o.createdAt)}
                    </time>
                  </header>
                  <ul>
                    {o.lines.map((l, i) => (
                      <li key={`${l.id}-${i}`}>
                        <span {...own(lang, l.title)}>{tr(lang, l.title)}</span>
                        {l.qty > 1 ? <i>× {num(lang, l.qty)}</i> : null}
                        <b aria-hidden="true" />
                        <span className="amount">{l.price == null ? c.shop.quote : l.price === 0 ? c.common.free : money(lang, l.price * l.qty)}</span>
                      </li>
                    ))}
                  </ul>
                  <div className="sum-row">
                    <span>{c.cart.total}</span>
                    <strong>{money(lang, o.total)}</strong>
                  </div>
                  {o.quoted > 0 ? (
                    <p className="note">
                      {num(lang, o.quoted)} {c.cart.quoted}
                    </p>
                  ) : null}
                  <Link href={`${href(lang, "/track")}?code=${encodeURIComponent(o.code)}`} className="link">
                    {c.nav.track}
                  </Link>
                </li>
              ))}
            </ol>
          ) : (
            <p className="member-none">{t.noOrders}</p>
          )}
        </section>

        <form action={signOutAction} className="member-out">
          <input type="hidden" name="lang" value={lang} />
          <button type="submit" className="btn btn-line">
            {t.logout}
            <Arrow />
          </button>
        </form>
      </div>
    </>
  );
}
