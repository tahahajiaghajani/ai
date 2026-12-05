// Images of whole report cards and dashboards, made in the browser with nothing beyond it (air-gapped: no library, no
// server). The part of the page is copied, with the styles each element has on screen, into an SVG <foreignObject>; each
// chart goes in as its own image (chartPng), the bundled Vazirmatn as embedded font files, and the browser draws that SVG
// on a canvas. The browser itself lays out the copy's Persian text, so it reads as it does on the screen.
//
// While it is copied the part carries SNAPSHOT_CLASS, which reports.css shows as its print: no controls (.no-print, the
// pager), and in place of data that may not leave the screen (.rpt-no-export) its notice (.rpt-print-refused). The class
// is on and off within one task, so the screen never shows it.
import * as echarts from "echarts";
import { chartPng } from "./png";

const SVG_NS = "http://www.w3.org/2000/svg";
const XHTML_NS = "http://www.w3.org/1999/xhtml";

/** The class a part of the page carries while it is copied (reports.css). */
export const SNAPSHOT_CLASS = "rpt-snapshot";

/** What a browser that cannot draw the copy says (an old one, or one that will not read the canvas back). */
export const NOT_DRAWN = "این مرورگر تصویر را نساخت؛ از «چاپ / PDF» استفاده کنید.";

export interface SnapshotOptions {
  /** Image pixels per CSS pixel: 2 keeps text sharp on paper and on a 100% office screen. */
  scale?: number;
  /** The white margin around the part, in CSS pixels. */
  padding?: number;
}

export interface Snapshot {
  /** The SVG of the copy. */
  svg: string;
  /** The image's size in pixels. */
  width: number;
  height: number;
}

/** A PNG of a part of the page as its print shows it. */
export async function snapshotPng(node: HTMLElement, options: SnapshotOptions = {}): Promise<Blob> {
  const shot = await snapshotSvg(node, options);
  try {
    const image = await loadImage(`data:image/svg+xml;charset=utf-8,${encodeURIComponent(shot.svg)}`);
    const canvas = document.createElement("canvas");
    canvas.width = shot.width;
    canvas.height = shot.height;
    const ctx = canvas.getContext("2d")!;
    ctx.fillStyle = "#ffffff";
    ctx.fillRect(0, 0, shot.width, shot.height);
    ctx.drawImage(image, 0, 0, shot.width, shot.height);
    return await new Promise<Blob>((resolve, reject) => canvas.toBlob((b) => (b ? resolve(b) : reject(new Error(NOT_DRAWN))), "image/png"));
  } catch (cause) {
    throw new Error(NOT_DRAWN, { cause });
  }
}

/** The SVG a part of the page is drawn from: its copy at its size on screen, `padding` around it, `scale` pixels a pixel. */
export async function snapshotSvg(node: HTMLElement, options: SnapshotOptions = {}): Promise<Snapshot> {
  const padding = options.padding ?? 16;
  const copier = new Copier();
  let copy: Element | null;
  let width: number;
  let height: number;
  node.classList.add(SNAPSHOT_CLASS);
  try {
    const box = node.getBoundingClientRect();
    width = Math.ceil(box.width) + 2 * padding;
    height = Math.ceil(box.height) + 2 * padding;
    copier.scale = fitScale(width, height, options.scale ?? 2);
    copy = copier.copy(node, null);
  } finally {
    node.classList.remove(SNAPSHOT_CLASS);
    copier.dispose();
  }
  if (!copy) throw new Error(NOT_DRAWN);
  copy.classList.remove(SNAPSHOT_CLASS);
  const css = (await embeddedFonts(copier.fonts)) + copier.rules.join("");
  const scale = copier.scale;
  const lang = node.closest("[lang]")?.getAttribute("lang") ?? document.documentElement.lang;
  const svg =
    `<svg xmlns="${SVG_NS}" width="${Math.round(width * scale)}" height="${Math.round(height * scale)}" viewBox="0 0 ${width} ${height}">` +
    `<foreignObject x="0" y="0" width="${width}" height="${height}">` +
    `<div xmlns="${XHTML_NS}"${lang ? ` lang="${xmlAttr(lang)}"` : ""} style="box-sizing:border-box;width:${width}px;height:${height}px;padding:${padding}px;background:#ffffff">` +
    (css ? `<style>${xmlText(css)}</style>` : "") +
    new XMLSerializer().serializeToString(copy) +
    "</div></foreignObject></svg>";
  return { svg, width: Math.round(width * scale), height: Math.round(height * scale) };
}

