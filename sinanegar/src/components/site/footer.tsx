import Link from "next/link";
import { href, num, twin, type Lang } from "@/lib/i18n";
import { channels } from "@/lib/contact";
import { getContact } from "@/lib/data";
import { COPY, navItems } from "@/content/copy";
import { CHANNEL_ICONS } from "@/components/site/icons";
import { MotionToggle } from "@/components/site/motion-toggle";

const SOCIAL = new Set(["instagram", "telegram", "bale", "whatsapp"]);

/** The colophon. A contact channel the manager has not filled in is not drawn at all — neither value nor title. */
export async function Footer({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const all = channels(await getContact(), lang);
  const rows = all.filter((x) => ["address", "landline", "mobile", "email"].includes(x.key));
  const socials = all.filter((x) => SOCIAL.has(x.key));
  const items = navItems(lang);

  return (
    <footer className="site-foot">
      <div className="wrap">
        <div className="cols">
          <div>
            <img className="logo" src="/brand/logo-white.svg" alt={c.brand} width={100} height={97} loading="lazy" />
            <p className="slogan mt-5">{c.tagline}</p>
            {socials.length ? (
              <div className="socials">
                {socials.map((s) => (
                  <a key={s.key} href={s.href} target="_blank" rel="noopener noreferrer" aria-label={`${s.label}: ${s.text}`} title={s.label}>
                    {CHANNEL_ICONS[s.key]}
                  </a>
                ))}
              </div>
            ) : null}
          </div>
          <nav id="contents" aria-label={c.foot.explore}>
            <h2>{c.foot.explore}</h2>
            <ol className="toc toc-small">
              {items.map((i, n) => (
                <li key={i.key}>
                  <Link href={href(lang, i.path)}>
                    <span>{i.label}</span>
                    <i>{num(lang, n + 1)}</i>
                  </Link>
                </li>
              ))}
            </ol>
          </nav>
          {rows.length ? (
            <div>
              <h2>{c.foot.contact}</h2>
              <dl className="contact-list">
                {rows.map((r) => (
                  <div key={r.key}>
                    <dt>{r.label}</dt>
                    <dd className={r.ltr ? "ltr" : undefined} style={r.ltr ? { textAlign: "start" } : undefined}>
                      {r.href ? (
                        <a href={r.href} {...(r.key === "address" ? { target: "_blank", rel: "noopener noreferrer" } : {})}>
                          {r.key === "landline" || r.key === "mobile" ? num(lang, r.text) : r.text}
                        </a>
                      ) : (
                        r.text
                      )}
                    </dd>
                  </div>
                ))}
              </dl>
            </div>
          ) : null}
        </div>
        <div className="fine">
          <span>© {c.foot.rights}</span>
          <span>{c.foot.licence}</span>
          <Link href={href(lang, "/track")} className="foot-btn">
            {c.nav.track}
          </Link>
          <MotionToggle on={c.foot.motionOn} off={c.foot.motionOff} />
          <a href={twin(lang, href(lang, "/"))} className="foot-btn" lang={lang === "fa" ? "en" : "fa"}>
            {c.nav.other}
          </a>
        </div>
      </div>
    </footer>
  );
}
