import { beforeAll, describe, expect, it } from "vitest";
import { adminGrants, adminHolders, adminOpenOrder, adminSetAccess, claimFree, hasAccess } from "@/lib/access";
import { framesFrom, getItems } from "@/lib/data";
import { db } from "@/lib/db";
import { deleteRow, saveRow } from "@/lib/entities";
import { libraryOf, libraryWork, readablePart } from "@/lib/library";
import {
  adminCreateMember,
  adminMember,
  adminMembers,
  adminResetPassword,
  adminUpdateMember,
  changeMemberPassword,
  closeMemberSession,
  currentMember,
  hashPassword,
  joinMember,
  memberToken,
  readMemberToken,
  safeNext,
  signInMember,
  verifyPassword,
} from "@/lib/members";
import { adminOrder, memberOrders, placeOrder } from "@/lib/orders";
import { adminParts, deletePart, finishPartUpload, partFile, reorderParts, savePart, startPartUpload } from "@/lib/parts";
import { storage } from "@/lib/storage";
import { vault } from "@/lib/vault";
import { asAdmin, asVisitor, freshDb, jar } from "./helpers/db";

const buyer = { name: "مهمان", phone: "09120000001", email: "", address: "تهران", postal: "", note: "", lang: "fa" as const };

async function digitalItem(title: string, price: number | null, kind = "audio"): Promise<string> {
  asAdmin();
  const r = await saveRow("items", { kind, title_fa: title, title_en: "", price: price == null ? "" : String(price), published: true });
  if (!r.ok) throw new Error(r.error);
  return r.id;
}

beforeAll(async () => {
  await freshDb();
});

describe("passwords and sessions", () => {
  it("keeps only a salted hash and verifies it", async () => {
    const a = await hashPassword("گذرواژۀ من ۱۲۳");
    const b = await hashPassword("گذرواژۀ من ۱۲۳");
    expect(a).not.toBe(b);
    expect(a.startsWith("s1$32768$8$3$")).toBe(true);
    expect(await verifyPassword("گذرواژۀ من ۱۲۳", a)).toBe(true);
    expect(await verifyPassword("گذرواژۀ من ۱۲۴", a)).toBe(false);
    expect(await verifyPassword("x", "not-a-hash")).toBe(false);
  });

  it("signs the session and refuses a changed or expired one", () => {
    const id = "11111111-2222-4333-8444-555555555555";
    const t = memberToken(id, 3);
    expect(readMemberToken(t)).toEqual({ id, epoch: 3 });
    expect(readMemberToken(t.replace(".3.", ".4."))).toBeNull();
    expect(readMemberToken(`${t}x`)).toBeNull();
    expect(readMemberToken(memberToken(id, 3, Date.now() - 61 * 24 * 3600 * 1000))).toBeNull();
    expect(readMemberToken("")).toBeNull();
  });

  it("follows a sign-in only to a page of this site", () => {
    expect(safeNext("/library/x", "/library")).toBe("/library/x");
    expect(safeNext("//evil.example", "/library")).toBe("/library");
    expect(safeNext("https://evil.example", "/library")).toBe("/library");
    expect(safeNext("/admin", "/library")).toBe("/library");
    expect(safeNext(undefined, "/library")).toBe("/library");
  });
});

