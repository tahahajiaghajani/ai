import { beforeAll, describe, expect, it } from "vitest";
import { getItem, getItems, getPost, getPosts, getWork, getWorks } from "@/lib/data";
import { db } from "@/lib/db";
import { deleteRow, getRow, listRows, saveRow, setFlag } from "@/lib/entities";
import { saveFile, saveImage } from "@/lib/media";
import { ENTITIES, fieldsOf } from "@/lib/schema";
import { storage } from "@/lib/storage";
import { asAdmin, asVisitor, freshDb } from "./helpers/db";

const JPEG = Buffer.concat([Buffer.from([0xff, 0xd8, 0xff, 0xe0]), Buffer.alloc(64, 7)]);
const picture = (name = "cover.jpg") => saveImage({ name, w: 640, h: 900, blur: "", variants: [{ width: 640, bytes: JPEG }] });

beforeAll(async () => {
  await freshDb();
});

describe("the three managed collections", () => {
  it("are closed to everyone but the manager", async () => {
    asVisitor();
    const id = "11111111-2222-4333-8444-555555555555";
    await expect(listRows("items")).rejects.toThrow("unauthorized");
    await expect(getRow("items", id)).rejects.toThrow("unauthorized");
    await expect(saveRow("items", { kind: "book", title_fa: "نفوذ" })).rejects.toThrow("unauthorized");
    await expect(setFlag("items", id, "published", true)).rejects.toThrow("unauthorized");
    await expect(deleteRow("items", id)).rejects.toThrow("unauthorized");
  });

  it("start with the publisher's own services in the shop, unpriced", async () => {
    const services = (await getItems()).filter((i) => i.kind === "service");
    expect(services.length).toBeGreaterThan(3);
    expect(services.every((s) => s.price === null && s.title.fa && s.title.en)).toBe(true);
  });

  it("check a form the way the panel describes it", async () => {
    asAdmin();
    expect(await saveRow("items", { kind: "book", title_fa: "   " })).toMatchObject({ ok: false, field: "title_fa" });
    expect(await saveRow("items", { kind: "poster", title_fa: "کتاب" })).toMatchObject({ ok: false, field: "kind" });
    expect(await saveRow("items", { kind: "book", title_fa: "کتاب", price: "ارزان" })).toMatchObject({ ok: false, field: "price" });
    expect(await saveRow("items", { kind: "book", title_fa: "کتاب", price: "-5" })).toMatchObject({ ok: false, field: "price" });
    expect(await saveRow("works", { type: "book", title_fa: "اثر", link: "javascript:alert(1)" })).toMatchObject({ ok: false, field: "link" });
    expect(await saveRow("works", { type: "book", title_fa: "اثر", link: "//evil.example/x" })).toMatchObject({ ok: false, field: "link" });
    expect(await saveRow("items", { id: "11111111-2222-4333-8444-555555555555", kind: "book", title_fa: "کتاب" })).toMatchObject({ ok: false });
  });

  it("store a book with its price, colophon and pictures, and show it once it is published", async () => {
    asAdmin();
    const cover = await picture();
    const extra = await picture("inside.jpg");
    const pdf = await saveFile("file", "sample.pdf", Buffer.from("%PDF-1.4 sample"));
    const r = await saveRow("items", {
      kind: "book",
      title_fa: "  باغ‌های   خاموش ",
      title_en: "The Silent Gardens",
      byline_fa: "نویسندۀ نمونه",
      price: "۱۸۵٬۰۰۰",
      old_price: "210,000",
      stock: "12",
      sort: "",
      summary_fa: "چند سطر\r\nدربارۀ کتاب",
      specs: { author: "نویسندۀ نمونه", pages: "۲۴۰", isbn: "978-600-00-0000-0", colour: "red" },
      cover: cover.id,
      // a file is not a picture, an unknown id is nothing, and a picture is listed once
      gallery: [extra.id, pdf.id, "11111111-2222-4333-8444-555555555555", extra.id],
      published: "on",
      featured: false,
    });
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.slug).toBe("the-silent-gardens");

    const row = (await getRow("items", r.id))!.row;
    expect(row).toMatchObject({ title_fa: "باغ‌های   خاموش", price: 185000, old_price: 210000, stock: 12, sort: 0, summary_fa: "چند سطر\nدربارۀ کتاب", published: true, featured: false });
    expect(row.specs).toEqual({ author: "نویسندۀ نمونه", pages: "۲۴۰", isbn: "978-600-00-0000-0" });
    expect(row.gallery).toEqual([extra.id]);

    const shown = await getItem("the-silent-gardens");
    expect(shown).toMatchObject({ kind: "book", price: 185000, oldPrice: 210000, available: true, featured: false });
    expect(shown?.cover?.src).toContain(cover.id);
    expect(shown?.gallery).toHaveLength(1);

    expect((await setFlag("items", r.id, "published", false)).ok).toBe(true);
    expect(await getItem("the-silent-gardens")).toBeNull();
    expect((await listRows("items")).rows.some((x) => x.id === r.id)).toBe(true);
  });

  it("give every page an address of its own", async () => {
    asAdmin();
    const a = await saveRow("works", { type: "book", title_fa: "شب‌های روشن", published: true });
    const b = await saveRow("works", { type: "article", title_fa: "شب‌های روشن", published: true });
    const c = await saveRow("works", { type: "book", title_fa: "اثر سوم", slug: "My Own  Address!", published: true });
    const d = await saveRow("works", { type: "book", title_fa: "؟؟؟", published: true });
    if (!a.ok || !b.ok || !c.ok || !d.ok) throw new Error("not saved");
    expect(a.slug).toBe("shb-hai-rvshn");
    expect(b.slug).toBe("shb-hai-rvshn-2");
    expect(c.slug).toBe("my-own-address");
    expect(d.slug).toMatch(/^[a-z2-9]{8}$/);
    // saving a row again keeps its own address
    const again = await saveRow("works", { id: a.id, type: "book", title_fa: "شب‌های روشن", slug: a.slug, published: true });
    expect(again.ok && again.slug).toBe("shb-hai-rvshn");
    expect((await getWork("shb-hai-rvshn-2"))?.type).toBe("article");
  });

  it("keep a work's file and link, and drop a replaced picture from the store", async () => {
    asAdmin();
    const first = await picture("first.jpg");
    const pdf = await saveFile("file", "مقاله نمونه.pdf", Buffer.from("%PDF-1.4 article"));
    const r = await saveRow("works", { type: "article", title_fa: "مقالۀ نمونه", title_en: "A Sample Article", cover: first.id, file: pdf.id, link: "/shop/the-silent-gardens", published: true });
    if (!r.ok) throw new Error(r.error);
    const shown = await getWork("a-sample-article");
    expect(shown?.file).toMatchObject({ id: pdf.id, size: 16, url: `/media/f/${pdf.id}/file.pdf` });
    expect(shown?.link).toBe("/shop/the-silent-gardens");
    expect(await storage.get(`i/${first.id}/640.jpg`)).not.toBeNull();

    const second = await picture("second.jpg");
    // a picture in the place of the file is not attached; the old cover goes when a new one takes its place
    const next = await saveRow("works", { id: r.id, type: "article", title_fa: "مقالۀ نمونه", title_en: "A Sample Article", slug: "a-sample-article", cover: second.id, file: second.id, link: "https://example.org/a", published: true });
    expect(next.ok).toBe(true);
    const after = await getWork("a-sample-article");
    expect(after?.file).toBeNull();
    expect(after?.cover?.src).toContain(second.id);
    expect(await storage.get(`i/${first.id}/640.jpg`)).toBeNull();
    expect(await storage.get(`f/${pdf.id}/${pdf.name}`)).toBeNull();

    expect((await deleteRow("works", r.id)).ok).toBe(true);
    expect(await getWork("a-sample-article")).toBeNull();
    expect(await storage.get(`i/${second.id}/640.jpg`)).toBeNull();
    const d = await db();
    expect(await d.query("select 1 from sinanegar_media where id = any($1::uuid[])", [[first.id, second.id, pdf.id]])).toHaveLength(0);
  });

  it("date an event when it is first published and keep the pinned one on top", async () => {
    asAdmin();
    const draft = await saveRow("posts", { title_fa: "رونمایی کتاب", event_date: "2026-11-20", place_fa: "تهران", tags: "رونمایی، کتاب , رونمایی", published: false });
    const live = await saveRow("posts", { title_fa: "نشست نقد", title_en: "A Review Session", published: true });
    if (!draft.ok || !live.ok) throw new Error("not saved");
    expect(await getPost(draft.slug)).toBeNull();
    const row = (await getRow("posts", draft.id))!.row;
    expect(row.published_at).toBe("");
    expect(row.event_date).toBe("2026-11-20");
    expect(row.tags).toEqual(["رونمایی", "کتاب"]);

    expect((await setFlag("posts", draft.id, "published", true)).ok).toBe(true);
    const first = String((await getRow("posts", draft.id))!.row.published_at);
    expect(first).not.toBe("");
    // hiding and showing it again does not change the day it came out
    await setFlag("posts", draft.id, "published", false);
    await setFlag("posts", draft.id, "published", true);
    expect(String((await getRow("posts", draft.id))!.row.published_at)).toBe(first);

    expect((await getPosts()).map((p) => p.slug)).toEqual([draft.slug, "a-review-session"]);
    await setFlag("posts", live.id, "pinned", true);
    expect((await getPosts()).map((p) => p.slug)).toEqual(["a-review-session", draft.slug]);
    expect((await getPost(draft.slug))?.date).toBe("2026-11-20");

    // a switch writes only a yes/no column of that collection
    expect((await setFlag("posts", live.id, "title_fa", true)).ok).toBe(false);
    expect((await setFlag("posts", live.id, "featured", true)).ok).toBe(false);
    expect((await setFlag("posts", "nope", "pinned", true)).ok).toBe(false);
  });

  it("describe every column the forms write", async () => {
    const d = await db();
    for (const e of Object.values(ENTITIES)) {
      const cols = new Set((await d.query<{ column_name: string }>("select column_name from information_schema.columns where table_name = $1", [e.table])).map((r) => r.column_name));
      for (const f of fieldsOf(e)) expect(cols.has(f.name), `${e.table}.${f.name}`).toBe(true);
    }
    expect((await getWorks()).length).toBeGreaterThan(0);
  });
});
