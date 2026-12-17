import Link from "next/link";
import { redirect } from "next/navigation";
import { COPY } from "@/content/copy";
import { hasDb } from "@/lib/db";
import { href, type Lang } from "@/lib/i18n";
import { currentMember, membersEnabled, safeNext } from "@/lib/members";
import { AuthPing } from "@/components/member/auth-ping";
import { MemberDesk } from "@/components/member/card";
import { JoinForm, LoginForm } from "@/components/member/forms";

/**
 * The two doors of «کتابخانۀ من»: signing in and joining, each a membership card on a desk. `next` is where the
 * visitor was going (only a path of this site is believed); someone already signed in is sent straight on.
 * There is no SMS or e-mail behind membership, so a forgotten password is only explained: the house resets it.
 */
export async function AccountDoorPage({ lang, door, next }: { lang: Lang; door: "login" | "join"; next?: string | string[] }) {
  const c = COPY[lang];
  const t = c.account;
  const onward = safeNext(next, "");
  if (await currentMember()) redirect(onward || href(lang, "/library"));
  const login = door === "login";
  const words = { ...t, sending: c.common.sending, optional: c.common.optional, save: c.common.save };
  const other = `${href(lang, login ? "/account/join" : "/account/login")}${onward ? `?next=${encodeURIComponent(onward)}` : ""}`;
  // the moment this form was drawn: the guard's measure of time for a form sent without a script
  const shown = Date.now();
  return (
    <>
      <AuthPing />
      <header className="page-head wrap">
        <p className="kicker">{c.nav.library}</p>
        <h1 className="t-title">{login ? t.loginTitle : t.joinTitle}</h1>
        <p className="t-lede">{login ? t.loginLede : t.joinLede}</p>
      </header>
      <MemberDesk
        lang={lang}
        seal={login ? t.loginTitle : t.joinTitle}
        foot={
          <>
            <p>
              <Link href={other} className="link">
                {login ? t.toJoin : t.toLogin}
              </Link>
            </p>
            {login ? (
              <details className="member-forgot">
                <summary>{t.forgotLink}</summary>
                <p>
                  {t.forgot}{" "}
                  <Link href={href(lang, "/contact")} className="link">
                    {c.nav.contact}
                  </Link>
                </p>
              </details>
            ) : null}
          </>
        }
      >
        {membersEnabled() ? (
          login ? (
            <LoginForm lang={lang} shown={shown} t={words} next={onward} />
          ) : (
            <JoinForm lang={lang} shown={shown} t={words} next={onward} />
          )
        ) : (
          <p className="member-off">{hasDb() ? t.off : c.common.noDb}</p>
        )}
      </MemberDesk>
    </>
  );
}
