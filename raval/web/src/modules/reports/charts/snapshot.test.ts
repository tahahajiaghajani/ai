// Images of whole cards and dashboards: a copy of the part of the page with its styles, drawn by the browser. The image
// shows what the print shows — no controls, no pager, and in place of data that may not leave the screen its notice —,
// each chart as its own image, and the bundled fonts its text is drawn in. Run: npx vitest run src/modules/reports
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const charts = vi.hoisted(() => new Map<Element, { name: string }>());
vi.mock("echarts", () => ({ getInstanceByDom: (el: Element) => charts.get(el) }));
vi.mock("./png", () => ({ chartPng: (chart: { name: string }, scale: number) => `data:image/png;base64,${chart.name}@${scale}` }));

import { embeddedFonts, fitScale, NOT_DRAWN, snapshotPng, snapshotSvg, styleText } from "./snapshot";

// the module's stylesheet, with its print and image rules
const REPORTS_CSS = readFileSync(resolve(dirname(fileURLToPath(import.meta.url)), "../reports.css"), "utf8");

function addStyle(css: string) {
  const style = document.createElement("style");
  style.textContent = css;
  document.head.appendChild(style);
  return style;
}

/** The fonts a stubbed server serves (any other address is missing), and the addresses asked for. */
function serveFonts(missing: string[] = []) {
  const asked: string[] = [];
  vi.stubGlobal("fetch", vi.fn(async (url: string) => {
    asked.push(url);
    if (missing.some((m) => url.endsWith(m))) return { ok: false, status: 404, blob: async () => new Blob([]) };
    return { ok: true, status: 200, blob: async () => new Blob([`font ${url}`], { type: "font/woff2" }) };
  }));
  return asked;
}

/** A part of the page with its size on screen (jsdom lays nothing out). */
function sized(el: HTMLElement, width: number, height: number) {
  el.getBoundingClientRect = () => ({ width, height, top: 0, left: 0, right: width, bottom: height, x: 0, y: 0, toJSON: () => ({}) });
  return el;
}

const parse = (svg: string) => new DOMParser().parseFromString(svg, "image/svg+xml");

beforeEach(() => {
  charts.clear();
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.head.innerHTML = "";
  document.body.innerHTML = "";
});

