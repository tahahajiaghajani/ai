import { COPY } from "@/content/copy";
import { channels, type Channel } from "@/lib/contact";
import { num, type Lang } from "@/lib/i18n";
import type { Contact } from "@/lib/types";
import { PERSIAN, OutIcon } from "@/components/content/kit";
import { CHANNEL_ICONS } from "@/components/site/icons";

/** the channels that lead to another site (they open in a new tab); tel: and mailto: stay with the visitor */
const OUTWARD = new Set(["instagram", "telegram", "bale", "whatsapp"]);
const PHONES = new Set(["landline", "mobile", "whatsapp"]);

function Value({ lang, ch }: { lang: Lang; ch: Channel }) {
  // a number is read in the page's own digits; an address or the hours typed in Persian keep their direction
  const text = ch.ltr && PHONES.has(ch.key) ? num(lang, ch.text) : ch.text;
  const own = ch.ltr ? { className: "ltr" } : lang === "en" && PERSIAN.test(ch.text) ? ({ lang: "fa", dir: "rtl" } as const) : {};
  // the address is plain text: its map has a quiet link of its own
  if (!ch.href || ch.key === "address") return <span {...own}>{text}</span>;
  return (
    <a href={ch.href} {...own} {...(OUTWARD.has(ch.key) ? { target: "_blank", rel: "noopener noreferrer" } : {})}>
      {text}
    </a>
  );
}

/**
 * The contact channels, set like the imprint page of a book: an identity card whose every row is one filled
 * channel. A channel the manager has left empty is not there at all — neither its value nor its title — and with
 * none filled only a calm line stands in the card's place.
 */
export function Imprint({ lang, contact }: { lang: Lang; contact: Contact }) {
  const t = COPY[lang].contact;
  const rows = channels(contact, lang);
  const map = /^https?:\/\/\S+$/i.test(contact.map.trim()) ? contact.map.trim() : "";
  const mapLink = map ? (
    <a href={map} className="ct-map t-type" target="_blank" rel="noopener noreferrer">
      {t.map}
      <OutIcon />
    </a>
  ) : null;
  if (!rows.length && !map) return <p className="ct-none">{t.emptyChannels}</p>;
  return (
    <section className="colophon ct-imprint" aria-labelledby="ct-imprint">
      <h2 id="ct-imprint">{t.channelsTitle}</h2>
      {rows.length ? (
        <dl>
          {rows.map((ch) => (
            <div key={ch.key} className="ct-row">
              <dt>
                {CHANNEL_ICONS[ch.key]}
                {ch.label}
              </dt>
              <dd>
                <Value lang={lang} ch={ch} />
                {ch.key === "address" ? mapLink : null}
              </dd>
            </div>
          ))}
        </dl>
      ) : null}
      {/* a map without a written address still gets its link */}
      {map && !rows.some((r) => r.key === "address") ? <p className="ct-map-alone">{mapLink}</p> : null}
    </section>
  );
}
