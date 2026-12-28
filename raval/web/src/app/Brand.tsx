// The brand's mark and its Persian lockup as the app draws them; the masters, their colours and how to use them are
// raval/branding (README.md). The tile is brand.css's .raval-logo (the brand's gradient, the master tile's corner); the
// «و» and the logotype are the masters' outlines in currentColor, so this file writes no colour of its own
// (palette.test.ts) and brand.test.tsx checks they are still the masters' paths.

/** The «و» of branding/mark.svg, in the mark's 64-unit square. */
export const MARK_GLYPH =
  "M53.17 30.4v4.28c-.01 9.85-18.86 17.86-42.34 18.12c8.28-1.73 15.22-4.42 19.96-7.71c-5.66-2.47-9.63-8.11-9.63-14.69c0-8.84 7.17-16 16.01-16c8.84 0 16 7.16 16 16zm-8.96 0c0-3.89-3.15-7.04-7.04-7.04c-3.89 0-7.04 3.15-7.04 7.04c0 3.89 3.15 7.04 7.04 7.04c3.89 0 7.04-3.15 7.04-7.04z";

/** «روال» of branding/lockup-fa.svg: the logotype's box is 176.5 × 126.59 units, the tile beside it as tall as it. */
export const WORDMARK_FA =
  "M11.5 60v31.6c0 11.3 9.6 20.5 21.5 20.5c11.9 0 21.5-9.2 21.5-20.5v-86.4l11.5-5.2v96.6c0 16.6-14.8 30-33 30c-18.2 0-33-13.4-33-30v-31.4zm139 11.6v9c0 19.4-10.3 36.5-25.7 46h-3.1c7.2-9.3 12.4-20.4 14.6-32.4c-3.3 1.5-6.9 2.4-10.8 2.4c-13.8 0-25-11.2-25-25c0-13.8 11.2-25 25-25c13.8 0 25 11.2 25 25zm-70.5-66.4l11.5-5.2v96.6h-11.5zm83.5 50.3l13-5.8v30.9c0 19.4-10.3 36.5-25.7 46h-3.1c9.9-12.7 15.8-28.7 15.8-46zm-25.5 15.3c0-6.9-5.6-12.5-12.5-12.5c-6.9 0-12.5 5.6-12.5 12.5c0 6.9 5.6 12.5 12.5 12.5c6.9 0 12.5-5.6 12.5-12.5z";

/** The mark: the tile with the «و». Decoration beside the product's name, which says it (aria-hidden). */
export function BrandMark() {
  return (
    <span className="raval-logo" aria-hidden>
      <svg viewBox="0 0 64 64" focusable="false">
        <path fill="currentColor" d={MARK_GLYPH} />
      </svg>
    </span>
  );
}

/** The Persian lockup: the mark at the start (on the right), «روال» beside it, 0.3 of the tile apart (brand.css). The
 *  heading it stands in names the app for screen readers (aria-hidden). */
export function BrandLockup() {
  return (
    <span className="raval-lockup" aria-hidden>
      <BrandMark />
      <svg className="raval-wordmark" viewBox="0 0 176.5 126.59" focusable="false">
        <path fill="currentColor" d={WORDMARK_FA} />
      </svg>
    </span>
  );
}