describe("the image of a dashboard", () => {
  it("shows what its print shows: its title, each chart as its own image, a notice for data that may not leave", async () => {
    addStyle(REPORTS_CSS);
    addStyle(`
      body { font-family: Vazirmatn, Tahoma, sans-serif; }
      @font-face { font-family: Vazirmatn; src: url("/assets/Vazirmatn-Regular.woff2") format("woff2"); font-weight: 400; }
      @font-face { font-family: Vazirmatn; src: url("/assets/Vazirmatn-Bold.woff2") format("woff2"); font-weight: 700; }
      @font-face { font-family: Vazirmatn; src: url("/assets/Vazirmatn-Black.woff2") format("woff2"); font-weight: 900; }
      @font-face { font-family: "Vazirmatn FD"; src: url("/assets/Vazirmatn-FD-Regular.woff2") format("woff2"); font-weight: 400; }
      .ant-pagination { font-family: "Vazirmatn FD", Vazirmatn; }`);
    const asked = serveFonts();
    document.body.innerHTML = `
      <div id="sheet" dir="rtl">
        <div class="rpt-print-title"><h2>داشبورد تسهیلات</h2></div>
        <div class="rpt-widget">
          <div class="head">وام‌ها <button class="no-print">تصویر این بخش</button></div>
          <div id="chart" _echarts_instance_="ec_1" style="height: 280px"><div><canvas width="600" height="280"></canvas></div></div>
          <p>جمع <b>۵۲۰</b> وام</p>
        </div>
        <div class="rpt-print-refused">«حقوق»: این بخش بدون دسترسی «خروجی و چاپ» چاپ نمی‌شود.</div>
        <div class="rpt-widget rpt-no-export">حقوق ماهانهٔ کارکنان</div>
        <ul class="ant-pagination"><li>۲</li></ul>
      </div>`;
    const sheet = sized(document.getElementById("sheet")!, 800, 600);
    charts.set(document.getElementById("chart")!, { name: "loans" });

    const shot = await snapshotSvg(sheet, { scale: 2, padding: 16 });
    expect([shot.width, shot.height]).toEqual([1664, 1264]); // (800 + 2×16) × 2
    const svg = parse(shot.svg);
    expect(svg.querySelector("parsererror")).toBeNull();
    expect(svg.documentElement.getAttribute("viewBox")).toBe("0 0 832 632");
    const drawn = svg.documentElement.textContent!;
    // the print's own parts: the dashboard's title, the notice in place of «حقوق»
    expect(drawn).toContain("داشبورد تسهیلات");
    expect(drawn).toContain("«حقوق»: این بخش بدون دسترسی «خروجی و چاپ» چاپ نمی‌شود.");
    const notice = [...svg.getElementsByTagName("div")].find((d) => d.getAttribute("class") === "rpt-print-refused")!;
    expect(notice.getAttribute("style")).toContain("border-top-style:dashed");
    // no data that may not leave the screen, no controls, no pager
    expect(drawn).not.toContain("حقوق ماهانهٔ کارکنان");
    expect(drawn).not.toContain("تصویر این بخش");
    expect(svg.getElementsByTagName("ul")).toHaveLength(0);
    // the chart: its own image at the image's scale, in its box
    const images = [...svg.getElementsByTagName("img")];
    expect(images.map((i) => i.getAttribute("src"))).toEqual(["data:image/png;base64,loans@2"]);
    expect(images[0].parentElement!.getAttribute("id")).toBe("chart");
    expect(svg.getElementsByTagName("canvas")).toHaveLength(0);
    // the text's fonts, embedded: regular and bold Vazirmatn only (not the pager's)
    const fonts = svg.getElementsByTagName("style")[0].textContent!;
    expect(fonts.match(/@font-face/g)).toHaveLength(2);
    expect(fonts).toContain("data:font/woff2;base64,");
    expect(asked.map((u) => new URL(u).pathname).sort()).toEqual(["/assets/Vazirmatn-Bold.woff2", "/assets/Vazirmatn-Regular.woff2"]);

    // the page itself is as it was
    expect(sheet.classList.contains("rpt-snapshot")).toBe(false);
    expect(sheet.querySelector(".no-print")).not.toBeNull();
    expect(document.querySelectorAll("iframe")).toHaveLength(0);
  });

  it("copies form values and keeps the part's own direction and language", async () => {
    document.documentElement.lang = "fa";
    document.body.innerHTML = `<div id="card" style="direction: rtl; color: rgb(31, 41, 55)"><input value="قدیم"><textarea>قدیم</textarea><span>متن</span></div>`;
    const card = sized(document.getElementById("card")!, 300, 100);
    (card.querySelector("input") as HTMLInputElement).value = "تهران";
    (card.querySelector("textarea") as HTMLTextAreaElement).value = "شرح تازه";
    serveFonts();
    const svg = parse((await snapshotSvg(card)).svg);
    const root = svg.getElementsByTagName("foreignObject")[0].firstElementChild!;
    expect(root.getAttribute("lang")).toBe("fa");
    const copy = root.getElementsByTagName("div")[0];
    expect(copy.getAttribute("id")).toBe("card");
    expect(copy.getAttribute("style")).toContain("direction:rtl");
    expect(copy.getAttribute("style")).toContain("color:rgb(31, 41, 55)");
    expect(copy.getAttribute("style")).toMatch(/margin:0;$/);
    expect(copy.getElementsByTagName("input")[0].getAttribute("value")).toBe("تهران");
    expect(copy.getElementsByTagName("textarea")[0].textContent).toBe("شرح تازه");
  });
});

describe("a copied element's style", () => {
  const defaults = new Map([["color", "rgb(0, 0, 0)"], ["display", "inline"], ["opacity", "1"], ["width", "auto"]]);
  it("keeps what differs from an element without the page's styles or from its parent", () => {
    const parent = new Map([["color", "rgb(1, 2, 3)"], ["display", "block"], ["opacity", "1"], ["width", "800px"]]);
    const own = new Map([["color", "rgb(1, 2, 3)"], ["display", "inline"], ["opacity", "1"], ["width", "auto"]]);
    // the colour may be inherited, the display may not: both are kept; the opacity is right either way
    expect(styleText(own, parent, defaults)).toBe("color:rgb(1, 2, 3);display:inline;width:auto;");
  });

  it("of the part itself keeps what differs from an element without the page's styles", () => {
    const own = new Map([["color", "rgb(1, 2, 3)"], ["display", "inline"], ["opacity", "0.5"], ["width", "auto"]]);
    expect(styleText(own, null, defaults)).toBe("color:rgb(1, 2, 3);opacity:0.5;");
  });
});

