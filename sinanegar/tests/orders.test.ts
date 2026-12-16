import { beforeAll, describe, expect, it } from "vitest";
import { db } from "@/lib/db";
import { saveRow } from "@/lib/entities";
import { adminOrder, adminOrders, orderMessage, placeOrder, setOrderNote, setOrderStatus, traceOrder } from "@/lib/orders";
import { asAdmin, asVisitor, freshDb } from "./helpers/db";

const buyer = { name: "خریدار نمونه", phone: "09121112233", email: "", address: "تهران، خیابان نمونه", postal: "1234567890", note: "پس از ساعت پنج", lang: "fa" as const };

/** a shop item made the way the panel makes it; the request is a visitor's again afterwards */
async function item(fields: Record<string, unknown>): Promise<string> {
  asAdmin();
  const r = await saveRow("items", { kind: "book", title_en: "", published: true, ...fields });
  asVisitor();
  if (!r.ok) throw new Error(r.error);
  return r.id;
}

async function stockOf(id: string): Promise<number | null> {
  const d = await db();
  const rows = await d.query<{ stock: number | null }>("select stock from sinanegar_items where id = $1", [id]);
  return rows[0].stock == null ? null : Number(rows[0].stock);
}

beforeAll(async () => {
  await freshDb();
});

describe("registering an order", () => {
  it("reads the prices from the shop, counts the stock and gives the order a code", async () => {
    const counted = await item({ title_fa: "کتاب شمرده", price: "۱۲۰٬۰۰۰", stock: "۳" });
    const open = await item({ title_fa: "کتاب بی‌شمارش", price: "50000" });
    const service = await item({ kind: "service", title_fa: "ویرایش", price: "", stock: "9" });
    expect(await stockOf(service)).toBeNull(); // only printed books are counted

    const r = await placeOrder({
      ...buyer,
      lines: [
        { id: counted, qty: 1 },
        { id: counted, qty: 1 }, // the same book twice is one line of two
        { id: open, qty: 1, price: 1 } as never, // a price sent by the browser is not read
        { id: service, qty: 1 },
        { id: "not-an-id", qty: 5 },
        { id: open, qty: 0 },
      ],
    });
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.code).toMatch(/^SN-[2-9A-HJ-NP-Z]{6}$/);
    expect(r.order.status).toBe("new");
    expect(r.order.total).toBe(290000);
    expect(r.order.quoted).toBe(1);
    expect(r.order.memberId).toBeNull();
    expect(r.order.lines.find((l) => l.id === counted)).toMatchObject({ qty: 2, price: 120000, kind: "book" });
    expect(r.order.lines.find((l) => l.id === service)).toMatchObject({ qty: 1, price: null, kind: "service" });
    expect(await stockOf(counted)).toBe(1);
    expect(await stockOf(open)).toBeNull();
  });

  it("refuses an empty basket, a missing book and more copies than there are — and takes nothing then", async () => {
    const last = await item({ title_fa: "واپسین نسخه", title_en: "The Last Copy", price: "70000", stock: "1" });
    const other = await item({ title_fa: "کتاب دیگر", price: "10000", stock: "5" });
    const hidden = await item({ title_fa: "کتاب پنهان", price: "10000", published: false });

    const empty = await placeOrder({ ...buyer, lines: [{ id: "x", qty: 1 }] });
    expect(empty).toMatchObject({ ok: false, error: "سبد شما خالی است." });
    expect(await placeOrder({ ...buyer, lang: "en", lines: [] })).toMatchObject({ ok: false, error: "Your basket is empty." });

    const gone = await placeOrder({ ...buyer, lines: [{ id: other, qty: 1 }, { id: hidden, qty: 1 }] });
    expect(gone.ok).toBe(false);
    expect(!gone.ok && gone.error).toContain("دیگر در فروشگاه نیست");

    const many = await placeOrder({ ...buyer, lines: [{ id: other, qty: 2 }, { id: last, qty: 2 }] });
    expect(!many.ok && many.error).toBe("از «واپسین نسخه» تنها ۱ نسخه مانده است.");
    const manyEn = await placeOrder({ ...buyer, lang: "en", lines: [{ id: last, qty: 3 }] });
    expect(!manyEn.ok && manyEn.error).toBe("Only 1 of “The Last Copy” left.");
    expect(await stockOf(other)).toBe(5);
    expect(await stockOf(last)).toBe(1);

    expect((await placeOrder({ ...buyer, lines: [{ id: last, qty: 1 }] })).ok).toBe(true);
    const out = await placeOrder({ ...buyer, lines: [{ id: last, qty: 1 }] });
    expect(!out.ok && out.error).toBe("«واپسین نسخه» تمام شده است.");
    expect(await stockOf(last)).toBe(0);
  });
});

