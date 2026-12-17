import { COPY } from "@/content/copy";
import { STORY } from "@/content/story";
import { getGallery, getStoryPhotos } from "@/lib/data";
import { tr, type Lang } from "@/lib/i18n";
import { Book } from "@/components/fx/book";
import { LogoWriting } from "@/components/fx/logo-writing";
import { aboutBook } from "@/components/story/book-pages";
import { HomeCall, RunHead } from "@/components/home/sections";
import { Picture } from "@/components/ui/picture";

/**
 * «دربارۀ سینانگار»: the mark is written by the reed pen, then the house tells its own story as a book whose
 * pages turn with the scroll, and the album «قاب‌های ماندگار» closes it. Texts are the owner's (content/story.ts);
 * photographs and captions come from the panel.
 */
export async function AboutPage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const s = STORY[lang];
  const [photos, album] = await Promise.all([getStoryPhotos(), getGallery()]);
  return (
    <>
      <section className="about-hero">
        <div className="wrap">
          <div className="corners" aria-hidden="true">
            <span>{c.home.est}</span>
            <span>{c.home.licence}</span>
          </div>
          <LogoWriting play="now" duration={4200} again={c.about.write} alt={c.brand} />
          <h1 className="t-display">{c.about.title}</h1>
          <p className="t-lede">{c.about.lede}</p>
          <p className="about-motto">
            <q>{lang === "fa" ? `«${s.motto}»` : `“${s.motto}”`}</q>
            <span>{s.mottoNote}</span>
          </p>
        </div>
      </section>

      <Book lang={lang} pages={aboutBook(lang, photos)} hint={c.about.bookHint} label={c.about.cover} />

      {album.length ? (
        <section className="section band-mist about-frames" aria-labelledby="about-frames">
          <div className="wrap">
            <RunHead lang={lang} n={2} of={2} label={c.about.framesKicker} />
            <div className="about-frames-head" data-reveal>
              <h2 id="about-frames" className="t-title">
                {c.about.framesTitle}
              </h2>
            </div>
            <div className="frames">
              {album.map((f, i) => {
                const caption = tr(lang, f.caption);
                return (
                  <figure key={f.pic.id || f.pic.src} className="figure crop" data-reveal>
                    <Picture pic={f.pic} alt={caption} sizes="(min-width: 64rem) 24rem, (min-width: 40rem) 46vw, 92vw" bw eager={i === 0} />
                    {caption ? <figcaption>{caption}</figcaption> : null}
                  </figure>
                );
              })}
            </div>
          </div>
        </section>
      ) : null}

      <HomeCall lang={lang} />
    </>
  );
}
