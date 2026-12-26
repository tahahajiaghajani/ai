import { beforeAll, describe, expect, it } from "vitest";
import { db } from "@/lib/db";
import { saveRow } from "@/lib/entities";
import { fileAllowed, mediaByIds, saveFile, saveImage, sweepMedia } from "@/lib/media";
import { ATTACH_PER_DAY, submitRequest } from "@/lib/requests";
import { writeSetting } from "@/lib/settings";
import { storage } from "@/lib/storage";
import { asAdmin, asVisitor, freshDb } from "./helpers/db";

const JPEG = Buffer.concat([Buffer.from([0xff, 0xd8, 0xff, 0xe0]), Buffer.alloc(64, 7)]);
const picture = (name = "p.jpg") => saveImage({ name, w: 640, h: 900, blur: "", variants: [{ width: 640, bytes: JPEG }] });
const b = (s: string) => Buffer.from(s, "latin1");
const PAGE = b("<!DOCTYPE html><script>alert(1)</script>");

beforeAll(async () => {
  await freshDb();
});

describe("an upload is what it says it is", () => {
  it("checks every accepted extension by its first bytes", () => {
    const good: [string, Buffer][] = [
      ["a.pdf", b("%PDF-1.7 x")],
      ["a.jpg", Buffer.from([0xff, 0xd8, 0xff, 0xdb, 1])],
      ["a.png", b("\x89PNG\r\n\x1a\n....")],
      ["a.zip", b("PK\x03\x04....")],
      ["a.docx", b("PK\x03\x04....")],
      ["a.odt", b("PK\x03\x04....")],
      ["a.doc", Buffer.from("d0cf11e0a1b11ae100", "hex")],
      ["a.rtf", b("{\\rtf1\\ansi x}")],
      ["a.txt", Buffer.from("متن ساده‌ای برای ویرایش.", "utf8")],
    ];
    for (const [name, bytes] of good) expect([name, fileAllowed("private", name, bytes)]).toEqual([name, true]);
    expect(fileAllowed("file", "a.mp3", b("ID3\x04....."))).toBe(true);
    expect(fileAllowed("file", "a.mp3", Buffer.from([0xff, 0xfb, 0x90, 0x00]))).toBe(true);
    expect(fileAllowed("file", "a.epub", b("PK\x03\x04mimetype"))).toBe(true);
    for (const name of ["a.pdf", "a.jpg", "a.png", "a.zip", "a.docx", "a.doc", "a.rtf", "a.txt"]) expect([name, fileAllowed("private", name, PAGE)]).toEqual([name, false]);
    for (const name of ["a.mp3", "a.epub", "a.zip"]) expect([name, fileAllowed("file", name, PAGE)]).toEqual([name, false]);
    expect(fileAllowed("private", "a.txt", Buffer.from([0x4d, 0x5a, 0x00, 0x01]))).toBe(false);
  });
});

describe("the daily sweep of uploads nothing refers to", () => {
  it("removes only what is older than a day and used by no row, request or setting", async () => {
    asAdmin();
    const d = await db();
    const cover = await picture("cover.jpg");
    const abandoned = await picture("abandoned.jpg");
    const fresh = await picture("fresh.jpg");
    const inSetting = await picture("frame.jpg");
    const inBody = await picture("inline.jpg");
    const article = await saveFile("file", "article.pdf", b("%PDF-1.4 article"));
    const stray = await saveFile("file", "stray.mp3", b("ID3 stray"));
    const r = await saveRow("posts", { title_fa: "رویداد با تصویر", title_en: "", cover: cover.id, body_fa: `<p><img src="/media/i/${inBody.id}/640.jpg"></p>`, published: true });
    expect(r.ok).toBe(true);
    const w = await saveRow("works", { type: "article", title_fa: "مقالۀ پرونده‌دار", title_en: "", file: article.id, published: true });
    expect(w.ok).toBe(true);
    await writeSetting("photos", { list: [{ seed: "p04", media: inSetting.id, fa: "قاب", en: "" }] });
    asVisitor();
    const req = await submitRequest({ kind: "edit", name: "نویسنده", phone: "09129990404", email: "", org: "", subject: "", message: "دست‌نوشته پیوست است.", link: "", lang: "fa", file: { name: "m.pdf", bytes: b("%PDF-1.4 m") } });
    if (!req.ok) throw new Error(req.error);
    const attachment = req.request.file!;

    // everything but `fresh` was uploaded two days ago
    await d.query("update sinanegar_media set created_at = now() - interval '2 days' where id <> $1", [fresh.id]);
    asAdmin();
    expect(await sweepMedia()).toBe(2);
    const left = await mediaByIds([cover.id, abandoned.id, fresh.id, inSetting.id, inBody.id, article.id, stray.id, attachment]);
    expect([...left.keys()].sort()).toEqual([cover.id, fresh.id, inSetting.id, inBody.id, article.id, attachment].sort());
    expect(await storage.get(`i/${abandoned.id}/640.jpg`)).toBeNull();
    expect(await storage.get(`i/${cover.id}/640.jpg`)).not.toBeNull();
    // a second run finds nothing more
    expect(await sweepMedia()).toBe(0);
    await writeSetting("photos", null);
  });
});

describe("attachments of the whole site in one day", () => {
  it("are refused past the daily ceiling, with a sentence at the file field", async () => {
    asVisitor();
    const d = await db();
    await d.query("insert into sinanegar_media (kind, mime, name, size) select 'private', 'application/pdf', 'x.pdf', 1 from generate_series(1, $1::int)", [ATTACH_PER_DAY.files]);
    const r = await submitRequest({ kind: "edit", name: "نویسنده", phone: "09129990405", email: "", org: "", subject: "", message: "دست‌نوشته پیوست است.", link: "", lang: "fa", file: { name: "m.pdf", bytes: b("%PDF-1.4 m") } });
    expect(r).toMatchObject({ ok: false, field: "file" });
    // without a file the request still goes through
    const plain = await submitRequest({ kind: "edit", name: "نویسنده", phone: "09129990405", email: "", org: "", subject: "", message: "پیوند دست‌نوشته در بخش پیوند است.", link: "", lang: "fa" });
    expect(plain.ok).toBe(true);
    await d.query("delete from sinanegar_media where name = 'x.pdf'");
  });
});