describe("following an order", () => {
  it("answers only to the code together with the phone number, and never shows the address", async () => {
    const book = await item({ title_fa: "کتاب پیگیری", price: "30000" });
    const r = await placeOrder({ ...buyer, lines: [{ id: book, qty: 3 }] });
    if (!r.ok) throw new Error(r.error);
    const t = await traceOrder(r.code, buyer.phone);
    expect(t).toMatchObject({ code: r.code, status: "new", total: 90000, quoted: 0 });
    expect(t?.lines).toHaveLength(1);
    expect(Object.keys(t ?? {}).sort()).toEqual(["code", "createdAt", "lines", "quoted", "status", "total"]);
    expect(await traceOrder(r.code, "09120000000")).toBeNull();
    expect(await traceOrder("SN-ZZZZZZ", buyer.phone)).toBeNull();
  });
});

describe("the manager's side of an order", () => {
  it("is closed to everyone but the manager", async () => {
    asVisitor();
    await expect(adminOrders()).rejects.toThrow("unauthorized");
    await expect(adminOrder("11111111-2222-4333-8444-555555555555")).rejects.toThrow("unauthorized");
    await expect(setOrderStatus("11111111-2222-4333-8444-555555555555", "done")).rejects.toThrow("unauthorized");
    await expect(setOrderNote("11111111-2222-4333-8444-555555555555", "x")).rejects.toThrow("unauthorized");
  });

  it("gives the stock back when an order is cancelled — once — and takes it again when it is restored", async () => {
    const book = await item({ title_fa: "کتاب بازگشتی", price: "40000", stock: "3" });
    const r = await placeOrder({ ...buyer, lines: [{ id: book, qty: 2 }] });
    if (!r.ok) throw new Error(r.error);
    expect(await stockOf(book)).toBe(1);

    asAdmin();
    expect((await setOrderStatus(r.order.id, "confirmed")).ok).toBe(true);
    expect(await stockOf(book)).toBe(1);
    expect((await setOrderStatus(r.order.id, "cancelled")).ok).toBe(true);
    expect(await stockOf(book)).toBe(3);
    expect((await setOrderStatus(r.order.id, "cancelled")).ok).toBe(true);
    expect(await stockOf(book)).toBe(3);
    expect((await setOrderStatus(r.order.id, "new")).ok).toBe(true);
    expect(await stockOf(book)).toBe(1);

    // cancelled again, and meanwhile the copies went elsewhere: the order cannot come back
    await setOrderStatus(r.order.id, "cancelled");
    const d = await db();
    await d.query("update sinanegar_items set stock = 1 where id = $1", [book]);
    const back = await setOrderStatus(r.order.id, "processing");
    expect(!back.ok && back.error).toContain("کافی نیست");
    expect((await adminOrder(r.order.id))?.status).toBe("cancelled");
    expect(await stockOf(book)).toBe(1);

    expect((await setOrderStatus(r.order.id, "paid")).ok).toBe(false);
    expect((await setOrderStatus("nope", "done")).ok).toBe(false);
  });

  it("lists the orders by status and keeps the manager's note to itself", async () => {
    const book = await item({ title_fa: "کتاب یادداشت", price: "25000" });
    const r = await placeOrder({ ...buyer, lines: [{ id: book, qty: 1 }] });
    if (!r.ok) throw new Error(r.error);
    asAdmin();
    await setOrderStatus(r.order.id, "sent");
    expect((await setOrderNote(r.order.id, "با پیک فرستاده شد")).ok).toBe(true);
    const sent = await adminOrders("sent");
    expect(sent.map((o) => o.id)).toEqual([r.order.id]);
    expect(sent[0].adminNote).toBe("با پیک فرستاده شد");
    expect((await adminOrders("nonsense")).length).toBeGreaterThan(1); // an unknown filter is no filter
    asVisitor();
    const t = await traceOrder(r.code, buyer.phone);
    expect(t?.status).toBe("sent");
    expect(JSON.stringify(t)).not.toContain("پیک");
  });

  it("writes the message that goes to the manager's messenger", async () => {
    const book = await item({ title_fa: "کتاب پیام", price: "150000" });
    const service = await item({ kind: "service", title_fa: "صفحه‌آرایی", price: "" });
    const r = await placeOrder({ ...buyer, email: "reader@example.org", lines: [{ id: book, qty: 2 }, { id: service, qty: 1 }] });
    if (!r.ok) throw new Error(r.error);
    const text = orderMessage(r.order);
    expect(text).toContain(`سفارش تازه — ${r.code}`);
    expect(text).toContain("نام: خریدار نمونه");
    expect(text).toContain("تلفن: 09121112233");
    expect(text).toContain("ایمیل: reader@example.org");
    expect(text).toContain("• کتاب پیام × ۲ — ۳۰۰٬۰۰۰ تومان");
    expect(text).toContain("• صفحه‌آرایی × ۱ — قیمت پس از بررسی");
    expect(text).toContain("جمع: ۳۰۰٬۰۰۰ تومان (+ ۱ قلم با قیمت توافقی)");
    expect(text).toContain("نشانی: تهران، خیابان نمونه — کد پستی 1234567890");
    expect(text).toContain("توضیح: پس از ساعت پنج");
    expect(text.trim().endsWith(`/admin/orders/${r.order.id}`)).toBe(true);
    expect(text).not.toContain("عضو سایت");
  });
});
