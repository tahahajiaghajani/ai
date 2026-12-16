import { COPY } from "@/content/copy";
import { STORY } from "@/content/story";
import { getContact, getItems, getPosts, getStoryPhotos, getWorks } from "@/lib/data";
import type { Lang } from "@/lib/i18n";
import { houseJsonLd } from "@/lib/seo";
import { Intro } from "@/components/fx/intro";
import { Typewriter } from "@/components/fx/typewriter";
import { Book } from "@/components/fx/book";
import { Journey } from "@/components/fx/journey";
import { teaserBook } from "@/components/story/book-pages";
import { HomeCall, HomeEvents, HomeServices, HomeShelf, HomeShop } from "@/components/home/sections";

export async function HomePage({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const s = STORY[lang];
  const [photos, works, items, posts, contact] = await Promise.all([getStoryPhotos(), getWorks(), getItems(), getPosts(), getContact()]);
  // the chapters after the effects are numbered as printed: an empty one takes no number
  const chapters = [true, works.length > 0, items.some((i) => i.kind !== "service"), posts.length > 0];
  const of = chapters.filter(Boolean).length;
  const no = (i: number) => chapters.slice(0, i + 1).filter(Boolean).length;
  return (
    <>
      <script type="application/ld+json" dangerouslySetInnerHTML={{ __html: houseJsonLd(lang, contact) }} />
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
      <HomeServices lang={lang} n={no(0)} of={of} />
      <HomeShelf lang={lang} n={no(1)} of={of} works={works} />
      <HomeShop lang={lang} n={no(2)} of={of} items={items} />
      <HomeEvents lang={lang} n={no(3)} of={of} posts={posts} />
      <HomeCall lang={lang} />
    </>
  );
}
