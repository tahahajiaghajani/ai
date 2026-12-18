import type { Pic } from "@/lib/types";

/**
 * A plain <img srcset> from our own origin, over its blurred placeholder. `bw` shows it in black and white. `sync`
 * draws it only once it is decoded, never its ground first (the book turns pages that hold pictures).
 */
export function Picture({ pic, alt, sizes, className = "", eager = false, bw = false, sync = false, ratio }: { pic: Pic; alt: string; sizes: string; className?: string; eager?: boolean; bw?: boolean; sync?: boolean; ratio?: string }) {
  return (
    <span className={`pic ${bw ? "pic-bw" : ""} ${className}`} style={{ aspectRatio: ratio ?? `${pic.w} / ${pic.h}`, backgroundImage: pic.blur ? `url(${pic.blur})` : undefined }}>
      <img src={pic.src} srcSet={pic.srcset} sizes={sizes} width={pic.w} height={pic.h} alt={alt} loading={eager ? "eager" : "lazy"} decoding={sync ? "sync" : "async"} fetchPriority={eager ? "high" : undefined} />
    </span>
  );
}
