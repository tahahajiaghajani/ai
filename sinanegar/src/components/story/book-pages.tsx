import type { ReactNode } from "react";
import Link from "next/link";
import { COPY } from "@/content/copy";
import { STORY, type StoryPage } from "@/content/story";
import { href, num, tr, type Lang } from "@/lib/i18n";
import type { GalleryPhoto } from "@/lib/types";
import { Picture } from "@/components/ui/picture";
import { Arrow } from "@/components/site/icons";

/**
 * The leaves of «the Sinanegar book» (fx/book.tsx turns them): the owner's own story, cut into pages. Every
 * spread pairs a page of text (read first) with the photograph that belongs to it. The photographs and their
 * captions come from the panel («قاب‌ها»): `photos` is the map of data.getStoryPhotos().
 */
type Photos = Record<string, GalleryPhoto>;
function Cover({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  return (
    <div className="pg pg-cover">
      <img src="/brand/logo-white.svg" alt="" width={1000} height={974} decoding="sync" />
      <strong>{c.about.cover}</strong>
      <span>{c.about.coverSub}</span>
      <i />
    </div>
  );
}

function Epigraph({ lang }: { lang: Lang }) {
  const s = STORY[lang];
  return (
    <div className="pg pg-epigraph">
      <q>{s.motto}</q>
      <span>{s.mottoNote}</span>
    </div>
  );
}

/** the publisher's identity card, where a Persian book carries its own */
function Imprint({ lang }: { lang: Lang }) {
  const s = STORY[lang];
  return (
    <div className="pg pg-imprint">
      <div className="pg-head">
        <span>{s.name}</span>
        <b>{s.licence.title}</b>
      </div>
      <div className="pg-body">
        <dl>
          {s.licence.rows.map(([k, v]) => (
            <div key={k}>
              <dt>{k}</dt>
              <dd>{v}</dd>
            </div>
          ))}
        </dl>
      </div>
      <div className="pg-folio">{num(lang, 2)}</div>
    </div>
  );
}

function Text({ lang, part, page, folio }: { lang: Lang; part: string; page: StoryPage; folio: number }) {
  return (
    <div className="pg">
      <div className="pg-head">
        <span>{part}</span>
        <b>{page.head}</b>
      </div>
      <div className="pg-body">
        {page.text.map((p, i) => (
          <p key={i}>{p}</p>
        ))}
        {page.list ? (
          <ul>
            {page.list.map((x) => (
              <li key={x}>{x}</li>
            ))}
          </ul>
        ) : null}
      </div>
      <div className="pg-folio">{num(lang, folio)}</div>
    </div>
  );
}

function Photo({ lang, photo }: { lang: Lang; photo: GalleryPhoto | undefined }) {
  if (!photo) return <div className="pg pg-blank" />;
  const caption = tr(lang, photo.caption);
  return (
    <div className="pg pg-photo">
      <figure>
        <Picture pic={photo.pic} alt={caption} sizes="(min-width: 56rem) 32rem, 88vw" bw sync />
        {caption ? <figcaption>{caption}</figcaption> : null}
      </figure>
    </div>
  );
}

function End({ lang, to, label }: { lang: Lang; to: string; label: string }) {
  const c = COPY[lang];
  return (
    <div className="pg pg-end">
      <div className="pg-body">
        <img src="/brand/logo.svg" alt="" width={1000} height={974} decoding="sync" className="w-[26cqw]" />
        <p>{c.about.end}</p>
        <Link href={href(lang, to)} className="btn">
          {label}
          <Arrow />
        </Link>
      </div>
    </div>
  );
}

/** the whole book of the About page: cover, motto, identity card, then seven spreads of text and photograph */
export function aboutBook(lang: Lang, photos: Photos): ReactNode[] {
  const s = STORY[lang];
  const pages: ReactNode[] = [<Cover key="c" lang={lang} />, <Epigraph key="e" lang={lang} />, <Imprint key="i" lang={lang} />];
  const chapters = [...s.about.pages.map((p) => ({ part: s.about.title, p })), ...s.director.pages.map((p) => ({ part: s.director.title, p }))];
  chapters.forEach(({ part, p }, i) => {
    pages.push(<Text key={`t${i}`} lang={lang} part={part} page={p} folio={3 + i * 2} />, <Photo key={`p${i}`} lang={lang} photo={photos[p.photo]} />);
  });
  return pages;
}

/** a short proof of the same book for the home page: two spreads, the motto and the way to the whole story */
export function teaserBook(lang: Lang, photos: Photos): ReactNode[] {
  const s = STORY[lang];
  const c = COPY[lang];
  const [first, , today] = s.about.pages;
  return [
    <Cover key="c" lang={lang} />,
    <Text key="t0" lang={lang} part={s.about.title} page={first} folio={1} />,
    <Photo key="p0" lang={lang} photo={photos[first.photo]} />,
    <Text key="t1" lang={lang} part={s.about.title} page={today} folio={3} />,
    <Photo key="p1" lang={lang} photo={photos[today.photo]} />,
    <Epigraph key="e" lang={lang} />,
    <End key="end" lang={lang} to="/about" label={c.home.bookCta} />,
  ];
}
