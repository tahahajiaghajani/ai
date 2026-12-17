import type { Metadata } from "next";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { mediaByIds, picOf } from "@/lib/media";
import { readSetting, type PhotoEntry } from "@/lib/settings";
import { GALLERY_ORDER, PHOTOS } from "@/content/photos";
import { STORY } from "@/content/story";
import { PhotosEditor } from "@/components/admin/settings/photos-editor";
import type { Frame } from "@/components/admin/settings/words";
import { NoDb, Notice, OutIcon, Page } from "@/components/admin/ui";

export const metadata: Metadata = { title: "قاب‌ها و عکس‌ها" };

/** the built-in pictures that have a page in «the Sinanegar book» (components/story/book-pages.tsx reads the same list) */
const IN_BOOK = new Set([...STORY.fa.about.pages, ...STORY.fa.director.pages].map((p) => p.photo));

/**
 * Every photograph of the site and the words under it: the album «قاب‌های ماندگار» and the pictures inside the
 * pages of the book on the home and About pages. Until the manager saves a list of their own, the built-in one
 * (src/content/photos.ts) is shown, in its built-in order.
 */
export default async function PhotosSettings() {
  await requireAdminPage();
  if (!hasDb())
    return (
      <Page group="محتوا" title="قاب‌ها و عکس‌ها">
        <NoDb />
      </Page>
    );
  const stored = await readSetting("photos");
  const list: PhotoEntry[] = stored?.list ? [...stored.list] : GALLERY_ORDER.map((seed) => ({ seed, ...PHOTOS[seed].caption }));
  // a built-in picture the stored list does not know (a newer version of the site brought it) waits at the end, out of the album
  for (const seed of Object.keys(PHOTOS)) if (!list.some((e) => e.seed === seed)) list.push({ seed, ...PHOTOS[seed].caption, hidden: !!stored?.list });
  const media = await mediaByIds(list.map((e) => e.media));

  const frames: Frame[] = [];
  list.forEach((e, i) => {
    const seed = e.seed && PHOTOS[e.seed] ? e.seed : undefined;
    const m = e.media ? media.get(e.media) : undefined;
    const pic = m ? picOf(m) : null;
    // an added frame whose picture is gone has nothing to show (the site skips it too)
    if (!seed && !pic) return;
    frames.push({ key: seed ?? e.media ?? `e${i}`, seed, media: pic ? e.media : undefined, pic, fa: e.fa || "", en: e.en || "", hidden: !!e.hidden, inBook: !!seed && IN_BOOK.has(seed) });
  });

  return (
    <Page
      group="محتوا"
      title="قاب‌ها و عکس‌ها"
      actions={
        <a className="ad-btn ad-btn-line" href="/about" target="_blank" rel="noopener">
          <OutIcon />
          کتاب سینانگار در سایت
        </a>
      }
    >
      <Notice title="ترتیب این فهرست، ترتیب آلبوم «قاب‌های ماندگار» است.">
        عکس و متن زیر هر قاب را می‌توانید عوض کنید. عکسی که در کتاب سینانگار به‌کار رفته، در صفحه‌های کتاب (صفحۀ نخست و «دربارۀ سینانگار») می‌ماند، حتی اگر از آلبوم بیرونش ببرید. تا «ذخیره» را نزنید چیزی در سایت عوض نمی‌شود.
      </Notice>
      {/* a saved list comes back from the server as a new starting point */}
      <PhotosEditor key={JSON.stringify(stored?.list ?? null)} initial={frames} />
    </Page>
  );
}