describe("membership", () => {
  it("joins, signs in and out, and knows the member of the request", async () => {
    asVisitor();
    expect(await currentMember()).toBeNull();
    const bad = await joinMember({ name: "آ", phone: "123", email: "", password: "short", lang: "fa" });
    expect(bad.ok).toBe(false);
    const r = await joinMember({ name: "  خوانندۀ  نخست ", phone: "۰۹۱۲ ۱۱۱ ۲۲۳۳", email: "Reader@Example.org", password: "a-long-password", lang: "fa" });
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.member).toMatchObject({ name: "خوانندۀ نخست", phone: "09121112233", email: "reader@example.org" });
    expect(jar().get("sn_in")).toBe("1");
    expect((await currentMember())?.id).toBe(r.member.id);

    // the same number or e-mail cannot join twice
    expect((await joinMember({ name: "دیگری", phone: "+989121112233", email: "", password: "another-password", lang: "fa" })).ok).toBe(false);
    expect((await joinMember({ name: "دیگری", phone: "09120000009", email: "reader@example.org", password: "another-password", lang: "en" })).ok).toBe(false);

    await closeMemberSession();
    expect(await currentMember()).toBeNull();
    expect((await signInMember("09121112233", "wrong-password", "fa")).ok).toBe(false);
    expect((await signInMember("09129999999", "a-long-password", "fa")).ok).toBe(false);
    expect((await signInMember("reader@example.org", "a-long-password", "en")).ok).toBe(true);
    expect((await currentMember())?.phone).toBe("09121112233");
    const stored = (await (await db()).query<{ pass: string }>("select pass from sinanegar_members where phone = '09121112233'"))[0].pass;
    expect(stored).not.toContain("a-long-password");
  });

  it("ends the other sessions when the password changes", async () => {
    const me = (await currentMember())!;
    const old = jar().get("sn_member")!;
    expect((await changeMemberPassword(me.id, "nope", "brand-new-password", "fa")).ok).toBe(false);
    expect((await changeMemberPassword(me.id, "a-long-password", "brand-new-password", "fa")).ok).toBe(true);
    expect((await currentMember())?.id).toBe(me.id);
    jar().set("sn_member", old);
    expect(await currentMember()).toBeNull();
    expect((await signInMember("09121112233", "brand-new-password", "fa")).ok).toBe(true);
  });

  it("lets the manager make, find, block and rescue an account", async () => {
    asVisitor();
    await expect(adminMembers()).rejects.toThrow("unauthorized");
    asAdmin();
    const made = await adminCreateMember({ name: "عضو تلفنی", phone: "09123334455", email: "" });
    expect(made.ok).toBe(true);
    if (!made.ok) return;
    expect(made.password).toMatch(/^[a-z2-9]{10}$/);
    expect((await adminMembers("تلفنی")).map((m) => m.phone)).toEqual(["09123334455"]);
    expect((await adminMembers("0912333")).length).toBe(1);
    expect((await adminMembers()).length).toBe(2);
    expect((await adminCreateMember({ name: "تکراری", phone: "09123334455", email: "" })).ok).toBe(false);

    asVisitor();
    expect((await signInMember("09123334455", made.password, "fa")).ok).toBe(true);
    asAdmin();
    expect((await adminUpdateMember(made.id, { name: "عضو تلفنی", phone: "09123334455", email: "", note: "تماس گرفت", status: "blocked" })).ok).toBe(true);
    expect(await currentMember()).toBeNull();
    expect((await signInMember("09123334455", made.password, "fa")).ok).toBe(false);
    expect((await adminUpdateMember(made.id, { name: "عضو تلفنی", phone: "09123334455", email: "", note: "", status: "active" })).ok).toBe(true);
    const reset = await adminResetPassword(made.id);
    expect(reset.ok).toBe(true);
    if (!reset.ok) return;
    expect((await signInMember("09123334455", made.password, "fa")).ok).toBe(false);
    expect((await signInMember("09123334455", reset.password, "fa")).ok).toBe(true);
    expect((await adminMember(made.id))?.status).toBe("active");
  });
});

