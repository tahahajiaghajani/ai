import { preload } from "react-dom";
import { FONT_PRELOAD, type FontSet } from "@/fonts";

/**
 * Rendered by a root layout: the faces of the first screen start downloading with the page (React puts one
 * <link rel="preload"> for each into the <head>).
 */
export function FontPreload({ set }: { set: FontSet }) {
  for (const href of FONT_PRELOAD[set]) preload(href, { as: "font", type: "font/woff2", crossOrigin: "anonymous" });
  return null;
}
