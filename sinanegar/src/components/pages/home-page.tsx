import { COPY } from "@/content/copy";
import { STORY } from "@/content/story";
import { getStoryPhotos } from "@/lib/data";
import type { Lang } from "@/lib/i18n";
import { Intro } from "@/components/fx/intro";
import { Typewriter } from "@/components/fx/typewriter";
import { Book } from "@/components/fx/book";
import { Journey } from "@/components/fx/journey";
import { teaserBook } from "@/components/story/book-pages";

export async function HomePage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const s = STORY[lang];
  const photos = await getStoryPhotos();
  return (
    <>
      <Intro label={c.common.skip} alt={c.brand} />
      <Typewriter
        lines={s.slogan.lines}
        accent={s.slogan.accent}
        cornerA={c.home.est}
        cornerB={c.home.licence}
        labels={{ skip: c.common.skip, replay: c.common.replay, soundOn: c.common.soundOn, soundOff: c.common.soundOff, cue: c.common.scroll }}
      />
      <Journey
        lang={lang}
        title={s.preface.title}
        running={s.name}
        first={s.preface.first}
        second={s.preface.second}
        keys={[...s.preface.near, ...s.preface.far]}
        hint={c.home.journeyHint}
        actions={[
          { label: c.nav.services, path: "/services" },
          { label: c.nav.collaborate, path: "/collaborate", line: true },
        ]}
      />
      <Book lang={lang} pages={teaserBook(lang, photos)} hint={c.about.bookHint} label={c.about.cover} />
    </>
  );
}
