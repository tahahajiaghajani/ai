"use client";

import { useState } from "react";
import type { Lang } from "@/lib/i18n";
import type { Pic } from "@/lib/types";
import { Cover } from "@/components/ui/cover";

/**
 * The face of a product page: the cover, large, and under it the other pictures as small frames; choosing one
 * sets it in the large frame. Without JavaScript a small frame is a plain link to its picture.
 */
export function Gallery({ lang, cover, pictures, title, byline, paper, sample, label }: { lang: Lang; cover: Pic | null; pictures: Pic[]; title: string; byline?: string; paper?: boolean; sample?: string; label: string }) {
  const all = cover ? [cover, ...pictures] : pictures;
  const [at, setAt] = useState(0);
  const shown = all[at];
  // the cover (or the typeset one) stands as a book; any other picture is laid flat in the same frame
  const asBook = at === 0 && (!!cover || !all.length);
  return (
    <div className="shop-gallery">
      <div className="shop-stage">
        {asBook || !shown ? (
          <Cover pic={cover} title={title} byline={byline} lang={lang} paper={paper} sample={sample} sizes="(min-width: 56rem) 24rem, 70vw" eager />
        ) : (
          <span className="shop-plate" style={shown.blur ? { backgroundImage: `url(${shown.blur})` } : undefined}>
            <img key={shown.src} src={shown.src} srcSet={shown.srcset} sizes="(min-width: 56rem) 24rem, 70vw" width={shown.w} height={shown.h} alt={title} decoding="async" />
          </span>
        )}
      </div>
      {all.length > 1 ? (
        <ul className="shop-thumbs" aria-label={label}>
          {all.map((p, i) => (
            <li key={p.src}>
              <a
                href={p.src}
                aria-current={i === at ? "true" : undefined}
                onClick={(e) => {
                  e.preventDefault();
                  setAt(i);
                }}
              >
                <img src={p.src} srcSet={p.srcset} sizes="5rem" width={p.w} height={p.h} alt="" loading="lazy" decoding="async" />
                <span className="sr">{`${label} ${i + 1}`}</span>
              </a>
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}