describe("the embedded fonts", () => {
  it("are the faces the page would choose for each family and weight, a face whose file is missing left out", async () => {
    addStyle(`
      @font-face { font-family: Face; src: url("/f/face-400.woff2") format("woff2"); font-weight: 400; }
      @font-face { font-family: Face; src: url("/f/face-700.woff2") format("woff2"); font-weight: 700; }
      @font-face { font-family: Face; src: url("/f/face-900.woff2") format("woff2"); font-weight: 900; }
      @media screen { @font-face { font-family: "Other Face"; src: url("/f/other.woff2") format("woff2"); font-weight: 100 900; } }`);
    const asked = serveFonts(["face-900.woff2"]);
    const used = new Map([["face", new Set([400, 600, 900])], ["other face", new Set([500])], ["tahoma", new Set([400])]]);
    const css = await embeddedFonts(used);
    // 600: the nearest face (700); 900: its file is missing; Tahoma: the system's
    expect(css.match(/@font-face/g)).toHaveLength(3);
    expect(css).not.toContain("/f/");
    const files = (name: string) => asked.filter((u) => u.endsWith(name)).length;
    expect([files("face-400.woff2"), files("face-700.woff2"), files("face-900.woff2"), files("other.woff2")]).toEqual([1, 1, 1, 1]);
    expect(css).toContain(`url("data:font/woff2;base64,${btoa(`font ${new URL("/f/face-700.woff2", document.baseURI).href}`)}")`);

    // read once: a second image asks only for what was missing
    await embeddedFonts(used);
    expect([files("face-400.woff2"), files("face-700.woff2"), files("face-900.woff2"), files("other.woff2")]).toEqual([1, 1, 2, 1]);
  });
});

describe("the PNG", () => {
  it("is the copy drawn on a white canvas at its scale", async () => {
    document.body.innerHTML = `<div id="card">وام‌ها</div>`;
    const card = sized(document.getElementById("card")!, 100, 50);
    serveFonts();
    const loaded: string[] = [];
    vi.stubGlobal("Image", class {
      onload: (() => void) | null = null;
      onerror: (() => void) | null = null;
      set src(value: string) {
        loaded.push(value);
        queueMicrotask(() => this.onload?.());
      }
    });
    const ctx = { fillStyle: "", fillRect: vi.fn(), drawImage: vi.fn() };
    vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue(ctx as any);
    vi.spyOn(HTMLCanvasElement.prototype, "toBlob").mockImplementation(function (this: HTMLCanvasElement, done: BlobCallback, type?: string) {
      done(new Blob([`${this.width}x${this.height}`], { type }));
    });

    const png = await snapshotPng(card);
    expect(png.type).toBe("image/png");
    expect(await png.text()).toBe("264x164"); // (100 + 2×16) × 2, (50 + 2×16) × 2
    expect(loaded).toHaveLength(1);
    expect(loaded[0].startsWith("data:image/svg+xml;charset=utf-8,")).toBe(true);
    expect(decodeURIComponent(loaded[0])).toContain("وام‌ها");
    expect(ctx.fillStyle).toBe("#ffffff");
    expect(ctx.fillRect).toHaveBeenCalledWith(0, 0, 264, 164);
    expect(ctx.drawImage).toHaveBeenCalledWith(expect.anything(), 0, 0, 264, 164);
  });

  it("that the browser cannot draw is a message, not a broken file", async () => {
    document.body.innerHTML = `<div id="card">وام‌ها</div>`;
    const card = sized(document.getElementById("card")!, 100, 50);
    serveFonts();
    vi.stubGlobal("Image", class {
      onload: (() => void) | null = null;
      onerror: (() => void) | null = null;
      set src(_value: string) {
        queueMicrotask(() => this.onerror?.());
      }
    });
    await expect(snapshotPng(card)).rejects.toThrow(NOT_DRAWN);
  });

  it("of a very large part is drawn smaller than asked, within what a browser can hold", () => {
    expect(fitScale(832, 632, 2)).toBe(2);
    expect(fitScale(1200, 12000, 2)).toBeCloseTo(16000 / 12000); // too tall
    expect(fitScale(9000, 9000, 2)).toBeCloseTo(Math.sqrt(1e8 / 81e6)); // too many pixels
  });
});
