// The files attached to a record or a comment: pasted screenshots named for people, sizes in Persian, pictures, the
// limit of one request. Run: npx vitest run src/modules/forms/collab/files.test.ts
import { describe, expect, it } from "vitest";
import { filesPastedInText, fileSize, isPicture, MAX_FILES, pastedFiles, tooMany } from "./files";

// 1405/09/14 10:23 in Tehran (+03:30)
const now = new Date("2026-12-05T06:53:00Z");

describe("pasted files", () => {
  it("names a screenshot for the moment it was pasted, with no character a file name may not hold", () => {
    const shot = new File([new Uint8Array([1, 2, 3])], "image.png", { type: "image/png", lastModified: 5 });
    const [named] = pastedFiles([shot], now);
    expect(named.name).toBe("تصویر ۱۴۰۵-۰۹-۱۴ ۱۰-۲۳.png");
    expect(named.type).toBe("image/png");
    expect(named.size).toBe(3);
    expect(named.name).not.toMatch(/[/:]/);
  });

  it("numbers the screenshots of one paste and gives an unnamed one the extension of its type", () => {
    const list = pastedFiles([
      new File(["a"], "image.png", { type: "image/png" }),
      new File(["b"], "", { type: "image/jpeg" }),
    ], now);
    expect(list.map((f) => f.name)).toEqual(["تصویر ۱۴۰۵-۰۹-۱۴ ۱۰-۲۳ (۱).png", "تصویر ۱۴۰۵-۰۹-۱۴ ۱۰-۲۳ (۲).jpg"]);
  });

  it("keeps the names of files copied in the file manager, pictures among them", () => {
    const doc = new File(["x"], "گزارش فصل.pdf", { type: "application/pdf" });
    const photo = new File(["y"], "scan-01.jpg", { type: "image/jpeg" });
    const list = pastedFiles([doc, photo], now);
    expect(list[0]).toBe(doc);
    expect(list[1]).toBe(photo);
  });

  it("finds nothing in a paste of text", () => {
    expect(pastedFiles([], now)).toEqual([]);
    expect(pastedFiles(undefined, now)).toEqual([]);
    expect(pastedFiles(null, now)).toEqual([]);
  });
});

describe("a paste into a text box", () => {
  const bitmap = () => new File([new Uint8Array([1, 2])], "image.png", { type: "image/png" });
  const clip = (files: File[], data: Record<string, string>) => ({ files, getData: (type: string) => data[type] ?? "" });

  it("leaves out the picture Excel or Word copy along with text: the text is pasted", () => {
    expect(filesPastedInText(clip([bitmap()], { "text/plain": "مبلغ\tسررسید\n۱۲۰\t۱۴۰۵/۱۰/۰۱", "text/html": "<table></table>" }), now)).toEqual([]);
    expect(filesPastedInText(clip([new File(["b"], "", { type: "image/bmp" })], { "text/plain": "پیش‌نویس نامه" }), now)).toEqual([]);
  });

  it("attaches a screenshot or a picture copied from a page, which carry no text worth pasting", () => {
    expect(filesPastedInText(clip([bitmap()], {}), now).map((f) => f.name)).toEqual(["تصویر ۱۴۰۵-۰۹-۱۴ ۱۰-۲۳.png"]);
    expect(filesPastedInText(clip([bitmap()], { "text/html": "<img src=\"https://intranet/chart.png\">" }), now).map((f) => f.name))
      .toEqual(["تصویر ۱۴۰۵-۰۹-۱۴ ۱۰-۲۳.png"]);
    expect(filesPastedInText(clip([bitmap()], { "text/plain": " \r\n" }), now)).toHaveLength(1);
  });

  it("attaches files copied in the file manager, even with their names as text, and only them", () => {
    const doc = new File(["x"], "قرارداد.pdf", { type: "application/pdf" });
    const photo = new File(["y"], "scan-01.jpg", { type: "image/jpeg" });
    const list = filesPastedInText(clip([doc, bitmap(), photo], { "text/plain": "قرارداد.pdf\nscan-01.jpg" }), now);
    expect(list).toHaveLength(2);
    expect(list[0]).toBe(doc);
    expect(list[1]).toBe(photo);
  });

  it("reads a clipboard that does not say its text as one without text", () => {
    expect(filesPastedInText({ files: [bitmap()] }, now)).toHaveLength(1);
    const throws = { files: [bitmap()], getData: () => { throw new Error("not allowed"); } };
    expect(filesPastedInText(throws, now)).toHaveLength(1);
    expect(filesPastedInText(clip([], { "text/plain": "فقط متن" }), now)).toEqual([]);
    expect(filesPastedInText(null, now)).toEqual([]);
  });
});

describe("file details", () => {
  it("says a size in Persian", () => {
    expect(fileSize(512)).toBe("۵۱۲ بایت");
    expect(fileSize(12 * 1024 - 100)).toBe("۱۲ کیلوبایت");
    expect(fileSize(1.4 * 1024 * 1024)).toBe("۱٫۴ مگابایت");
    expect(fileSize(2 * 1024 * 1024)).toBe("۲ مگابایت");
    expect(fileSize(undefined)).toBe("");
    expect(fileSize(Number.NaN)).toBe("");
  });

  it("shows as pictures only the types the server serves inline", () => {
    expect(["image/png", "image/jpeg", "image/gif", "image/webp", "image/bmp"].every(isPicture)).toBe(true);
    // an SVG may hold scripts: served as a download, never shown in the page
    expect(isPicture("image/svg+xml")).toBe(false);
    expect(isPicture("application/pdf")).toBe(false);
    expect(isPicture(undefined)).toBe(false);
  });

  it("refuses more than twenty files at once, counting those already chosen", () => {
    expect(MAX_FILES).toBe(20);
    expect(tooMany(0, 20)).toBeUndefined();
    expect(tooMany(18, 2)).toBeUndefined();
    expect(tooMany(18, 3)).toBe("در هر بار حداکثر ۲۰ فایل پیوست می‌شود.");
  });
});