describe("digital works", () => {
  let item = "";
  let free = "";
  let memberId = "";

  it("gives a work its parts: a text, a link and an uploaded file that is checked again", async () => {
    item = await digitalItem("کتاب صوتی آزمایشی", 120000);
    free = await digitalItem("پادکست رایگان", 0, "podcast");
    asAdmin();
    const text = await savePart({ itemId: item, kind: "text", title_fa: "پیش‌گفتار", body_fa: "متن **پیش‌گفتار**.", sample: true });
    expect(text.ok).toBe(true);
    expect((await savePart({ itemId: item, kind: "audio", title_fa: "بی‌پرونده" })).ok).toBe(false);
    expect((await savePart({ itemId: item, kind: "audio", title_fa: "پیوند ناامن", url: "http://example.org/a.mp3" })).ok).toBe(false);
    const link = await savePart({ itemId: item, kind: "audio", title_fa: "فصل دوم", url: "https://files.example.org/ch2.mp3", seconds: 1800 });
    expect(link.ok).toBe(true);

    // an upload: the panel asks for a ticket, the browser PUTs the bytes, the server reads them back
    const ticket = await startPartUpload({ itemId: item, name: "فصل یکم Chapter 1.mp3", size: 2048 });
    expect(ticket.ok).toBe(true);
    if (!ticket.ok) return;
    expect(ticket.url).toBe(`/api/admin/vault/${ticket.key}`);
    expect(ticket.key).toMatch(/^p\/[0-9a-f-]{36}\/Chapter-1\.mp3$/);
    const mp3 = Buffer.concat([Buffer.from("ID3\u0004\u0000\u0000\u0000\u0000\u0000\u0000"), Buffer.alloc(2038, 7)]);
    await storage.put(ticket.key, mp3, ticket.mime);
    const done = await finishPartUpload({ itemId: item, key: ticket.key, title_fa: "فصل یکم", seconds: 95 });
    expect(done.ok).toBe(true);
    expect((await finishPartUpload({ itemId: item, key: ticket.key })).ok).toBe(false);

    // a page that calls itself an MP3 is refused and thrown away
    const fake = await startPartUpload({ itemId: item, name: "fake.mp3", size: 20 });
    if (!fake.ok) throw new Error(fake.error);
    await storage.put(fake.key, Buffer.from("<html>not audio</html>"), fake.mime);
    expect((await finishPartUpload({ itemId: item, key: fake.key })).ok).toBe(false);
    expect(await storage.get(fake.key)).toBeNull();
    expect((await startPartUpload({ itemId: item, name: "big.mp3", size: 5_000_000 })).ok).toBe(false);
    expect((await startPartUpload({ itemId: item, name: "run.exe", size: 10 })).ok).toBe(false);

    const parts = await adminParts(item);
    expect(parts.map((p) => [p.title.fa, p.kind, p.source])).toEqual([
      ["پیش‌گفتار", "text", "text"],
      ["فصل دوم", "audio", "url"],
      ["فصل یکم", "audio", "upload"],
    ]);
    expect((await reorderParts(item, [parts[0].id, parts[2].id, parts[1].id])).ok).toBe(true);
    expect((await adminParts(item)).map((p) => p.title.fa)).toEqual(["پیش‌گفتار", "فصل یکم", "فصل دوم"]);

    // the shop page gets the outline only — never a link or a storage key
    const shown = (await getItems()).find((i) => i.id === item)!;
    expect(shown.parts.map((p) => [p.title.fa, p.sample, p.seconds, p.ext])).toEqual([
      ["پیش‌گفتار", true, 0, ""],
      ["فصل یکم", false, 95, "mp3"],
      ["فصل دوم", false, 1800, "mp3"],
    ]);
    expect(JSON.stringify(shown)).not.toContain("files.example.org");
    expect(JSON.stringify(shown)).not.toContain(ticket.key);
    const file = await partFile(parts[2].id);
    expect(file).toMatchObject({ source: "upload", key: ticket.key, size: 2048, mime: "audio/mpeg" });
    const piece = await vault.read(ticket.key, { start: 0, end: 2 });
    expect(Buffer.isBuffer(piece?.body) && piece.body.toString("latin1")).toBe("ID3");
  });

  it("takes a digital order only from a member, one copy each", async () => {
    asVisitor();
    const guest = await placeOrder({ ...buyer, lines: [{ id: item, qty: 1 }] });
    expect(guest.ok).toBe(false);
    const me = await signInMember("09121112233", "brand-new-password", "fa");
    if (!me.ok) throw new Error(me.error);
    memberId = me.member.id;
    const order = await placeOrder({ ...buyer, name: me.member.name, phone: me.member.phone, lines: [{ id: item, qty: 5 }], memberId });
    expect(order.ok).toBe(true);
    if (!order.ok) return;
    expect(order.order.memberId).toBe(memberId);
    expect(order.order.lines).toMatchObject([{ kind: "audio", qty: 1, price: 120000 }]);
    expect(order.order.total).toBe(120000);
    expect((await memberOrders(memberId)).map((o) => o.code)).toEqual([order.code]);

    // nothing is open before the manager says so
    expect(await hasAccess(memberId, item)).toBe(false);
    expect(await libraryOf(memberId)).toEqual([]);
    expect(await libraryWork(memberId, "ktab-soty-azmayshy")).toBeNull();

    asVisitor();
    await expect(adminOpenOrder(order.order.id)).rejects.toThrow("unauthorized");
    asAdmin();
    const opened = await adminOpenOrder(order.order.id);
    expect(opened).toMatchObject({ ok: true, opened: 1 });
    expect(await adminOpenOrder(order.order.id)).toMatchObject({ ok: true, opened: 0 });
    expect(await hasAccess(memberId, item)).toBe(true);
    expect((await adminGrants(memberId)).map((g) => [g.itemId, g.source, g.orderId])).toEqual([[item, "order", order.order.id]]);
    expect((await adminHolders(item)).map((h) => h.phone)).toEqual(["09121112233"]);
    expect((await adminOrder(order.order.id))?.memberId).toBe(memberId);

    // what is already in the library cannot be ordered again
    const again = await placeOrder({ ...buyer, lines: [{ id: item, qty: 1 }], memberId });
    expect(again.ok).toBe(false);
  });

  it("shows the member's library and keeps the rest closed", async () => {
    const shelf = await libraryOf(memberId);
    expect(shelf.map((s) => [s.title.fa, s.parts.length, s.fresh])).toEqual([["کتاب صوتی آزمایشی", 3, true]]);
    const slug = shelf[0].slug;
    expect((await libraryWork(memberId, slug))?.id).toBe(item);

    const textPart = shelf[0].parts[0].id;
    expect((await readablePart(textPart, null))?.body.fa).toContain("پیش‌گفتار");
    asAdmin();
    const closed = await savePart({ id: textPart, itemId: item, kind: "text", title_fa: "پیش‌گفتار", body_fa: "متن پیش‌گفتار.", sample: false });
    expect(closed.ok).toBe(true);
    expect(await readablePart(textPart, null)).toBeNull();
    expect((await readablePart(textPart, memberId))?.body.fa).toBe("متن پیش‌گفتار.");

    // a free work is taken by the member; a priced one is not
    expect((await claimFree(memberId, item, "fa")).ok).toBe(false);
    expect((await claimFree(memberId, free, "fa")).ok).toBe(true);
    expect((await libraryOf(memberId)).length).toBe(2);

    // the manager opens and closes by hand
    const other = (await adminMembers("تلفنی"))[0];
    expect((await adminSetAccess(other.id, item, true)).ok).toBe(true);
    expect((await adminHolders(item)).length).toBe(2);
    expect((await adminSetAccess(other.id, item, false)).ok).toBe(true);
    expect(await hasAccess(other.id, item)).toBe(false);
    const book = await saveRow("items", { kind: "book", title_fa: "کتاب چاپی", published: true });
    if (!book.ok) throw new Error(book.error);
    expect((await adminSetAccess(other.id, book.id, true)).ok).toBe(false);
  });

  it("removes the stored file with its part and with its work", async () => {
    asAdmin();
    const parts = await adminParts(item);
    const stored = parts.find((p) => p.source === "upload")!;
    const key = (await partFile(stored.id))!.key;
    expect(await storage.get(key)).not.toBeNull();
    expect((await deletePart(parts.find((p) => p.source === "url")!.id)).ok).toBe(true);
    // a work on a member's shelf is not deleted (unpublishing is the way out of the shop); closed for them, it is
    const refused = await deleteRow("items", item);
    expect(!refused.ok && refused.error).toContain("۱ عضو باز است");
    expect(await storage.get(key)).not.toBeNull();
    expect((await adminSetAccess(memberId, item, false)).ok).toBe(true);
    expect((await deleteRow("items", item)).ok).toBe(true);
    expect(await storage.get(key)).toBeNull();
    expect(await adminParts(item)).toEqual([]);
    expect((await libraryOf(memberId)).map((s) => s.title.fa)).toEqual(["پادکست رایگان"]);
  });
});

