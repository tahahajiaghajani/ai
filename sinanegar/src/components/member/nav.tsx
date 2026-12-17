import Link from "next/link";
import { COPY } from "@/content/copy";
import { href, type Lang } from "@/lib/i18n";

/**
 * The running head of the member's pages: the two rooms («کتابخانۀ من», «حساب من») on one side, whose card it is
 * on the other. `inside` marks a page deeper in a room (an opened work): the room is lit, but it is not «this page».
 */
export function MemberRun({ lang, here, name, inside = false }: { lang: Lang; here: "library" | "account"; name: string; inside?: boolean }) {
  const c = COPY[lang];
  const rooms = [
    { key: "library", path: "/library", label: c.nav.library },
    { key: "account", path: "/account", label: c.nav.account },
  ] as const;
  return (
    <div className="wrap">
      <div className="runhead member-run">
        <nav aria-label={c.account.card}>
          {rooms.map((r) => (
            <Link key={r.key} href={href(lang, r.path)} data-on={r.key === here ? "" : undefined} aria-current={r.key === here && !inside ? "page" : undefined}>
              {r.label}
            </Link>
          ))}
        </nav>
        <span className="folio">{name}</span>
      </div>
    </div>
  );
}