/** The scale of an image a browser can still draw and save: at most 16 000 pixels a side and 100 million in all. */
export function fitScale(width: number, height: number, wanted: number): number {
  const w = Math.max(width, 1);
  const h = Math.max(height, 1);
  return Math.max(0.25, Math.min(wanted, 16000 / w, 16000 / h, Math.sqrt(1e8 / (w * h))));
}

// ------------------------------------------------------------------------------------------------------- the copy
/** Styles not worth copying: motion (an image stands still), what only a pointer uses, and a path's shape (its `d`
 * attribute has it). */
const SKIP = /^(--|animation|transition|cursor|pointer-events|user-select|-webkit-user-select|caret-color|will-change|-webkit-tap-highlight-color|d$)/;
/** Elements that draw nothing. */
const SKIP_TAGS = new Set(["script", "style", "link", "template", "noscript"]);
/** Styles whose value on screen is the box's size rather than what was set («auto» unless set). */
const SIZES = ["width", "height", "inline-size", "block-size"];

type Styles = Map<string, string>;

function read(style: CSSStyleDeclaration): Styles {
  const out: Styles = new Map();
  for (let i = 0; i < style.length; i++) {
    const name = style.item(i);
    if (!SKIP.test(name)) out.set(name, style.getPropertyValue(name));
  }
  return out;
}

/**
 * The inline style of a copied element: each style it has that differs from an element of its kind without any of the
 * page's stylesheets (`defaults`) or from its parent's. What equals both comes out right in the copy either way: the
 * same as the default if it is not inherited, the same as the parent's if it is.
 */
export function styleText(own: Styles, parent: Styles | null, defaults: Styles): string {
  let css = "";
  for (const [name, value] of own) {
    if (value === defaults.get(name) && (parent === null || parent.get(name) === value)) continue;
    css += `${name}:${value};`;
  }
  return css;
}

/** Copies a part of the page with its styles inline, and notes the fonts its text uses. */
class Copier {
  scale = 2;
  /** The rules of the copied ::before and ::after. */
  readonly rules: string[] = [];
  /** Each font family the copied text names, with the weights it is drawn in. */
  readonly fonts = new Map<string, Set<number>>();
  private readonly defaults = new Defaults();

  copy(el: Element, parent: Styles | null): Element | null {
    if (SKIP_TAGS.has(el.localName)) return null;
    const style = getComputedStyle(el);
    if (style.display === "none") return null;
    const own = read(style);
    // a canvas of its own (a chart's canvases go with its image below)
    if (el instanceof HTMLCanvasElement) return this.canvas(el, own, parent);
    const out = el.cloneNode(false) as Element;
    out.setAttribute("style", styleText(own, parent, this.defaults.of(el)) + (parent === null ? "margin:0;" : ""));
    this.pseudos(el, out, own);
    let text = false;
    // a chart: its own image, drawn sharp at the image's scale
    const chart = el instanceof HTMLElement && el.hasAttribute("_echarts_instance_") ? echarts.getInstanceByDom(el) : undefined;
    if (chart) {
      const img = document.createElement("img");
      img.setAttribute("src", chartPng(chart, this.scale));
      img.setAttribute("style", "display:block;width:100%;height:100%");
      out.appendChild(img);
      return out;
    }
    if (el instanceof HTMLInputElement) {
      out.setAttribute("value", el.value);
      if (el.checked) out.setAttribute("checked", "");
      else out.removeAttribute("checked");
      text ||= el.value !== "";
    }
    if (el instanceof HTMLImageElement) {
      const src = imageData(el);
      out.removeAttribute("srcset");
      if (src) out.setAttribute("src", src);
      else out.removeAttribute("src");
    }
    if (el instanceof HTMLTextAreaElement) {
      out.textContent = el.value;
      text ||= el.value !== "";
    } else {
      for (const child of Array.from(el.childNodes)) {
        if (child.nodeType === Node.TEXT_NODE) {
          out.appendChild(child.cloneNode());
          text ||= /\S/.test(child.nodeValue ?? "");
        } else if (child.nodeType === Node.ELEMENT_NODE) {
          const copied = this.copy(child as Element, own);
          if (copied) out.appendChild(copied);
        }
      }
    }
    if (text) this.useFont(own);
    return out;
  }