describe("the photographs of the site", () => {
  it("lets every frame be replaced, re-captioned or taken out of the album", () => {
    const media = new Map([["11111111-2222-4333-8444-555555555555", { id: "11111111-2222-4333-8444-555555555555", kind: "image" as const, mime: "image/webp", name: "new.webp", w: 1280, h: 800, widths: [640, 1280], blur: null, size: 1 }]]);
    const frames = framesFrom(
      [
        { seed: "p04", fa: "زیرنویس تازه", en: "A new caption" },
        { seed: "p05", media: "11111111-2222-4333-8444-555555555555", fa: "تصویر تازه", en: "" },
        { seed: "p06", fa: "پنهان از آلبوم", en: "", hidden: true },
        { media: "11111111-2222-4333-8444-555555555555", fa: "قاب افزوده", en: "An added frame" },
        { media: "99999999-2222-4333-8444-555555555555", fa: "تصویری که دیگر نیست", en: "" },
      ],
      media,
    );
    expect(frames.album.map((f) => f.caption.fa)).toEqual(["زیرنویس تازه", "تصویر تازه", "قاب افزوده"]);
    expect(frames.story.p04.caption.en).toBe("A new caption");
    expect(frames.story.p04.pic.src).toBe("/photos/p04-1280.webp");
    expect(frames.story.p05.pic.src).toBe("/media/i/11111111-2222-4333-8444-555555555555/1280.webp");
    // a frame hidden from the album still stands on its page of the book, with its new caption
    expect(frames.story.p06.caption.fa).toBe("پنهان از آلبوم");
    // a built-in picture the list does not mention keeps its own caption
    expect(frames.story.p11.pic.src).toBe("/photos/p11-1280.webp");
  });
});

