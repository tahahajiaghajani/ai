import type { Lang } from "@/lib/i18n";
import type { Pic } from "@/lib/types";

/**
 * The face of a book or a service: its picture when there is one, otherwise a cover set in type — cloth black
 * for books, a white title page for services — so a list never shows an empty box.
 */
export function Cover({ pic, title, byline, lang, paper = false, sample, sizes = "(min-width: 64rem) 18rem, 45vw", eager = false }: { pic: Pic | null; title: string; byline?: string; lang: Lang; paper?: boolean; sample?: string; sizes?: string; eager?: boolean }) {
  return (
    <span className={`cover ${paper && !pic ? "cover--paper" : ""}`} style={pic?.blur ? { backgroundImage: `url(${pic.blur})`, backgroundSize: "cover" } : undefined}>
      {pic ? (
        <img src={pic.src} srcSet={pic.srcset} sizes={sizes} width={pic.w} height={pic.h} alt={title} loading={eager ? "eager" : "lazy"} decoding="async" />
      ) : (
        <span className="cover-type" aria-hidden="true">
          <span className="band" />
          <strong>{title}</strong>
          {byline ? <em>{byline}</em> : null}
          <span className="imprint">
            <span>{lang === "fa" ? "سینانگار" : "Sinanegar"}</span>
            <img src={paper ? "/brand/logo.svg" : "/brand/logo-white.svg"} alt="" width={100} height={97} />
          </span>
        </span>
      )}
      {sample ? <span className="stamp">{sample}</span> : null}
    </span>
  );
}