  /** A canvas: an image of its pixels in its place. */
  private canvas(el: HTMLCanvasElement, own: Styles, parent: Styles | null): Element {
    const img = document.createElement("img");
    img.setAttribute("style", styleText(own, parent, this.defaults.of(img)));
    try {
      img.setAttribute("src", el.toDataURL("image/png"));
    } catch {
      // a canvas the page may not read stays blank, at its size
    }
    return img;
  }

  /** The element's ::before and ::after, as rules of a class of its own. */
  private pseudos(el: Element, out: Element, own: Styles) {
    for (const pseudo of ["::before", "::after"]) {
      const style = getComputedStyle(el, pseudo);
      const content = style.getPropertyValue("content");
      if (!content || content === "none" || content === "normal" || style.display === "none") continue;
      const styles = read(style);
      const name = `rv${this.rules.length}`;
      out.classList.add(name);
      this.rules.push(`.${name}${pseudo}{${styleText(styles, own, this.defaults.of(el, pseudo))}}`);
      // a text of its own: a quoted string with more than spaces
      if (/^["']/.test(content) && /\S/.test(content.slice(1, -1))) this.useFont(styles);
    }
  }

  private useFont(own: Styles) {
    const weight = fontWeight(own.get("font-weight"));
    for (const family of fontFamilies(own.get("font-family") ?? "")) {
      const weights = this.fonts.get(family) ?? new Set<number>();
      weights.add(weight);
      this.fonts.set(family, weights);
    }
  }

  dispose() {
    this.defaults.dispose();
  }
}

/** The styles of each kind of element with none of the page's stylesheets: an empty page of its own (an iframe). */
class Defaults {
  private frame: HTMLIFrameElement | null = null;
  private readonly cache = new Map<string, Styles>();

  of(el: Element, pseudo?: string): Styles {
    const svg = el.namespaceURI === SVG_NS;
    const key = pseudo ?? `${svg ? "svg:" : ""}${el.localName}`;
    let found = this.cache.get(key);
    if (!found) {
      const doc = this.document();
      let host: Element;
      let probe: Element;
      if (pseudo) {
        host = probe = doc.createElement("div");
        probe.className = "p";
      } else if (svg) {
        host = doc.createElementNS(SVG_NS, "svg");
        probe = el.localName === "svg" ? host : host.appendChild(doc.createElementNS(SVG_NS, el.localName));
      } else {
        host = probe = doc.createElement(el.localName);
      }
      doc.body.appendChild(host);
      found = read(doc.defaultView!.getComputedStyle(probe, pseudo ?? null));
      host.remove();
      // the size a probe is given is its box's (an empty block: 0 high), not a default: a copy writes its own
      for (const size of SIZES) if (found.has(size)) found.set(size, "auto");
      this.cache.set(key, found);
    }
    return found;
  }

  private document(): Document {
    if (!this.frame) {
      this.frame = document.createElement("iframe");
      this.frame.setAttribute("aria-hidden", "true");
      this.frame.tabIndex = -1;
      this.frame.style.cssText = "position:fixed;left:-10000px;top:0;width:10px;height:10px;border:0;visibility:hidden";
      document.body.appendChild(this.frame);
      const doc = this.frame.contentDocument!;
      doc.open();
      doc.write("<!DOCTYPE html><html><head><style>.p::before,.p::after{content:''}</style></head><body></body></html>");
      doc.close();
    }
    return this.frame.contentDocument!;
  }

  dispose() {
    this.frame?.remove();
    this.frame = null;
  }
}

/** An image of the page as a data URL (an image may load nothing), or null when the page may not read it. */
function imageData(img: HTMLImageElement): string | null {
  const src = img.currentSrc || img.src;
  if (src.startsWith("data:")) return src;
  if (!img.complete || !img.naturalWidth) return null;
  try {
    const canvas = document.createElement("canvas");
    canvas.width = img.naturalWidth;
    canvas.height = img.naturalHeight;
    canvas.getContext("2d")!.drawImage(img, 0, 0);
    return canvas.toDataURL("image/png");
  } catch {
    return null;
  }
}

// ------------------------------------------------------------------------------------------------------ fonts
/** The family names of a font-family list, lower case and unquoted. */
export function fontFamilies(list: string): string[] {
  return list.split(",").map((f) => f.trim().replace(/^["']|["']$/g, "").toLowerCase()).filter(Boolean);
}

function fontWeight(value: string | undefined): number {
  if (value === "bold") return 700;
  const n = Number(value);
  return Number.isFinite(n) && n > 0 ? n : 400;
}

interface Face { family: string; low: number; high: number; rule: CSSFontFaceRule; base: string }

/** The @font-face rules of the page's stylesheets (inside @media and @supports too), each with the address its files are
 * relative to. */
function fontFaces(sheets: Iterable<CSSStyleSheet>): Face[] {
  const faces: Face[] = [];
  const walk = (rules: CSSRuleList, base: string) => {
    for (const rule of Array.from(rules)) {
      if (rule instanceof CSSFontFaceRule) {
        const [low, high = low] = rule.style.getPropertyValue("font-weight").trim().split(/\s+/).map((w) => fontWeight(w === "normal" ? "400" : w));
        faces.push({ family: fontFamilies(rule.style.getPropertyValue("font-family"))[0] ?? "", low, high, rule, base });
      } else if ("cssRules" in rule) {
        walk((rule as CSSGroupingRule).cssRules, base);
      }
    }
  };
  for (const sheet of Array.from(sheets)) {
    let rules: CSSRuleList;
    try {
      rules = sheet.cssRules;
    } catch {
      continue; // another origin's sheet
    }
    walk(rules, sheet.href ?? document.baseURI);
  }
  return faces;
}

/** The font files already read, by address (a failed read is tried again next time). */
const fontFiles = new Map<string, Promise<string | null>>();

function fontFile(url: string): Promise<string | null> {
  let found = fontFiles.get(url);
  if (!found) {
    found = fetch(url)
      .then(async (res) => (res.ok ? dataUrl(await res.blob()) : null))
      .catch(() => null)
      .then((data) => {
        if (!data) fontFiles.delete(url);
        return data;
      });
    fontFiles.set(url, found);
  }
  return found;
}

const dataUrl = (blob: Blob) =>
  new Promise<string>((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result));
    reader.onerror = () => reject(reader.error);
    reader.readAsDataURL(blob);
  });

/**
 * The @font-face rules of the faces the copy's text is drawn in — for each family and weight, the face the page would
 * choose (the one whose weights hold it, else the nearest) — with their files embedded. A face whose file cannot be read
 * is left out: its text falls back to the system's fonts.
 */
export async function embeddedFonts(used: Map<string, Set<number>>, sheets: Iterable<CSSStyleSheet> = document.styleSheets): Promise<string> {
  const faces = fontFaces(sheets);
  const chosen = new Set<Face>();
  for (const [family, weights] of used) {
    const own = faces.filter((f) => f.family === family);
    if (!own.length) continue;
    for (const w of weights) {
      const holding = own.filter((f) => f.low <= w && w <= f.high);
      const distance = (f: Face) => Math.min(Math.abs(f.low - w), Math.abs(f.high - w));
      for (const f of holding.length ? holding : [own.reduce((a, b) => (distance(b) < distance(a) ? b : a))]) chosen.add(f);
    }
  }
  const rules = await Promise.all([...chosen].map(async ({ rule, base }) => {
    let css = rule.cssText;
    for (const [whole, , url] of rule.cssText.matchAll(/url\(\s*(['"]?)(.*?)\1\s*\)/g)) {
      if (url.startsWith("data:")) continue;
      const data = await fontFile(new URL(url, base).href);
      if (!data) return "";
      css = css.replace(whole, () => `url("${data}")`);
    }
    return css;
  }));
  return rules.join("");
}

// --------------------------------------------------------------------------------------------------------- SVG
const xmlText = (s: string) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
const xmlAttr = (s: string) => xmlText(s).replace(/"/g, "&quot;");

function loadImage(src: string): Promise<HTMLImageElement> {
  return new Promise((resolve, reject) => {
    const img = new Image();
    img.onload = () => resolve(img);
    img.onerror = () => reject(new Error(NOT_DRAWN));
    img.src = src;
  });
}