describe("the stock and the kind of an item the manager edits", () => {
  it("keeps the stock orders took while the form was open, unless the count itself was changed", async () => {
    asAdmin();
    const r = await saveRow("items", { kind: "book", title_fa: "کتاب فرم کهنه", title_en: "", price: "1000", stock: "5", published: true });
    if (!r.ok) throw new Error(r.error);
    asVisitor();
    expect((await placeOrder({ ...buyer, lines: [{ id: r.id, qty: 2 }] })).ok).toBe(true);
    asAdmin();
    const stock = async () => Number((await (await db()).query<{ stock: number }>("select stock from sinanegar_items where id = $1", [r.id]))[0].stock);
    // the form opened with 5 saves a new price
    expect((await saveRow("items", { id: r.id, kind: "book", title_fa: "کتاب فرم کهنه", title_en: "", price: "1200", stock: "5", stock__was: "5", published: true })).ok).toBe(true);
    expect(await stock()).toBe(3);
    // a count typed by the manager is written as typed
    expect((await saveRow("items", { id: r.id, kind: "book", title_fa: "کتاب فرم کهنه", title_en: "", price: "1200", stock: "9", stock__was: "3", published: true })).ok).toBe(true);
    expect(await stock()).toBe(9);
  });

  it("does not turn a digital work that members hold into a book", async () => {
    const id = await digitalItem("صوتی نگه‌داشته", 0);
    asAdmin();
    const m = await adminCreateMember({ name: "دارندۀ اثر", phone: "09129990303", email: "" });
    if (!m.ok) throw new Error(m.error);
    const memberId = m.id;
    expect((await adminSetAccess(memberId, id, true)).ok).toBe(true);
    const r = await saveRow("items", { id, kind: "book", title_fa: "صوتی نگه‌داشته", title_en: "", price: "0", published: true });
    expect(r).toMatchObject({ ok: false, field: "kind" });
    expect((await adminSetAccess(memberId, id, false)).ok).toBe(true);
    expect((await saveRow("items", { id, kind: "book", title_fa: "صوتی نگه‌داشته", title_en: "", price: "0", published: true })).ok).toBe(true);
  });
});
